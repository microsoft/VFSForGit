using System.IO;

namespace GVFS.Common
{
    public static partial class GVFSConstants
    {
        public const int ShaStringLength = 40;
        public const int MaxPath = 260;
        public const string AllZeroSha = "0000000000000000000000000000000000000000";

        public const char GitPathSeparator = '/';
        public const string GitPathSeparatorString = "/";
        public const char GitCommentSign = '#';

        public const string PrefetchPackPrefix = "prefetch";
        public const string InProgressPrefetchMarkerExtension = ".incomplete";

        public const string GVFSEtwProviderName = "Microsoft.Git.GVFS";
        public const string WorkingDirectoryRootName = "src";
        public const string UnattendedEnvironmentVariable = "GVFS_UNATTENDED";

        public const string DefaultGVFSCacheFolderName = ".gvfsCache";

        public const string GitIsNotInstalledError = "Could not find git.exe.  Ensure that Git is installed.";

        public static class GitConfig
        {
            public const string GVFSPrefix = "gvfs.";
            public const string MaxRetriesConfig = GVFSPrefix + "max-retries";
            public const string TimeoutSecondsConfig = GVFSPrefix + "timeout-seconds";
            public const string ReadTimeoutSecondsConfig = GVFSPrefix + "read-timeout-seconds";
            public const string GitStatusCacheBackoffConfig = GVFSPrefix + "status-cache-backoff-seconds";
            public const string MaxActiveEnumerationsConfig = GVFSPrefix + "max-active-enumerations";
            public const string MountId = GVFSPrefix + "mount-id";
            public const string EnlistmentId = GVFSPrefix + "enlistment-id";
            public const string CacheServer = GVFSPrefix + "cache-server";
            public const string PrefetchCacheServer = GVFSPrefix + "prefetch.cache-server";
            public const string GetCacheServer = GVFSPrefix + "get.cache-server";
            public const string PostCacheServer = GVFSPrefix + "post.cache-server";
            public const string SizesCacheServer = GVFSPrefix + "sizes.cache-server";
            public const string DeprecatedCacheEndpointSuffix = ".cache-server-url";
            public const string HooksPrefix = GitConfig.GVFSPrefix + "clone.default-";
            public const string GVFSTelemetryId = GitConfig.GVFSPrefix + "telemetry-id";
            public const string GVFSTelemetryPipe = GitConfig.GVFSPrefix + "telemetry-pipe";
            public const string IKey = GitConfig.GVFSPrefix + "ikey";
            public const string HooksExtension = ".hooks";

            /* Intended to be a temporary config to allow testing of distrusting pack indexes from cache server
             * before it is enabled by default. */
            public const string TrustPackIndexes = GVFSPrefix + "trust-pack-indexes";
            public const bool TrustPackIndexesDefault = true;

            /* Kill switch for the destructive part of packfile-maintenance corruption recovery: when
             * false, GVFS still detects and reports corrupt packs but does not delete them (or later
             * prefetch packs) and does not request a restoring prefetch. Detection/telemetry is
             * unaffected; the non-destructive multi-pack-index rewrite still runs. */
            public const string EnablePackfileRecovery = GVFSPrefix + "enable-packfile-recovery";
            public const bool EnablePackfileRecoveryDefault = true;

            public const string ShowHydrationStatus = GVFSPrefix + "show-hydration-status";
            public const bool ShowHydrationStatusDefault = false;

            public const string PlaceholderLockWaitMs = GVFSPrefix + "placeholder-lock-wait-ms";
            public const int PlaceholderLockWaitMsDefault = 0;
            public const int PlaceholderLockWaitMsMaximum = 60000;

            public const string OptimisticCloneCheckout = GVFSPrefix + "optimistic-clone-checkout";
            public const bool OptimisticCloneCheckoutDefault = false;

            /* Gates the CLI mount-progress display layer (progress phase strings surfaced
             * over the named pipe during `gvfs mount`). Disabled by default so stabilization
             * builds keep the reliability-relevant early-pipe infrastructure without shipping
             * the newer progress-display behavior. The early pipe, HandleRequest Mounting
             * guard, volatile currentState, and null-safe GetStatus are always on regardless. */
            public const string MountProgress = GVFSPrefix + "mount-progress";
            public const bool MountProgressDefault = false;

