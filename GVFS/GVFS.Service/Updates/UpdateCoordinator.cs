using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace GVFS.Service.Updates
{
    internal sealed class UpdateCoordinator
    {
        private const int RetryDelayMilliseconds = 150;
        private const int MaximumIoAttempts = 5;
        private const int MonitorDelayMilliseconds = 1000;
        private const int MaximumMonitorDelayMilliseconds = 60000;
        private readonly UpdateRecordStore records;
        private readonly IUpdateOperations operations;
        private readonly ITracer tracer;
        private readonly Lock launchGate = new Lock();
        private readonly Func<Guid, long, UpdateAttemptState, string, int?, DateTimeOffset?, int?, UpdateAttempt> transition;
        private readonly Func<Guid, long, UpdateAttempt> recommit;
        private readonly Action retryDelay;
        private readonly Action<int> resultRetryDelay;
        private readonly ConcurrentDictionary<Guid, string> abortedLaunches = new ConcurrentDictionary<Guid, string>();
        private volatile bool stopping;

        public UpdateCoordinator(ITracer tracer)
            : this(
                new UpdateRecordStore(SecurePackageStaging.GetCurrentInstallRoot()),
                new WindowsUpdateOperations(SecurePackageStaging.GetCurrentInstallRoot(), tracer),
                tracer)
        {
        }

        internal UpdateCoordinator(
            UpdateRecordStore records, IUpdateOperations operations, ITracer tracer,
            Func<Guid, long, UpdateAttemptState, string, int?, DateTimeOffset?, int?, UpdateAttempt> transition = null,
            Action retryDelay = null, Func<Guid, long, UpdateAttempt> recommit = null,
            Action<int> resultRetryDelay = null)
        {
            this.records = records;
            this.operations = operations;
            this.tracer = tracer;
            this.transition = transition ?? records.Transition;
            this.recommit = recommit ?? records.Recommit;
            this.retryDelay = retryDelay ?? (() => Thread.Sleep(RetryDelayMilliseconds));
            this.resultRetryDelay = resultRetryDelay ?? (retryDelay == null ? Thread.Sleep : _ => retryDelay());
        }

        public UpdateAttempt Launch(Guid id)
        {
            lock (this.launchGate)
            {
                if (this.stopping)
                {
                    throw new OperationCanceledException("The service stopped before it accepted the update.");
                }
                UpdateAttempt record = this.records.Read(id);
                if (record.State != UpdateAttemptState.Staged)
                {
                    throw new UpdateConflictException("Only a Staged attempt can start an update.", record);
                }

                if (this.abortedLaunches.ContainsKey(id))
                {
                    throw new UpdateConflictException("The failed launch still requires a durable result.", record);
                }

                try
                {
                    // Only a successful durable claim authorizes CreateProcess.
                    using (Process launcher = Process.GetCurrentProcess())
                    {
                        record = this.Change(
                            record, UpdateAttemptState.Launching,
                            helperId: launcher.Id,
                            helperBirth: ProcessHandleHelper.GetCreationTimeUtc(launcher.SafeHandle),
                            isCancelled: () => this.stopping);
                    }

                    (int ProcessId, DateTimeOffset Birth) helper = this.operations.LaunchHelper(id);

                    // The helper can claim Running before CreateProcess returns.
                    // Never overwrite that claim with the launcher's snapshot.
                    while (true)
                    {
                        UpdateAttempt observed = this.records.Read(id);
                        if (observed.State != UpdateAttemptState.Launching)
                        {
                            return observed;
                        }

                        try
                        {
                            return this.Change(
                                observed, UpdateAttemptState.Launching,
                                helperId: helper.ProcessId, helperBirth: helper.Birth,
                                isCancelled: () => this.stopping);
                        }
                        catch (UpdateConflictException)
                        {
                            // The independent helper won the Running claim.
                        }
                    }
                }
                catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error))
                {
                    this.abortedLaunches[id] = "The update launch did not complete: " + error.Message;
                    try
                    {
                        this.FailAbortedLaunch(this.records.Read(id));
                    }
                    catch (Exception writeError) when (StageUpdateBroker.IsOperationFailure(writeError))
                    {
                        this.Warn(writeError, $"Update attempt {id:N} still requires launch-failure recovery.");
                    }

                    throw new UpdateConflictException(
                        "The accepted update launch did not complete. Query update status before another request.",
                        cause: error);
                }
            }
        }

        public int RunHelper(Guid id)
        {
            UpdateAttempt record = this.records.Read(id);
            if (record.State != UpdateAttemptState.Launching)
            {
                throw new UpdateConflictException("The update helper requires an unclaimed Launching attempt.", record);
            }

            using (Process process = Process.GetCurrentProcess())
            {
                record = this.Change(
                    record, UpdateAttemptState.Running, helperId: process.Id,
                    helperBirth: ProcessHandleHelper.GetCreationTimeUtc(process.SafeHandle));
            }

            int exit;
            try
            {
                exit = this.operations.Install(record);
            }
            catch (UpdateExecutionUncertainException)
            {
                // Preserve Running and the package. An unknown exit is not
                // permission to retry the installer or discard its input.
                throw;
            }
            catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error))
            {
                this.Warn(error, $"Update attempt {id:N} failed during installer preparation.");
                this.Change(record, UpdateAttemptState.Failed, "Update execution failed: " + error.Message);
                this.Cleanup(id, () => false);
                return 1;
            }

            this.TraceOutcome(record, "UpdateInstallerExited", exit);
            try
            {
                this.records.WriteInstallerExit(record, exit);
            }
            catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error))
            {
                this.Warn(error, $"Update attempt {id:N} could not persist its exit receipt. The record result will retry.");
            }

            this.Change(record, UpdateAttemptState.InstallerExited, installerExit: exit, persistResult: true);
            // The new service can start before Setup exits. It owns final
            // verification, including the identity of its own running process.
            return exit == 0 ? 0 : 1;
        }

        public void StartCompletionMonitor()
        {
            Thread monitor = new Thread(() => this.RunCompletionMonitor(Thread.Sleep));
            monitor.IsBackground = true;
            monitor.Name = "Update completion";
            monitor.Start();
        }

        internal void RunCompletionMonitor(Action<int> wait)
        {
            int delay = MonitorDelayMilliseconds;
            string lastFailure = null;
            while (!this.stopping)
            {
                try
                {
                    this.CheckCompletion();
                    if (lastFailure != null)
                    {
                        this.tracer.RelatedInfo("The update completion monitor recovered.");
                    }

                    lastFailure = null;
                    delay = MonitorDelayMilliseconds;
                }
                catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error))
                {
                    string failure = error.GetType().FullName + ": " + error.Message;
                    if (failure != lastFailure)
                    {
                        this.Warn(error, "Update completion remains pending. The service will retry.");
                        lastFailure = failure;
                    }

                    delay = Math.Min(MaximumMonitorDelayMilliseconds, delay * 2);
                }

                wait(delay);
            }
        }

        public void Stop()
        {
            // No join: a native trust call must not delay SCM stop or the installer.
            this.stopping = true;
        }

        internal void CheckCompletion()
        {
            UpdateAttempt record = this.records.ReadActiveSnapshot();
            if (record == null || this.stopping)
            {
                return;
            }

            record = this.FailAbortedLaunch(record);
            if ((record.State == UpdateAttemptState.Launching || record.State == UpdateAttemptState.Running) &&
                (!record.HelperProcessId.HasValue || !record.HelperStartTimeUtc.HasValue ||
                 !this.operations.IsHelperAlive(record.HelperProcessId.Value, record.HelperStartTimeUtc.Value)))
            {
                int? recoveredExit = null;
                if (record.State == UpdateAttemptState.Running)
                {
                    string diagnostic = null;
                    recoveredExit = record.InstallerExitCode ?? this.records.ReadInstallerExit(record, out diagnostic);
                    if (!recoveredExit.HasValue)
                    {
                        this.tracer.RelatedWarning($"Update attempt {record.AttemptId:N}: {diagnostic}");
                    }
                }

                record = recoveredExit.HasValue
                    ? this.Change(
                        record, UpdateAttemptState.InstallerExited,
                        "Recovered the installer exit code after helper loss.",
                        installerExit: recoveredExit.Value, isCancelled: () => this.stopping)
                    : this.Change(
                        record, UpdateAttemptState.Failed,
                        record.State == UpdateAttemptState.Launching
                            ? "The update helper was lost before it started the installer. No installer ran."
                            : "The update helper was lost before it recorded an installer exit code. " +
                              "The installer outcome is unknown. An administrator must inspect the update log.",
                        isCancelled: () => this.stopping);
            }

            if (record.State == UpdateAttemptState.InstallerExited)
            {
                string failure = null;
                if (record.InstallerExitCode != 0)
                {
                    failure = "The installer exited with code " + record.InstallerExitCode + ". Inspect " + record.InstallerLogPath;
                }
                else
                {
                    try
                    {
                        this.operations.VerifyInstallation(record);
                    }
                    catch (ProtectedStateBusyException)
                    {
                        throw;
                    }
                    catch (AuthenticodeVerificationException error) when (error.IsRetryable)
                    {
                        throw;
                    }
                    catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error))
                    {
                        this.Warn(error, "The installed update did not pass verification.");
                        failure = "Post-install verification failed: " + error.Message;
                    }
                }

                if (this.stopping)
                {
                    return;
                }

                record = this.Change(
                    record, failure == null ? UpdateAttemptState.Succeeded : UpdateAttemptState.Failed,
                    failure ?? "The expected service and signed payload passed verification.", isCancelled: () => this.stopping);
            }

            if (UpdateRecordStore.IsTerminal(record.State))
            {
                this.Cleanup(record.AttemptId, () => this.stopping);
            }
        }

        private UpdateAttempt FailAbortedLaunch(UpdateAttempt record)
        {
            if (!this.abortedLaunches.TryGetValue(record.AttemptId, out string message))
            {
                return record;
            }

            if (record.State == UpdateAttemptState.Staged || record.State == UpdateAttemptState.Launching)
            {
                // Revoke only an unclaimed launch. A child that loses this CAS
                // cannot reach Install; a concurrent Running claim is preserved.
                record = this.Change(record, UpdateAttemptState.Failed, message, isCancelled: () => this.stopping);
            }

            this.abortedLaunches.TryRemove(record.AttemptId, out _);
            return record;
        }

        private UpdateAttempt Change(
            UpdateAttempt prior, UpdateAttemptState next, string message = null,
            int? helperId = null, DateTimeOffset? helperBirth = null, int? installerExit = null,
            Func<bool> isCancelled = null, bool persistResult = false)
        {
            bool reconcile = false;
            int ioFailures = 0;
            int resultDelay = RetryDelayMilliseconds;
            while (true)
            {
                if (isCancelled?.Invoke() == true)
                {
                    throw new OperationCanceledException("The service stopped before it finalized the update.");
                }

                try
                {
                    if (reconcile)
                    {
                        UpdateAttempt observed = this.records.Read(prior.AttemptId);
                        if (observed.Revision == prior.Revision + 1 && observed.State == next &&
                            (!installerExit.HasValue || observed.InstallerExitCode == installerExit) &&
                            (!helperId.HasValue || (observed.HelperProcessId == helperId && observed.HelperStartTimeUtc == helperBirth)))
                        {
                            return this.recommit(observed.AttemptId, observed.Revision);
                        }

                        if (next == UpdateAttemptState.InstallerExited && UpdateRecordStore.IsTerminal(observed.State) &&
                            observed.InstallerExitCode == installerExit)
                        {
                            return observed;
                        }

                        if (observed.Revision != prior.Revision || observed.State != prior.State)
                        {
                            throw new UpdateConflictException("The update changed while its result was reconciled.", observed);
                        }
                    }

                    UpdateAttempt updated = this.transition(prior.AttemptId, prior.Revision, next, message, helperId, helperBirth, installerExit);
                    if (UpdateRecordStore.IsTerminal(next))
                    {
                        this.TraceOutcome(updated, "UpdateFinalized", updated.InstallerExitCode);
                    }

                    return updated;
                }
                catch (UpdateConflictException) when (next == UpdateAttemptState.Running)
                {
                    UpdateAttempt observed = this.records.Read(prior.AttemptId);
                    if (observed.State != UpdateAttemptState.Launching)
                    {
                        throw;
                    }

                    prior = observed;
                    reconcile = false;
                }
                catch (ProtectedStateBusyException error)
                {
                    // Replacement can succeed before its final flush reports
                    // a sharing failure. Busy also requires reconciliation.
                    reconcile = true;
                    if (persistResult)
                    {
                        this.Warn(error, "The known installer result is pending protected-state access.");
                        this.resultRetryDelay(resultDelay);
                        resultDelay = Math.Min(MaximumMonitorDelayMilliseconds, resultDelay * 2);
                    }
                    else
                    {
                        this.retryDelay();
                    }
                }
                catch (IOException error) when (error is not FileNotFoundException)
                {
                    ++ioFailures;
                    if (!persistResult && ioFailures >= MaximumIoAttempts)
                    {
                        throw;
                    }

                    // Rename can commit before its final flush fails. Re-read
                    // before any retry; never repeat an external operation.
                    if (ioFailures == 1 || (persistResult && resultDelay == MaximumMonitorDelayMilliseconds))
                    {
                        this.Warn(error, "Reconciling an update record write.");
                    }

                    reconcile = true;
                    if (persistResult)
                    {
                        this.resultRetryDelay(resultDelay);
                        resultDelay = Math.Min(MaximumMonitorDelayMilliseconds, resultDelay * 2);
                    }
                    else
                    {
                        this.retryDelay();
                    }
                }
            }
        }

        private void TraceOutcome(UpdateAttempt record, string name, int? exit)
        {
            this.tracer.RelatedEvent(
                EventLevel.Informational, name,
                new EventMetadata
                {
                    { "AttemptId", record.AttemptId.ToString("N") },
                    { "ExpectedVersion", record.ExpectedVersion },
                    { "State", record.State.ToString() },
                    { "InstallerExitCode", exit }
                });
        }

        private void Cleanup(Guid id, Func<bool> isCancelled)
        {
            while (!isCancelled())
            {
                try
                {
                    this.records.CleanupTerminal(id);
                    return;
                }
                catch (ProtectedStateBusyException)
                {
                    this.retryDelay();
                }
            }
        }

        private void Warn(Exception error, string message)
        {
            this.tracer.RelatedWarning(new EventMetadata { { "Exception", error.ToString() } }, message);
        }
    }
}
