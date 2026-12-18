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
        /// <param name="requiresRepository">
        /// When false and the working directory does not exist, read only the global and system
        /// configuration instead of failing. Only callers that run before clone creates the
        /// repository pass false.
        /// </param>
        internal GitConfigReader(
            ITracer tracer,
            Enlistment enlistment,
            ITracer backendTracer,
            IDictionary? environment = null,
            Action<Exception>? reportDiagnosticFailure = null,
            bool requiresRepository = true)
            : this(
                  tracer,
                  CreateLibGit2Backend(backendTracer, (enlistment ?? throw new ArgumentNullException(nameof(enlistment))).WorkingDirectoryBackingRoot, requiresRepository),
                  CreateGitBackend(backendTracer, enlistment, requiresRepository),
                  CreateLibGit2ListBackend(backendTracer, enlistment),
                  CreateGitListBackend(backendTracer, enlistment),
                  environment,
                  reportDiagnosticFailure)
        {
        }

        /// <summary>
        /// Creates a reader whose git.exe backends run <c>new GitProcess(enlistment)</c> instead of the virtual
        /// <see cref="Enlistment.CreateGitProcess(ITracer)"/>, so that the <see cref="Enlistment"/> constructor
        /// can read before a derived class is constructed. A derived class can also set
        /// <see cref="Enlistment.DotGitRoot"/> after the read, so the git.exe local listing finds the common
        /// git directory on disk.
        /// </summary>
        internal static GitConfigReader CreateForEnlistmentConstructor(Enlistment enlistment)
        {
            ITracer tracer = NullTracer.Instance;
            Func<GitProcess> createGitProcess = () => new GitProcess(enlistment, tracer);
            return new GitConfigReader(
                tracer,
                CreateLibGit2Backend(tracer, enlistment.WorkingDirectoryBackingRoot, requiresRepository: true),
                CreateGitBackend(createGitProcess, requiresRepository: true),
                CreateLibGit2ListBackend(tracer, enlistment),
                CreateGitListBackend(
                    enlistment,
                    createGitProcess,
                    () => enlistment is GVFSEnlistment ? FindCommonGitDir(enlistment.WorkingDirectoryBackingRoot) : null));
        }

        /// <summary>
        /// Returns the .git directory under <paramref name="workingDirectoryRoot"/>, or the shared git
        /// directory of the linked worktree there, or null when neither exists.
        /// </summary>
        private static string? FindCommonGitDir(string workingDirectoryRoot)
        {
            string dotGit = Path.Combine(workingDirectoryRoot, GVFSConstants.DotGit.Root);
            if (Directory.Exists(dotGit))
            {
                return dotGit;
            }

            return GVFSEnlistment.TryGetWorktreeInfo(workingDirectoryRoot, out _)?.SharedGitDir;
        }

        internal static TryReadConfigEntries CreateLibGit2Backend(ITracer tracer, string workingDirectoryRoot, bool requiresRepository)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
            {
                // See LibGit2Repo.ConfigEnvironmentVariablesLibGit2Ignores for why GIT_DIR is ignored.
                string? repoPath = workingDirectoryRoot;
                if (!Directory.Exists(workingDirectoryRoot))
                {
                    if (requiresRepository)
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

        internal static TryReadConfigEntries CreateGitBackend(ITracer tracer, Enlistment enlistment, bool requiresRepository)
        {
            return CreateGitBackend(() => enlistment.CreateGitProcess(tracer), requiresRepository);
        }

        private static TryReadConfigEntries CreateGitBackend(Func<GitProcess> createGitProcess, bool requiresRepository)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                createGitProcess().TryGetConfigEntries(
                    GitConfigSnapshot.CreateGitPattern(names), requiresRepository, cancellation, out entries, out error);
        }
    }
}