            /* Opt-in switch for NUL-delimited streaming of large "-z" git status/diff output.
             * Default false: use the bounded-buffer path with its truncation fail-safes (the proven
             * behavior). Set true to stream instead, which processes an arbitrarily large result
             * without buffering it. Off by default per the feature-flag convention so the rollout
             * infrastructure can enable streaming gradually. */
            public const string StreamGitStatusOutput = GVFSPrefix + "stream-git-status-output";
            public const bool StreamGitStatusOutputDefault = false;

            /* Optional watchdog for the streaming status/diff read: kill the git process if it does
             * not finish within this many seconds. Default -1 (infinite / disabled) so a legitimately
             * long status on a very large working tree is never killed; operators can opt in. */
            public const string GitStatusStreamTimeoutSeconds = GVFSPrefix + "git-status-stream-timeout-seconds";
            public const int GitStatusStreamTimeoutSecondsDefault = -1;

            public const string MaxHttpConnectionsConfig = GVFSPrefix + "max-http-connections";

            public const string PrefetchUseIdx = GVFSPrefix + "prefetch-use-idx";
            public const bool PrefetchUseIdxDefault = false;

            /* Gates the background (fire-and-forget) auth + /gvfs/config behavior on
             * mount when a cache server is configured locally. When false (default),
             * mount blocks on auth/config synchronously before starting virtualization.
             * When true, auth runs in the background so mount is not delayed. */
            public const string BackgroundCacheAuth = GVFSPrefix + "background-cache-auth";
            public const bool BackgroundCacheAuthDefault = false;

            public const string PrefetchOffload = GVFSPrefix + "prefetch-offload";
            public const bool PrefetchOffloadDefault = false;

            /* Requests sparse-index support (git index.sparse). 'gvfs sparse-index --enable' and
             * 'gvfs clone --sparse-index' set it, and '--disable' removes it. The state file
             * DotGVFS.SparseIndexState records whether the
             * sparse index is on, and every reader uses that file (see Sparse.SparseIndexState). The
             * mount refuses to start when this setting does not agree with the file, and it reports
             * a change while it runs. */
            public const string AutoSparseIndex = GVFSPrefix + "auto-sparse-index";
            public const bool AutoSparseIndexDefault = false;

            /* Lets a projection build of a sparse index reuse the folders of an unchanged tree
             * from the previous build. For diagnostics only: false makes every build read every
             * tree. The mount reads it when it starts. */
            public const string SparseIndexSubtreeReuse = GVFSPrefix + "sparse-index-subtree-reuse";
            public const bool SparseIndexSubtreeReuseDefault = true;
        }

        public static class LocalGVFSConfig
        {
            public const string USNJournalUpdates = "usn.updateDirectories";
        }

        public static class GitStatusCache
        {
            public const string EnableGitStatusCacheTokenFile = "EnableGitStatusCacheToken.dat";
        }

        public static class Service
        {
            public const string ServiceName = "GVFS.Service";
            public const string LogDirectory = "Logs";
        }

        public static class MediaTypes
        {
            public const string PrefetchPackFilesAndIndexesMediaType = "application/x-gvfs-timestamped-packfiles-indexes";
            public const string LooseObjectMediaType = "application/x-git-loose-object";
            public const string CustomLooseObjectsMediaType = "application/x-gvfs-loose-objects";
            public const string PackFileMediaType = "application/x-git-packfile";
        }

        public static class Endpoints
        {
            public const string GVFSConfig = "/gvfs/config";
            public const string GVFSObjects = "/gvfs/objects";
            public const string GVFSPrefetch = "/gvfs/prefetch";
            public const string GVFSSizes = "/gvfs/sizes";
            public const string InfoRefs = "/info/refs?service=git-upload-pack";
        }

        public static class SpecialGitFiles
        {
            public const string GitAttributes = ".gitattributes";
            public const string GitIgnore = ".gitignore";
        }

