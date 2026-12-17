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
        /// Reads the configuration of the enlistment's working directory. A read fails when the
        /// working directory does not exist.
        /// </summary>
        public GitConfigReader(ITracer tracer, Enlistment enlistment)
            : this(tracer, enlistment, tracer)
        {
        }

        /// <param name="backendTracer">Receives the traces of each backend read, such as retries.</param>
        /// <param name="environment">The environment to test. Null selects the process environment at each read.</param>
        /// <param name="readWithoutRepository">
        /// When the working directory does not exist, read only the global and system configuration
        /// instead of failing. Only callers that run before clone creates the repository set this.
        /// </param>
        internal GitConfigReader(
            ITracer tracer,
            Enlistment enlistment,
            ITracer backendTracer,
            IDictionary? environment = null,
            Action<Exception>? reportDiagnosticFailure = null,
            bool readWithoutRepository = false)
            : this(
                  tracer,
                  CreateLibGit2Backend(backendTracer, (enlistment ?? throw new ArgumentNullException(nameof(enlistment))).WorkingDirectoryBackingRoot, readWithoutRepository),
                  CreateGitBackend(backendTracer, enlistment, readWithoutRepository),
                  environment,
                  reportDiagnosticFailure)
        {
        }

        internal static TryReadConfigEntries CreateLibGit2Backend(ITracer tracer, string workingDirectoryRoot, bool readWithoutRepository)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
            {
                // See LibGit2Repo.ConfigEnvironmentVariablesLibGit2Ignores for why GIT_DIR is ignored.
                string? repoPath = workingDirectoryRoot;
                if (!Directory.Exists(workingDirectoryRoot))
                {
                    if (!readWithoutRepository)
                    {
                        entries = null;
                        error = GitProcess.MissingWorkingDirectoryError(workingDirectoryRoot);
                        return false;
                    }

                    repoPath = null;
                }

                return LibGit2Repo.TryGetConfigEntries(tracer, repoPath, names, out entries, out error);
            };
        }

        internal static TryReadConfigEntries CreateGitBackend(ITracer tracer, Enlistment enlistment, bool readWithoutRepository)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                enlistment.CreateGitProcess(tracer).TryGetConfigEntries(
                    GitConfigSnapshot.CreateGitPattern(names), readWithoutRepository, cancellation, out entries, out error);
        }
    }
}
