using GVFS.Common;
using System;
using System.IO;

namespace GVFS.Service
{
    public class Configuration
    {
        private static readonly Lazy<string> assemblyPath =
            new Lazy<string>(ProcessHelper.GetCurrentProcessLocation);

        private static Configuration instance = new Configuration();

        private Configuration()
        {
        }

        public static Configuration Instance
        {
            get
            {
                return instance;
            }
        }

        /// <summary>
        /// The directory the running <c>GVFS.Service.exe</c> was loaded from.
        /// Under the versioned layout that is a version directory, not the install
        /// root; use <see cref="InstallLayout.GetInstallRoot(string)"/> to get the
        /// root.
        /// </summary>
        public static string AssemblyPath => assemblyPath.Value;

        /// <summary>
        /// Resolves the directory containing the active version's binaries; see
        /// <see cref="InstallLayout.TryGetActivePayloadDirectory"/>. The service
        /// runs from its own version directory, which is not necessarily the
        /// active one, so it launches GVFS binaries through this path instead.
        /// Resolved on each call so that junction retargeting is picked up without
        /// restarting the service.
        ///
        /// A broken install fails the individual request rather than the process.
        /// The service also owns repo registration and diagnostics, and an
        /// unhandled exception here would take all of that down — along with the
        /// log entry that explains why.
        /// </summary>
        public static bool TryGetCurrentVersionPath(out string currentVersionPath, out string errorMessage)
        {
            return InstallLayout.TryGetActivePayloadDirectory(AssemblyPath, out currentVersionPath, out errorMessage);
        }

        /// <summary>
        /// Full path to the current version's <c>GVFS.exe</c>. Resolved
        /// dynamically so that junction retargeting takes effect immediately.
        /// </summary>
        public bool TryGetGVFSLocation(out string gvfsLocation, out string errorMessage)
        {
            if (!TryGetCurrentVersionPath(out string currentVersionPath, out errorMessage))
            {
                gvfsLocation = null;
                return false;
            }

            gvfsLocation = Path.Combine(currentVersionPath, GVFSPlatform.Instance.Constants.GVFSExecutableName);
            return true;
        }
    }
}