        public static class LogFileTypes
        {
            public const string MountPrefix = "mount";
            public const string UpgradePrefix = "productupgrade";

            public const string Clone = "clone";
            public const string Dehydrate = "dehydrate";
            public const string Health = "health";
            public const string MountVerb = MountPrefix + "_verb";
            public const string MountProcess = MountPrefix + "_process";
            public const string MountUpgrade = MountPrefix + "_repoupgrade";
            public const string Prefetch = "prefetch";
            public const string Repair = "repair";
            public const string Service = "service";
            public const string Sparse = "sparse";
            public const string SparseIndex = "sparse_index";
            public const string UpgradeVerb = UpgradePrefix + "_verb";
            public const string UpgradeProcess = UpgradePrefix + "_process";
            public const string UpgradeSystemInstaller = UpgradePrefix + "_system_installer";
        }

        public static class DotGVFS
        {
            public const string CorruptObjectsName = "CorruptObjects";
            public const string LogName = "logs";
            public const string MountLock = "mount.lock";

            /// <summary>
            /// The mount creates this file when a working-tree change needs a sparse-index cone
            /// change that the index does not have yet. The pre-command hook checks it.
            /// </summary>
            public const string ConeChangePending = "ConeChangePending";

            /// <summary>
            /// The record that the sparse index is on for the enlistment. Only
            /// <c>gvfs sparse-index</c> and <c>gvfs clone --sparse-index</c> write it, and only
            /// <c>gvfs sparse-index</c> deletes it, while no mount runs and under the mount lock. It is in the
            /// <c>.gvfs</c> folder of the primary enlistment. See <see cref="Sparse.SparseIndexState"/>.
            /// </summary>
            public const string SparseIndexState = "SparseIndexState";

            /// <summary>
            /// The mount creates this file when the sparse-index settings in the Git config do not
            /// agree with <see cref="SparseIndexState"/>. It holds the lines that describe the
            /// problem. The pre-command hook checks it.
            /// </summary>
            public const string SparseIndexMismatch = "SparseIndexMismatch";

            public static class Databases
            {
                public const string Name = "databases";

                public static readonly string BackgroundFileSystemTasks = Path.Combine(Name, "BackgroundGitOperations.dat");
                public static readonly string PlaceholderList = Path.Combine(Name, "PlaceholderList.dat");
                public static readonly string ModifiedPaths = Path.Combine(Name, "ModifiedPaths.dat");
                public static readonly string RepoMetadata = Path.Combine(Name, "RepoMetadata.dat");
                public static readonly string VFSForGit = Path.Combine(Name, "VFSForGit.sqlite");
            }

            public static class GitStatusCache
            {
                public const string Name = "gitStatusCache";
                public static readonly string CachePath = Path.Combine(Name, "GitStatusCache.dat");
            }

            public static class HydrationStatus
            {
                public static readonly string DisabledMarkerFile = Path.Combine("gitStatusCache", "HydrationStatusDisabled.dat");
            }
        }

        public static class DotGit
        {
            public const string Root = ".git";
            public const string HeadName = "HEAD";
            public const string GitDirPrefix = "gitdir: ";
            public const string CommonDirName = "commondir";
            public const string WorktreeConfigName = "config.worktree";
            public const string WorktreesName = "worktrees";
            public const string SkipCleanCheckName = "skip-clean-check";
            public const string IndexName = "index";
            public const string PackedRefsName = "packed-refs";
            public const string LockExtension = ".lock";

            public static readonly string Config = Path.Combine(DotGit.Root, "config");
            public static readonly string Head = Path.Combine(DotGit.Root, HeadName);
            public static readonly string BisectStart = Path.Combine(DotGit.Root, "BISECT_START");
            public static readonly string CherryPickHead = Path.Combine(DotGit.Root, "CHERRY_PICK_HEAD");
            public static readonly string MergeHead = Path.Combine(DotGit.Root, "MERGE_HEAD");
            public static readonly string RevertHead = Path.Combine(DotGit.Root, "REVERT_HEAD");
            public static readonly string RebaseApply = Path.Combine(DotGit.Root, "rebase_apply");
            public static readonly string Index = Path.Combine(DotGit.Root, IndexName);
            public static readonly string IndexLock = Path.Combine(DotGit.Root, IndexName + LockExtension);
            public static readonly string PackedRefs = Path.Combine(DotGit.Root, PackedRefsName);
            public static readonly string Shallow = Path.Combine(DotGit.Root, "shallow");

