using System;
using System.Threading;

namespace GVFS.Common
{
    public sealed class PathInspectionGate
    {
        private readonly Lock gate = new Lock();

        public MountPathInspection Inspect(string path, Func<MountPathInspection> capture)
        {
            if (!this.gate.TryEnter())
            {
                return new MountPathInspection { Path = path, Status = InspectionStatus.Busy, Error = "Filesystem callbacks are busy or unavailable." };
            }

            try
            {
                return capture();
            }
            finally
            {
                this.gate.Exit();
            }
        }

        public void ExcludeInspection(Action teardown)
        {
            lock (this.gate)
            {
                teardown();
            }
        }
    }
}
