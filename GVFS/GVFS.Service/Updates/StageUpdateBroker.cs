using GVFS.Platform.Windows;
using GVFS.Common.Tracing;
using System;
using System.ComponentModel;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;

namespace GVFS.Service.Updates
{
    public sealed class StageUpdateBroker
    {
        internal static readonly TimeSpan StagedLifetime = TimeSpan.FromHours(24);
        private readonly string installRoot;
        private readonly UpdateRecordStore records;
        private readonly InstallerVerifier verifier;
        private readonly SecurityIdentifier additionalTrustedOwner;
        private readonly Func<DateTimeOffset> utcNow;
        private readonly object lifetimeLock = new object();
        private bool stopping;
        private int activeStages;

        public StageUpdateBroker(ITracer tracer = null)
            : this(SecurePackageStaging.GetCurrentInstallRoot(), tracer)
        {
        }

        private StageUpdateBroker(string installRoot, ITracer tracer)
            : this(installRoot, new UpdateRecordStore(installRoot), new InstallerVerifier(installRoot, tracer), null, () => DateTimeOffset.UtcNow)
        {
        }

        internal StageUpdateBroker(
            string installRoot,
            UpdateRecordStore records,
            InstallerVerifier verifier,
            SecurityIdentifier additionalTrustedOwner,
            Func<DateTimeOffset> utcNow)
        {
            this.installRoot = installRoot;
            this.records = records;
            this.verifier = verifier;
            this.additionalTrustedOwner = additionalTrustedOwner;
            this.utcNow = utcNow;
        }

        public void Initialize()
        {
            this.verifier.InitializeSecurityFloor();
        }

        internal UpdateAttempt ReadStatus(Guid? attemptId)
        {
            return attemptId.HasValue ? this.records.Read(attemptId.Value) : this.records.ReadCurrent();
        }

        internal bool IsStopping => Volatile.Read(ref this.stopping);

        public void Stop(Action<TimeSpan> reportPending = null)
        {
            lock (this.lifetimeLock)
            {
                this.stopping = true;
                int hintSeconds = 30;
                while (this.activeStages != 0)
                {
                    if (reportPending == null)
                    {
                        Monitor.Wait(this.lifetimeLock);
                    }
                    else
                    {
                        reportPending(TimeSpan.FromSeconds(hintSeconds));
                        // Refresh SCM progress, not a deadline for native trust.
                        Monitor.Wait(this.lifetimeLock, TimeSpan.FromSeconds(10));
                        hintSeconds = Math.Min(300, hintSeconds + 10);
                    }
                }
            }
        }

        internal UpdateAttempt Stage(Version version, FileStream openedAsCaller, Func<bool> isCancelled, ITracer tracer = null)
        {
            lock (this.lifetimeLock)
            {
                this.ThrowIfCancelled(isCancelled);
                ++this.activeStages;
            }

            try
            {
                return this.StageCore(version, openedAsCaller, isCancelled, tracer);
            }
            finally
            {
                lock (this.lifetimeLock)
                {
                    --this.activeStages;
                    Monitor.PulseAll(this.lifetimeLock);
                }
            }
        }

