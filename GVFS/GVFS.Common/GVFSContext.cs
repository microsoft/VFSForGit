using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;

namespace GVFS.Common
{
    public class GVFSContext : IDisposable
    {
        private bool disposedValue = false;
        private readonly Lazy<PackIndexDiagnostics> packIndexDiagnostics;

        public GVFSContext(ITracer tracer, PhysicalFileSystem fileSystem, GitRepo repository, GVFSEnlistment enlistment)
        {
            this.Tracer = tracer;
            this.FileSystem = fileSystem;
            this.Enlistment = enlistment;
            this.Repository = repository;
            this.packIndexDiagnostics = new Lazy<PackIndexDiagnostics>(() => new PackIndexDiagnostics(fileSystem));

            this.Unattended = GVFSEnlistment.IsUnattended(this.Tracer);
        }

        public ITracer Tracer { get; private set; }
        public PhysicalFileSystem FileSystem { get; private set; }
        public GitRepo Repository { get; private set; }
        public GVFSEnlistment Enlistment { get; private set; }
        public bool Unattended { get; private set; }
        public PackIndexDiagnostics PackIndexDiagnostics => this.packIndexDiagnostics.Value;

        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        public void DisposeWithoutTracer()
        {
            this.Dispose(disposing: true, disposeTracer: false);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            this.Dispose(disposing, disposeTracer: true);
        }

        private void Dispose(bool disposing, bool disposeTracer)
        {
            if (!this.disposedValue)
            {
                if (disposing)
                {
                    this.Repository.Dispose();
                    if (disposeTracer)
                    {
                        this.Tracer.Dispose();
                    }

                    this.Tracer = null;
                }

                this.disposedValue = true;
            }
        }
    }
}
