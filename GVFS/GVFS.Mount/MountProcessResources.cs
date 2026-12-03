using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GVFS.Common.Tracing;

namespace GVFS.Mount
{
    internal sealed class MountProcessResources : IDisposable
    {
        private readonly Lock gate = new Lock();
        private readonly HashSet<Operation> operations = new HashSet<Operation>();
        private readonly ITracer tracer;
        private readonly TaskCompletionSource teardownCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private IDisposable mountLock;
        private IDisposable mountPipe;
        private Action teardown;
        private bool teardownRequested;
        private bool failureTeardownRequested;
        private bool releaseStarted;

        public MountProcessResources(ITracer tracer)
        {
            this.tracer = tracer;
        }

        public void SetMountLock(IDisposable mountLock)
        {
            ArgumentNullException.ThrowIfNull(mountLock);
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.releaseStarted, this);
                if (this.mountLock != null)
                {
                    throw new InvalidOperationException("The mount lock already has an owner.");
                }

                this.mountLock = mountLock;
            }
        }

        public void SetMountPipe(IDisposable mountPipe)
        {
            ArgumentNullException.ThrowIfNull(mountPipe);
            lock (this.gate)
            {
                ObjectDisposedException.ThrowIf(this.releaseStarted, this);
                if (this.mountPipe != null)
                {
                    throw new InvalidOperationException("The mount pipe already has an owner.");
                }

                this.mountPipe = mountPipe;
            }
        }

        public bool TryBeginOperation(out Operation operation)
        {
            lock (this.gate)
            {
                if (this.teardownRequested)
                {
                    operation = null;
                    return false;
                }

                operation = new Operation(this);
                this.operations.Add(operation);
                return true;
            }
        }

        public void RunWithFailureCleanup(Action mount, Action teardown)
        {
            ArgumentNullException.ThrowIfNull(mount);
            ArgumentNullException.ThrowIfNull(teardown);

            try
            {
                mount();
            }
            catch
            {
                this.RequestTeardown(teardown);
                throw;
            }
        }

        public void RequestTeardown(Action teardown = null)
        {
            lock (this.gate)
            {
                if (!this.failureTeardownRequested)
                {
                    this.teardown = teardown;
                }

                this.teardownRequested = true;
                this.failureTeardownRequested = true;

                // The failure owner proceeds only to process exit. Other startup
                // and request operations must finish before another mount can start.
                int threadId = Environment.CurrentManagedThreadId;
                this.operations.RemoveWhere(operation => operation.ThreadId == threadId);
            }

            this.TryReleaseResources(reportFailure: true);
        }

        public void EndCurrentThreadOperations()
        {
            lock (this.gate)
            {
                int threadId = Environment.CurrentManagedThreadId;
                this.operations.RemoveWhere(operation => operation.ThreadId == threadId);
            }

            this.TryReleaseResources(reportFailure: true);
        }

        /// <summary>
        /// Waits for the cleanup attempt. A failed attempt reports its own diagnostic.
        /// </summary>
        public bool WaitForTeardown(TimeSpan timeout)
        {
            lock (this.gate)
            {
                if (!this.failureTeardownRequested)
                {
                    return true;
                }
            }

            return this.teardownCompleted.Task.Wait(timeout);
        }

        public void Dispose()
        {
            lock (this.gate)
            {
                this.teardownRequested = true;
            }

            this.TryReleaseResources(reportFailure: false);
        }

        private void EndOperation(Operation operation)
        {
            lock (this.gate)
            {
                this.operations.Remove(operation);
            }

            this.TryReleaseResources(reportFailure: true);
        }

        private bool TryResumeOperation(Operation operation)
        {
            lock (this.gate)
            {
                if (this.teardownRequested)
                {
                    return false;
                }

                this.operations.Add(operation);
                return true;
            }
        }

        private void TryReleaseResources(bool reportFailure)
        {
            Action teardown;
            IDisposable pipe;
            IDisposable mountLock;
            bool background;
            lock (this.gate)
            {
                if (!this.teardownRequested || this.operations.Count != 0 || this.releaseStarted)
                {
                    return;
                }

                this.releaseStarted = true;
                teardown = this.teardown;
                pipe = this.mountPipe;
                mountLock = this.mountLock;
                background = this.failureTeardownRequested && (teardown != null || pipe != null || mountLock != null);
            }

            if (background)
            {
                try
                {
                    // Cleanup can join mount workers. It must not block the failure owner.
                    new Thread(() => this.ReleaseResources(teardown, pipe, mountLock, reportFailure: true))
                    {
                        IsBackground = true,
                        Name = "MountFailureTeardown",
                    }.Start();
                }
                catch (Exception e)
                {
                    this.ReportReleaseFailure(e, reportFailure);
                }
            }
            else
            {
                this.ReleaseResources(teardown, pipe, mountLock, reportFailure);
            }
        }

        private void ReleaseResources(Action teardown, IDisposable pipe, IDisposable mountLock, bool reportFailure)
        {
            try
            {
                teardown?.Invoke();
                lock (this.gate)
                {
                    this.teardown = null;
                }

                // Close every mount connection before another process acquires the lock.
                pipe?.Dispose();
                mountLock?.Dispose();
                lock (this.gate)
                {
                    this.mountPipe = null;
                    this.mountLock = null;
                }

                this.teardownCompleted.TrySetResult();
            }
            catch (Exception e)
            {
                this.ReportReleaseFailure(e, reportFailure);
            }
        }

        private void ReportReleaseFailure(Exception exception, bool reportFailure)
        {
            if (!reportFailure)
            {
                this.teardownCompleted.TrySetResult();
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception).Throw();
            }

            try
            {
                this.tracer.RelatedWarning(11202,
                    new EventMetadata { { "Exception", exception.ToString() } },
                    "Failed to release mount resources before process exit.",
                    Keywords.Telemetry);
            }
            finally
            {
                this.teardownCompleted.TrySetResult();
            }
        }

        internal sealed class Operation : IDisposable
        {
            private readonly MountProcessResources owner;

            internal Operation(MountProcessResources owner)
            {
                this.owner = owner;
                this.ThreadId = Environment.CurrentManagedThreadId;
            }

            internal int ThreadId { get; }

            public void Pause()
            {
                this.owner.EndOperation(this);
            }

            public bool TryResume()
            {
                return this.owner.TryResumeOperation(this);
            }

            public void Dispose()
            {
                this.owner.EndOperation(this);
            }
        }
    }
}
