using GVFS.Common.Git;
using System;
using System.ComponentModel;
using System.IO;

namespace GVFS.Common.Tracing
{
    internal static class LogRotationConfig
    {
        internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

        public static bool ReadEnabled(GitProcess git, bool systemOnly, out string error, string repositoryPath = null)
        {
            error = null;
            try
            {
                if (git == null)
                {
                    string gitPath = GVFSPlatform.Instance.GitInstallation.GetInstalledGitBinPath();
                    if (string.IsNullOrEmpty(gitPath))
                    {
                        error = "Cannot read gvfs.log-rotation because Git is not available. Log rotation remains disabled.";
                        return GVFSConstants.GitConfig.LogRotationDefault;
                    }

                    git = new GitProcess(gitPath, repositoryPath);
                }

                if (git.TryGetBoolFromConfig(
                    GVFSConstants.GitConfig.LogRotation,
                    systemOnly ? GitConfigBoolScope.System : GitConfigBoolScope.Merged,
                    ReadTimeout,
                    NullTracer.Instance,
                    out bool? value,
                    out string readError))
                {
                    return value ?? GVFSConstants.GitConfig.LogRotationDefault;
                }

                error = "Cannot read gvfs.log-rotation. Log rotation remains disabled. " + readError;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is Win32Exception)
            {
                error = "Cannot read gvfs.log-rotation. Log rotation remains disabled. " + ex.ToString();
            }

            return GVFSConstants.GitConfig.LogRotationDefault;
        }
    }
}
