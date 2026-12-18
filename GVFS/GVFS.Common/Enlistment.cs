using GVFS.Common.FileSystem;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using System;
using System.IO;

namespace GVFS.Common
{
    public abstract class Enlistment
    {
        protected Enlistment(
            string enlistmentRoot,
            string workingDirectoryRoot,
            string workingDirectoryBackingRoot,
            string repoUrl,
            string gitBinPath,
            bool flushFileBuffersForPacks,
            GitAuthentication authentication)
        {
            if (string.IsNullOrWhiteSpace(gitBinPath))
            {
                throw new ArgumentException("Path to git.exe must be set");
            }

            this.PrimaryEnlistmentRoot = enlistmentRoot;
            this.WorkingDirectoryRoot = workingDirectoryRoot;
            this.WorkingDirectoryBackingRoot = workingDirectoryBackingRoot;
            this.DotGitRoot = Path.Combine(this.WorkingDirectoryBackingRoot, GVFSConstants.DotGit.Root);
            this.GitBinPath = gitBinPath;
            this.FlushFileBuffersForPacks = flushFileBuffersForPacks;

            GitProcess gitProcess = new GitProcess(this);
            if (repoUrl != null)
            {
                this.RepoUrl = repoUrl;
            }
            else
            {
                // The constructor must not call a virtual method, such as CreateConfigReader.
                this.RepoUrl = ReadOriginUrl(GitConfigReader.CreateForEnlistmentConstructor(this));
            }

            this.Authentication = authentication ?? new GitAuthentication(gitProcess, this.RepoUrl);
        }

        public string PrimaryEnlistmentRoot { get; }

        // Path to the root of the working (i.e. "src") directory.
        // On platforms where the contents of the working directory are stored
        // at a different location (e.g. Linux), WorkingDirectoryBackingRoot is the path of that backing
        // storage location.  On all other platforms WorkingDirectoryRoot and WorkingDirectoryBackingRoot
        // are the same.
        public string WorkingDirectoryRoot { get; }
        public string WorkingDirectoryBackingRoot { get; }

        /// <summary>
        /// Path to the git directory that holds the repository metadata GVFS reads or writes
        /// directly. The default is "&lt;WorkingDirectoryBackingRoot&gt;\.git", which is a file in a
        /// linked worktree. Enlistments that support linked worktrees must set it to the
        /// shared (common) git directory during construction.
        /// </summary>
        public string DotGitRoot { get; protected set; }
        public abstract string GitObjectsRoot { get; protected set; }
        public abstract string LocalObjectsRoot { get; protected set; }
        public abstract string GitPackRoot { get; protected set; }

        /// <summary>
        /// Path to the git index file. Override for worktree-specific paths.
        /// </summary>
        public virtual string GitIndexPath
        {
            get { return Path.Combine(this.WorkingDirectoryBackingRoot, GVFSConstants.DotGit.Index); }
        }
        public string RepoUrl { get; }
        public bool FlushFileBuffersForPacks { get; }

        public string GitBinPath { get; }

        public GitAuthentication Authentication { get; }

        public static string GetNewLogFileName(
            string logsRoot,
            string prefix,
            string logId = null,
            PhysicalFileSystem fileSystem = null)
        {
            fileSystem = fileSystem ?? new PhysicalFileSystem();

            // TODO: Remove Directory.CreateDirectory() code from here
            // Don't change the state from an accessor.
            if (!fileSystem.DirectoryExists(logsRoot))
            {
                fileSystem.CreateDirectory(logsRoot);
            }

            logId = logId ?? DateTime.Now.ToString("yyyyMMdd_HHmmss");

            string name = prefix + "_" + logId;
            string fullPath = Path.Combine(
                logsRoot,
                name + ".log");

            if (fileSystem.FileExists(fullPath))
            {
                fullPath = Path.Combine(
                    logsRoot,
                    name + "_" + Guid.NewGuid().ToString("N") + ".log");
            }

            return fullPath;
        }

        public virtual GitProcess CreateGitProcess()
        {
            return new GitProcess(this);
        }

        public virtual GitProcess CreateGitProcess(ITracer tracer)
        {
            return new GitProcess(this, tracer);
        }

        /// <summary>
        /// Creates a reader for the merged Git configuration of this enlistment.
        /// </summary>
        /// <param name="requiresRepository">
        /// When false and the working directory does not exist, read only the global and system
        /// configuration instead of failing. Pass false only for callers that can run before clone
        /// creates the repository.
        /// </param>
        public virtual GitConfigReader CreateConfigReader(ITracer tracer, bool requiresRepository = true)
        {
            tracer = tracer ?? NullTracer.Instance;
            return new GitConfigReader(tracer, this, tracer, requiresRepository: requiresRepository);
        }

        /// <summary>
        /// Reads remote.origin.url like <c>git config --local remote.origin.url</c>. In a linked
        /// worktree, this is the value in the shared config.
        /// </summary>
        internal static string ReadOriginUrl(GitConfigReader reader)
        {
            // The URL can contain credentials, so no message contains the value.
            if (!reader.TryGetString(GitConfigScope.Local, GVFSConstants.GitConfig.OriginUrl, out string originUrl, out string error))
            {
                throw new InvalidRepoException("Could not get origin url. git error: " + error);
            }

            if (originUrl == null)
            {
                throw new InvalidRepoException("Could not get origin url. remote 'origin' is not configured for this repo.'");
            }

            return originUrl.Trim();
        }
    }
}