        private UpdateAttempt StageCore(Version version, FileStream openedAsCaller, Func<bool> isCancelled, ITracer tracer)
        {
            this.EnsureVersionAbsent(version);
            DateTimeOffset now = this.utcNow();
            UpdateAttempt observed = this.records.ReadActiveSnapshot();
            if (observed != null && observed.State != UpdateAttemptState.Staging && !UpdateRecordStore.IsTerminal(observed.State) &&
                (observed.State != UpdateAttemptState.Staged || now - observed.UpdatedUtc < StagedLifetime))
            {
                throw ActiveConflict(observed);
            }

            // This is the record gate, NOT the installer's mutex. Keep it
            // through staging so a new owner can recover Staging after a crash.
            using (UpdateRecordStore.Session session = this.records.Acquire())
            {
                this.Initialize();
                now = this.utcNow();
                UpdateAttempt active = session.ReadActive();
                if (active?.State == UpdateAttemptState.Staging ||
                    (active?.State == UpdateAttemptState.Staged && now - active.UpdatedUtc >= StagedLifetime))
                {
                    string eventName = active.State == UpdateAttemptState.Staging ? "StageUpdateRecovery" : "StageUpdateExpiry";
                    active = session.Transition(
                        active.AttemptId, active.Revision, UpdateAttemptState.Failed, now,
                        active.State == UpdateAttemptState.Staging
                            ? "Staging stopped before it completed."
                            : "The staged update expired after 24 hours without a run request.");
                    Trace(tracer, eventName, active);
                }

                if (active != null && UpdateRecordStore.IsTerminal(active.State))
                {
                    try
                    {
                        session.CleanupTerminal(active.AttemptId);
                    }
                    catch (Exception error) when (IsOperationFailure(error))
                    {
                        throw new UpdateConflictException(
                            $"Update attempt {active.AttemptId:N} for version {active.ExpectedVersion} is {active.State}: " +
                            $"{active.ResultMessage} Package cleanup is incomplete: {error.Message}",
                            active, error);
                    }

                    Trace(tracer, "StageUpdateCleanup", active);
                    active = null;
                }

                if (active != null)
                {
                    throw ActiveConflict(active);
                }

                this.ThrowIfCancelled(isCancelled);
                this.EnsureVersionAbsent(version);
                UpdateAttempt attempt = session.Reserve(version, now);
                Trace(tracer, "StageUpdateStarted", attempt);
                try
                {
                    using (AuthorizedPackage package = this.verifier.VerifyAndStage(openedAsCaller, version, attempt.PackageId))
                    {
                        this.ThrowIfCancelled(isCancelled);
                        this.EnsureVersionAbsent(version);
                        package.Retain();
                        UpdateAttempt staged = session.Transition(attempt.AttemptId, attempt.Revision, UpdateAttemptState.Staged, this.utcNow());
                        Trace(tracer, "StageUpdateStaged", staged);
                        return staged;
                    }
                }
                catch (Exception failure) when (IsOperationFailure(failure))
                {
                    try
                    {
                        session.Transition(
                            attempt.AttemptId, attempt.Revision, UpdateAttemptState.Failed, this.utcNow(),
                            "Package staging failed: " + failure.Message);
                        UpdateAttempt cleaned = session.CleanupTerminal(attempt.AttemptId);
                        Trace(tracer, "StageUpdateFailureCleanup", cleaned);
                    }
                    catch (Exception cleanupFailure) when (IsOperationFailure(cleanupFailure))
                    {
                        throw new AggregateException("Update staging and terminal cleanup both failed.", failure, cleanupFailure);
                    }

                    throw;
                }
            }
        }

        internal static bool IsOperationFailure(Exception error)
        {
            return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is SecurityException ||
                error is CryptographicException || error is InvalidOperationException || error is Win32Exception ||
                error is AggregateException || error is OperationCanceledException;
        }

        private static UpdateConflictException ActiveConflict(UpdateAttempt active)
        {
            return new UpdateConflictException(
                $"Update attempt {active.AttemptId:N} for version {active.ExpectedVersion} is active ({active.State}). " +
                $"A second package cannot be staged. {active.ResultMessage}", active);
        }

        private static void Trace(ITracer tracer, string name, UpdateAttempt attempt)
        {
            tracer?.RelatedEvent(
                EventLevel.Informational, name,
                new EventMetadata
                {
                    { "AttemptId", attempt.AttemptId.ToString("N") },
                    { "PackageId", attempt.PackageId.ToString("N") },
                    { "ExpectedVersion", attempt.ExpectedVersion },
                    { "State", attempt.State.ToString() }
                });
        }

        private void ThrowIfCancelled(Func<bool> isCancelled)
        {
            if (this.IsStopping || isCancelled())
            {
                throw new OperationCanceledException("The service stopped before staging completed. Retry after the service starts.");
            }
        }

        private void EnsureVersionAbsent(Version version)
        {
            string path = InstallLayout.GetVersionDirectory(this.installRoot, version.ToString());
            ProtectedDirectory.GetCanonicalPath(InstallLayout.GetVersionsDirectory(this.installRoot), this.additionalTrustedOwner);
            try
            {
                File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }

            throw new InvalidOperationException(
                $"Version {version} already exists in Versions. The update broker cannot overwrite an active or retained payload. " +
                "For a repair, run the installer directly as an administrator.");
        }
    }
}
