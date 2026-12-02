using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using System;

namespace GVFS.Service
{
    public interface ISessionOwnerMount : IDisposable
    {
        string UserSid { get; }
        bool OwnsRepository(string repoRoot);
        bool MountRepository(string repoRoot);
    }

    public class SessionOwnerMount : ISessionOwnerMount
    {
        private readonly ITracer tracer;
        private readonly int sessionId;
        private readonly CurrentUser user;

        public SessionOwnerMount(ITracer tracer, int sessionId)
        {
            this.tracer = tracer;
            this.sessionId = sessionId;
            this.user = new CurrentUser(tracer, sessionId);
        }

        public string UserSid => this.user.Identity?.User?.Value;

        public bool OwnsRepository(string repoRoot)
        {
            return new WindowsFileSystem().IsEnlistmentOwnedBy(repoRoot, this.UserSid);
        }

        public bool MountRepository(string repoRoot)
        {
            if (!CurrentUser.IsActiveSession(this.tracer, this.sessionId))
            {
                this.tracer.RelatedWarning("The caller's session is no longer active. The owner mount did not start.");
                return false;
            }

            return new GVFSMountProcess(this.tracer).MountRepository(repoRoot, this.user);
        }

        public void Dispose()
        {
            this.user.Dispose();
        }
    }
}
