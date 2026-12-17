#nullable enable

using GVFS.Common.Tracing;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace GVFS.Common.Git
{
    public sealed partial class GitConfigReader
    {
        /// <summary>
        /// Reads the configuration of the enlistment's working directory. Before the working
        /// directory exists (for example, before clone creates it), reads the global and system
        /// configuration.
        /// </summary>
        public GitConfigReader(ITracer tracer, Enlistment enlistment)
            : this(tracer, enlistment, tracer)
        {
        }

        /// <param name="backendTracer">Receives the traces of each backend read, such as retries.</param>
        /// <param name="environment">The environment to test. Null selects the process environment at each read.</param>
        internal GitConfigReader(
            ITracer tracer,
            Enlistment enlistment,
            ITracer backendTracer,
            IDictionary? environment = null,
            Action<Exception>? reportDiagnosticFailure = null)
            : this(
                  tracer,
                  CreateLibGit2Backend(backendTracer, (enlistment ?? throw new ArgumentNullException(nameof(enlistment))).WorkingDirectoryBackingRoot),
                  CreateGitBackend(backendTracer, enlistment),
                  environment,
                  reportDiagnosticFailure)
        {
        }

        internal static TryReadConfigEntries CreateLibGit2Backend(ITracer tracer, string workingDirectoryRoot)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
            {
                // See LibGit2Repo.ConfigEnvironmentVariablesLibGit2Ignores for why GIT_DIR is ignored.
                string? repoPath = workingDirectoryRoot != null && Directory.Exists(workingDirectoryRoot) ? workingDirectoryRoot : null;
                return LibGit2Repo.TryGetConfigEntries(tracer, repoPath, names, out entries, out error);
            };
        }

        internal static TryReadConfigEntries CreateGitBackend(ITracer tracer, Enlistment enlistment)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                enlistment.CreateGitProcess(tracer).TryGetConfigEntries(
                    GitConfigSnapshot.CreateGitPattern(names), cancellation, out entries, out error);
        }
    }
}
