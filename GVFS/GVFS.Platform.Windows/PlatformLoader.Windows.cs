using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Platform.Windows;
using GVFS.Virtualization.FileSystem;
using Microsoft.Extensions.Options;

namespace GVFS.PlatformLoader
{
    public static class GVFSPlatformLoader
    {
        public static FileSystemVirtualizer CreateFileSystemVirtualizer(
            GVFSContext context, GVFSGitObjects gitObjects, IOptionsMonitor<ActiveEnumerationConfig> activeEnumerationOptions)
        {
            return new WindowsFileSystemVirtualizer(context, gitObjects, activeEnumerationOptions);
        }

        public static void Initialize()
        {
            GVFSPlatform.Register(new WindowsPlatform());
            return;
        }
     }
}