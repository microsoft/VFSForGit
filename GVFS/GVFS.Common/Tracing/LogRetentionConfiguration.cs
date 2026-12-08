using GVFS.Common.Git;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;

namespace GVFS.Common.Tracing
{
    public static class LogRetentionConfiguration
    {
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

        public static long ReadMaximumBytes(ITracer tracer, GitProcess git)
        {
            using CancellationTokenSource deadline = new CancellationTokenSource(ReadTimeout);
            string error;
            try
            {
                string pattern = GitConfigSnapshot.CreateGitPattern(new[] { GVFSConstants.GitConfig.LogMaxBytes });
                if (git.TryGetConfigEntries(pattern, deadline.Token, out Dictionary<string, List<string>> entries, out error, allowNonRepository: true))
                {
                    GitConfigSnapshot snapshot = new GitConfigSnapshot(entries.Select(entry =>
                        new KeyValuePair<string, string>(entry.Key, entry.Value.Last())));
                    if (LogRetentionOptions.TryParse(snapshot, out LogRetentionOptions options, out error))
                    {
                        return options.MaximumBytes;
                    }
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                error = "The quota configuration read timed out.";
            }
            catch (Exception e) when (e is GitConfigProcessException || e is IOException || e is UnauthorizedAccessException || e is Win32Exception)
            {
                error = e.ToString();
            }

            tracer.RelatedWarning(11411, "Cannot read gvfs.log-max-bytes. Log cleanup remains disabled. " + error);
            return GVFSConstants.GitConfig.LogMaxBytesDefault;
        }
    }
}
