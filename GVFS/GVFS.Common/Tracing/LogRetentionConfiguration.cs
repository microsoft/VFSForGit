using GVFS.Common.Git;
using System;

namespace GVFS.Common.Tracing
{
    public static class LogRetentionConfiguration
    {
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

        public static bool IsEnabled(ITracer tracer, GitProcess git, GitConfigBoolScope scope = GitConfigBoolScope.Merged)
        {
            return Read(tracer, (string key, out bool? value, out string error) =>
                git.TryGetBoolFromConfig(key, scope, ReadTimeout, tracer, out value, out error));
        }

        public static bool IsEnabledForService(ITracer tracer)
        {
            string git = GVFSPlatform.Instance.GitInstallation.GetInstalledGitBinPath();
            if (string.IsNullOrEmpty(git))
            {
                tracer.RelatedWarning(11410, "Cannot read gvfs.enable-log-retention without Git. Log retention remains disabled.");
                return false;
            }

            return IsEnabled(tracer, new GitProcess(git, workingDirectoryRoot: null), GitConfigBoolScope.System);
        }

        internal static bool Read(ITracer tracer, LibGit2Repo.TryReadConfigBoolWithGit read)
        {
            if (read(GVFSConstants.GitConfig.EnableLogRetention, out bool? enabled, out string error))
            {
                return enabled ?? GVFSConstants.GitConfig.EnableLogRetentionDefault;
            }

            tracer.RelatedWarning(11411, "Cannot read gvfs.enable-log-retention. Log retention remains disabled. " + error);
            return false;
        }
    }
}