            public static class Logs
            {
                public const string RootName = "logs";
                public static readonly string HeadName = "HEAD";

                public static readonly string Root = Path.Combine(DotGit.Root, RootName);
                public static readonly string Head = Path.Combine(Logs.Root, Logs.HeadName);

                /// <summary>Path relative to the git directory (e.g., "logs/HEAD").</summary>
                public static readonly string HeadRelativePath = Path.Combine(RootName, HeadName);
            }

            public static class Hooks
            {
                public const string LoaderExecutable = "GitHooksLoader.exe";
                public const string PreCommandHookName = "pre-command";
                public const string PostCommandHookName = "post-command";
                public const string ReadObjectName = "read-object";
                public const string VirtualFileSystemName = "virtual-filesystem";
                public const string PostIndexChangedName = "post-index-change";
                public const string RootName = "hooks";
                public static readonly string Root = Path.Combine(DotGit.Root, RootName);
                public static readonly string PreCommandPath = Path.Combine(Hooks.Root, PreCommandHookName);
                public static readonly string PostCommandPath = Path.Combine(Hooks.Root, PostCommandHookName);
                public static readonly string ReadObjectPath = Path.Combine(Hooks.Root, ReadObjectName);
                public static readonly string VirtualFileSystemPath = Path.Combine(Hooks.Root, VirtualFileSystemName);
                public static readonly string PostIndexChangedPath = Path.Combine(Hooks.Root, PostIndexChangedName);
            }

            public static class Info
            {
                public const string Name = "info";
                public const string ExcludeName = "exclude";
                public const string AlwaysExcludeName = "always_exclude";
                public const string SparseCheckoutName = "sparse-checkout";

                public static readonly string Root = Path.Combine(DotGit.Root, Info.Name);
                public static readonly string SparseCheckoutPath = Path.Combine(Info.Root, Info.SparseCheckoutName);
                public static readonly string ExcludePath = Path.Combine(Info.Root, ExcludeName);
                public static readonly string AlwaysExcludePath = Path.Combine(Info.Root, AlwaysExcludeName);
            }

            public static class Objects
            {
                public static readonly string Root = Path.Combine(DotGit.Root, "objects");

                public static class Info
                {
                    public static readonly string Root = Path.Combine(Objects.Root, "info");
                    public static readonly string Alternates = Path.Combine(Info.Root, "alternates");

                    /// <summary>Path relative to the git directory (e.g., "objects/info/alternates").</summary>
                    public static readonly string AlternatesRelativePath = Path.Combine("objects", "info", "alternates");
                }

                public static class Pack
                {
                    public static readonly string Name = "pack";
                    public static readonly string Root = Path.Combine(Objects.Root, Name);
                }
            }

            public static class Refs
            {
                public static readonly string Root = Path.Combine(DotGit.Root, "refs");

                public static class Heads
                {
                    public static readonly string Root = Path.Combine(DotGit.Refs.Root, "heads");
                    public static readonly string RootFolder = Heads.Root + Path.DirectorySeparatorChar;
                }
            }
        }

        public static class InstallationCapabilityFiles
        {
            public const string OnDiskVersion16CapableInstallation = "OnDiskVersion16CapableInstallation.dat";
        }

        public static class VerbParameters
        {
                public const string InternalUseOnly = "internal_use_only";

            public static class Mount
            {
                public const string StartedByService = "StartedByService";
                public const string StartedByVerb = "StartedByVerb";
                public const string Verbosity = "verbosity";
                public const string Keywords = "keywords";
                public const string DebugWindow = "debug-window";

                public const string DefaultVerbosity = "Informational";
                public const string DefaultKeywords = "Any";
            }

            public static class Unmount
            {
                public const string SkipLock = "skip-wait-for-lock";
            }
        }
    }
}
