using GVFS.Common.Tracing;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace GVFS.Common.Git
{
    /// <summary>
    /// In-process wrapper over libgit2 (git2.dll) for local Git object, tree, blob, and
    /// config lookups without spawning git.exe.
    /// </summary>
    /// <remarks>
    /// libgit2 marshalling contract: libgit2 treats EVERY string it receives and returns as
    /// UTF-8 (paths, revspecs, config keys and values, error messages). The default marshalling
    /// for a bare <c>[DllImport]</c> string parameter is <see cref="CharSet.Ansi"/>, which encodes
    /// through the Windows ANSI code page and silently corrupts (or drops, as '?') any non-ASCII
    /// byte — for example a repository path under a non-English Windows user name. When adding a
    /// new libgit2 P/Invoke to <see cref="Native"/>, annotate every <c>string</c> parameter,
    /// <c>out string</c> parameter, string return value, and string struct field with
    /// <c>[MarshalAs(UnmanagedType.LPUTF8Str)]</c>. Do NOT use <see cref="CharSet.Unicode"/> — that
    /// marshals UTF-16, which libgit2 does not accept. For a libgit2 function that returns a borrowed
    /// pointer owned by libgit2 (for example <c>git_config_get_string</c>), marshal it as
    /// <see cref="IntPtr"/> and copy with <see cref="Marshal.PtrToStringUTF8(IntPtr)"/> so the
    /// interop marshaller does not free libgit2's heap memory.
    /// </remarks>
    public partial class LibGit2Repo : IDisposable
    {
        // Of the includeIf conditions, libgit2 evaluates only these the way git.exe does. It skips
        // others, such as hasconfig:remote.*.url, and it can apply onbranch: on a detached HEAD.
        private static readonly string[] IncludeConditionsLibGit2EvaluatesLikeGit =
        {
            "gitdir:",
            "gitdir/i:",
        };

        private bool disposedValue = false;
        private bool initializedNative = false;
        private IntPtr odbHandle = IntPtr.Zero;
        private readonly Action<TimeSpan> configReadDelay;
        private readonly int configReadMaxAttempts;
        private readonly bool openFromEnvironment;

        public delegate void MultiVarConfigCallback(string value);

        /// <summary>
        /// Reads a boolean config value with git.exe. <paramref name="value"/> is null when the key
        /// is unset. Returns false and sets <paramref name="error"/> when the read fails.
        /// </summary>
        public delegate bool TryReadConfigBoolWithGit(string key, out bool? value, out string error);

        public LibGit2Repo(ITracer tracer, string repoPath)
            : this(tracer, repoPath, GitConfigReadRetry.Delay, GitConfigReadRetry.MaxAttempts)
        {
        }

        internal LibGit2Repo(ITracer tracer, string repoPath, Action<TimeSpan> configReadDelay, int configReadMaxAttempts)
            : this(tracer, repoPath, configReadDelay, configReadMaxAttempts, openFromEnvironment: false)
        {
        }

        /// <param name="openFromEnvironment">
        /// Opens the repository with GIT_REPOSITORY_OPEN_FROM_ENV, so that its config honors
        /// GIT_CONFIG_GLOBAL, GIT_CONFIG_SYSTEM, and GIT_CONFIG_NOSYSTEM as git.exe does. The
        /// environment also selects the index and object directories, so use this only to read config.
        /// </param>
        internal LibGit2Repo(ITracer tracer, string repoPath, Action<TimeSpan> configReadDelay, int configReadMaxAttempts, bool openFromEnvironment)
        {
            this.Tracer = tracer;
            this.configReadDelay = configReadDelay ?? GitConfigReadRetry.Delay;
            this.configReadMaxAttempts = configReadMaxAttempts;
            this.openFromEnvironment = openFromEnvironment;

            InitNative();
            this.initializedNative = true;

            // Opening the repo parses .git\config, so it is subject to the same transient failures as a config read.
            IntPtr repoHandle = IntPtr.Zero;
            string reason = null;
            Native.ResultCode openResult = GitConfigReadRetry.InvokeResult(
                "repository open",
                () =>
                {
                    Native.ResultCode result = TryOpenRepo(repoPath, out repoHandle);
                    reason = result == Native.ResultCode.Success ? null : GetLastNativeError();
                    return result;
                },
                (Native.ResultCode result) => result != Native.ResultCode.Success && GitConfigReadRetry.IsTransientFileAccessError(reason),
                tracer,
                this.configReadDelay,
                this.configReadMaxAttempts);

            if (openResult != Native.ResultCode.Success)
            {
                string message = "Couldn't open repo at " + repoPath + ": " + reason;
                tracer.RelatedWarning(10139, message);

                if (!reason.EndsWith(" is not owned by current user")
                    || !CheckSafeDirectoryConfigForCaseSensitivityIssue(tracer, repoPath, out repoHandle))
                {
                    ShutdownNative();

                    // The native reference is released, so the finalizer must not release it again.
                    this.disposedValue = true;
                    GC.SuppressFinalize(this);
                    throw new InvalidDataException(message);
                }
            }

            this.RepoHandle = repoHandle;
        }

        protected LibGit2Repo()
            : this(NullTracer.Instance)
        {
        }

        protected LibGit2Repo(ITracer tracer)
            : this(tracer, GitConfigReadRetry.Delay)
        {
        }

        protected LibGit2Repo(ITracer tracer, Action<TimeSpan> configReadDelay)
        {
            this.Tracer = tracer;
            this.configReadDelay = configReadDelay ?? GitConfigReadRetry.Delay;
            this.configReadMaxAttempts = GitConfigReadRetry.MaxAttempts;
        }

        ~LibGit2Repo()
        {
            this.Dispose(false);
        }

        protected ITracer Tracer { get; }
        protected IntPtr RepoHandle { get; private set; }

        public Native.ObjectTypes? GetObjectType(string sha)
        {
            IntPtr objHandle;
            if (Native.RevParseSingle(out objHandle, this.RepoHandle, sha) != Native.ResultCode.Success)
            {
                return null;
            }

            try
            {
                return Native.Object.GetType(objHandle);
            }
            finally
            {
                Native.Object.Free(objHandle);
            }
        }

        public virtual string GetTreeSha(string commitish)
        {
            IntPtr objHandle;
            if (Native.RevParseSingle(out objHandle, this.RepoHandle, commitish) != Native.ResultCode.Success)
            {
                return null;
            }

            try
            {
                switch (Native.Object.GetType(objHandle))
                {
                    case Native.ObjectTypes.Commit:
                        GitOid output = Native.IntPtrToGitOid(Native.Commit.GetTreeId(objHandle));
                        return output.ToString();
                }
            }
            finally
            {
                Native.Object.Free(objHandle);
            }

            return null;
        }

        public virtual bool CommitAndRootTreeExists(string commitish, out string treeSha)
        {
            treeSha = this.GetTreeSha(commitish);
            if (treeSha == null)
            {
                return false;
            }

            return this.ObjectExists(treeSha.ToString());
        }

        public virtual bool ObjectExists(string sha)
        {
            IntPtr odb = this.odbHandle;
            if (odb == IntPtr.Zero)
            {
                if (Native.Odb.GetOdb(out IntPtr newOdb, this.RepoHandle) != Native.ResultCode.Success)
                {
                    return this.ObjectExistsFallback(sha);
                }

                IntPtr existing = Interlocked.CompareExchange(ref this.odbHandle, newOdb, IntPtr.Zero);
                if (existing != IntPtr.Zero)
                {
                    // Another thread won the race — free our duplicate and use theirs
                    Native.Odb.Free(newOdb);
                    odb = existing;
                }
                else
                {
                    odb = newOdb;
                }
            }

            GitOid oid;
            if (Native.Odb.OidFromStr(out oid, sha) != Native.ResultCode.Success)
            {
                return false;
            }

            return Native.Odb.Exists(odb, ref oid) == 1;
        }

        private bool ObjectExistsFallback(string sha)
        {
            IntPtr objHandle;
            if (Native.RevParseSingle(out objHandle, this.RepoHandle, sha) != Native.ResultCode.Success)
            {
                return false;
            }

            Native.Object.Free(objHandle);
            return true;
        }

        /// <summary>
        /// Checks whether the object can be fully parsed by libgit2 (not just that it exists).
        /// Use this when you need to detect corrupt objects. For simple existence checks,
        /// prefer <see cref="ObjectExists"/> which is faster.
        /// </summary>
        public virtual bool ObjectCanBeParsed(string sha)
        {
            IntPtr objHandle;
            if (Native.RevParseSingle(out objHandle, this.RepoHandle, sha) != Native.ResultCode.Success)
            {
                return false;
            }

            Native.Object.Free(objHandle);
            return true;
        }

        public virtual bool TryCopyBlob(string sha, Action<Stream, long> writeAction)
        {
            IntPtr objHandle;
            if (Native.RevParseSingle(out objHandle, this.RepoHandle, sha) != Native.ResultCode.Success)
            {
                return false;
            }

            try
            {
                unsafe
                {
                    switch (Native.Object.GetType(objHandle))
                    {
                        case Native.ObjectTypes.Blob:
                            byte* originalData = Native.Blob.GetRawContent(objHandle);
                            long originalSize = Native.Blob.GetRawSize(objHandle);

                            // TODO 938696: UnmanagedMemoryStream marshals content even for CopyTo
                            // If GetRawContent changed to return IntPtr and ProjFS changed WriteBuffer to expose an IntPtr,
                            // We could probably pinvoke memcpy and avoid marshalling.
                            using (Stream mem = new UnmanagedMemoryStream(originalData, originalSize))
                            {
                                writeAction(mem, originalSize);
                            }

                            break;
                        default:
                            throw new NotSupportedException("Copying object types other than blobs is not supported.");
                    }
                }
            }
            finally
            {
                Native.Object.Free(objHandle);
            }

            return true;
        }

        /// <summary>
        /// Get the list of missing subtrees for the given treeSha.
        /// </summary>
        /// <param name="treeSha">Tree to look up</param>
        /// <param name="missingSubtrees">SHAs of subtrees of this tree which are not downloaded yet.</param>
        public virtual string[] GetMissingSubTrees(string treeSha)
        {
            List<string> missingSubtreesList = new List<string>();
            IntPtr treeHandle;
            if (Native.RevParseSingle(out treeHandle, this.RepoHandle, treeSha) != Native.ResultCode.Success
                || treeHandle == IntPtr.Zero)
            {
                return Array.Empty<string>();
            }

            try
            {
                if (Native.Object.GetType(treeHandle) != Native.ObjectTypes.Tree)
                {
                    return Array.Empty<string>();
                }

                uint entryCount = Native.Tree.GetEntryCount(treeHandle);
                for (uint i = 0; i < entryCount; i++)
                {
                    if (this.IsMissingSubtree(treeHandle, i, out string entrySha))
                    {
                        missingSubtreesList.Add(entrySha);
                    }
                }
            }
            finally
            {
                Native.Object.Free(treeHandle);
            }

            return missingSubtreesList.ToArray();
        }

        /// <summary>
        /// Get a config value from the repo's git config.
        /// </summary>
        /// <param name="name">Name of the config entry</param>
        /// <returns>The config value, or null if not found.</returns>
        public virtual string GetConfigString(string name)
        {
            return GitConfigReadRetry.InvokeCatching(
                name,
                () => this.GetConfigStringOnce(name),
                GitConfigReadRetry.IsTransientLibGit2Error,
                this.Tracer,
                this.configReadDelay,
                this.configReadMaxAttempts);
        }

        protected virtual string GetConfigStringOnce(string name)
        {
            IntPtr configHandle;
            if (Native.Config.GetConfig(out configHandle, this.RepoHandle) != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to get config handle: {Native.GetLastError()}");
            }
            try
            {
                return ReadConfigSnapshot(configHandle, name, rejectIncludesLibGit2Ignores: false,
                    snapshot => ReadSnapshotString(snapshot, name));
            }
            finally
            {
                Native.Config.Free(configHandle);
            }
        }

        private static TResult ReadConfigSnapshot<TResult>(
            IntPtr configHandle,
            string description,
            bool rejectIncludesLibGit2Ignores,
            Func<IntPtr, TResult> read,
            int ignoredLevels = 0)
        {
            // git_config_get_string returns a borrowed pointer whose lifetime is tied to the
            // config, so libgit2 only allows it on a snapshot (read-only) config. Calling it on
            // the live config returned by git_repository_config fails with "get_string called on
            // a live config object". Snapshot the config first, then read the string from it.
            IntPtr snapshotHandle;
            if (Native.Config.Snapshot(out snapshotHandle, configHandle) != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to snapshot config for '{description}': {Native.GetLastError()}");
            }

            try
            {
                if (rejectIncludesLibGit2Ignores)
                {
                    ThrowIfUserConfigFilesDifferFromGit();

                    string include = FindIncludeLibGit2EvaluatesDifferently(snapshotHandle, ignoredLevels);
                    if (include != null)
                    {
                        throw new LibGit2Exception($"Config has an include that libgit2 does not evaluate like git: {include}");
                    }
                }

                return read(snapshotHandle);
            }
            finally
            {
                Native.Config.Free(snapshotHandle);
            }
        }

        private static string ReadSnapshotString(IntPtr snapshotHandle, string name)
        {
            Native.ResultCode result = Native.Config.GetString(out IntPtr pointer, snapshotHandle, name);
            if (result == Native.ResultCode.NotFound)
            {
                return null;
            }

            if (result != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to get config value for '{name}': {Native.GetLastError()}");
            }

            return pointer == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(pointer);
        }

        /// <summary>
        /// Throws when libgit2 reads a different global or XDG config file than git.exe. git for
        /// Windows uses one home directory: HOME, else HOMEDRIVE and HOMEPATH, else USERPROFILE.
        /// libgit2 uses the first of these directories that contains the file. For the XDG file,
        /// libgit2 looks under XDG_CONFIG_HOME, then APPDATA, then LOCALAPPDATA, then the home
        /// directories. git for Windows also reads %APPDATA%\Git\config as the XDG file when
        /// XDG_CONFIG_HOME is not set, but it never reads LOCALAPPDATA. This check expects only
        /// the XDG_CONFIG_HOME or home-directory file, so a file under APPDATA or LOCALAPPDATA
        /// makes it throw, and the read then uses git.exe.
        /// When GIT_CONFIG_GLOBAL is set, the check does not run: both read that file as global
        /// config, and <see cref="GitConfigEnvironment.GetLevelsGitDoesNotRead"/> removes the XDG file.
        /// </summary>
        private static void ThrowIfUserConfigFilesDifferFromGit()
        {
            if (Environment.GetEnvironmentVariable(GitConfigEnvironment.GlobalVariable) != null)
            {
                return;
            }

            string home = GetGitForWindowsHomeDirectory();
            string xdgConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            string gitGlobal = home == null ? null : Path.Combine(home, ".gitconfig");
            string gitXdg = !string.IsNullOrEmpty(xdgConfigHome)
                ? Path.Combine(xdgConfigHome, "git", "config")
                : home == null ? null : Path.Combine(home, ".config", "git", "config");

            ThrowIfFileDiffersFromGit("global", FindConfigFile(Native.Config.FindGlobal, "global"), gitGlobal);
            ThrowIfFileDiffersFromGit("XDG", FindConfigFile(Native.Config.FindXdg, "XDG"), gitXdg);
        }

        private static string GetGitForWindowsHomeDirectory()
        {
            string home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrEmpty(home))
            {
                return home;
            }

            string homeDrive = Environment.GetEnvironmentVariable("HOMEDRIVE");
            string homePath = Environment.GetEnvironmentVariable("HOMEPATH");
            if (!string.IsNullOrEmpty(homeDrive) && !string.IsNullOrEmpty(homePath) && Directory.Exists(homeDrive + homePath))
            {
                return homeDrive + homePath;
            }

            string userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
            return string.IsNullOrEmpty(userProfile) ? null : userProfile;
        }

        private delegate Native.ResultCode FindConfigFileFunction(ref Native.Config.GitBuf path);

        /// <summary>
        /// Returns the path of the config file that libgit2 finds for a level, or null when the file
        /// does not exist.
        /// </summary>
        private static string FindConfigFile(FindConfigFileFunction find, string level)
        {
            Native.Config.GitBuf buffer = default(Native.Config.GitBuf);
            try
            {
                Native.ResultCode resultCode = find(ref buffer);
                if (resultCode == Native.ResultCode.NotFound)
                {
                    return null;
                }

                if (resultCode != Native.ResultCode.Success)
                {
                    throw new LibGit2Exception($"Failed to find the {level} config file: {Native.GetLastError()}");
                }

                return Marshal.PtrToStringUTF8(buffer.Ptr, checked((int)buffer.Size.ToUInt64()));
            }
            finally
            {
                Native.Config.DisposeBuf(ref buffer);
            }
        }

        private static void ThrowIfFileDiffersFromGit(string level, string libGit2Path, string gitPath)
        {
            if (gitPath != null && !File.Exists(gitPath))
            {
                gitPath = null;
            }

            libGit2Path = libGit2Path == null ? null : Path.GetFullPath(libGit2Path);
            gitPath = gitPath == null ? null : Path.GetFullPath(gitPath);
            if (!string.Equals(libGit2Path, gitPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new LibGit2Exception(
                    $"libgit2 reads the {level} config file '{libGit2Path ?? "<none>"}', but git reads '{gitPath ?? "<none>"}'");
            }
        }

        /// <summary>
        /// Returns the first include ("name = path") that libgit2 can evaluate differently from
        /// git.exe, or null. Skips the levels in <paramref name="ignoredLevels"/>, which git.exe does not read.
        /// </summary>
        private static string FindIncludeLibGit2EvaluatesDifferently(IntPtr configHandle, int ignoredLevels)
        {
            const string ConditionalPrefix = "includeif.";
            const string Suffix = ".path";

            string differentInclude = null;
            Native.Config.GitConfigMultivarCallback callback = (entryPtr, payload) =>
            {
                try
                {
                    Native.Config.GitConfigEntry entry = Marshal.PtrToStructure<Native.Config.GitConfigEntry>(entryPtr);
                    if (IsIgnoredLevel(entry.Level, ignoredLevels))
                    {
                        return Native.ResultCode.Success;
                    }

                    string entryName = entry.GetName();

                    // git.exe fails for an include without a value. libgit2 ignores it.
                    string path = entry.GetValue();
                    if (path != null && IsIncludeLibGit2EvaluatesLikeGit(entryName, path, ConditionalPrefix, Suffix))
                    {
                        return Native.ResultCode.Success;
                    }

                    differentInclude = entryName + " = " + (path ?? "<no value>");
                }
                catch (Exception e)
                {
                    // An exception must not cross the native callback boundary.
                    differentInclude = "<unreadable entry: " + e.Message + ">";
                }

                return Native.ResultCode.Failure;
            };

            Native.ResultCode resultCode = Native.Config.ForeachMatch(configHandle, @"^include(if\..*)?\.path$", callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            if (differentInclude == null && resultCode != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to enumerate include config: {Native.GetLastError()}");
            }

            return differentInclude;
        }

        private static bool IsIncludeLibGit2EvaluatesLikeGit(string entryName, string path, string conditionalPrefix, string suffix)
        {
            // git.exe expands %(prefix) to its installation directory. libgit2 skips the include.
            if (path.IndexOf("%(prefix)", StringComparison.Ordinal) >= 0)
            {
                return false;
            }

            if (!entryName.StartsWith(conditionalPrefix, StringComparison.Ordinal))
            {
                return true;
            }

            string condition = entryName.Substring(conditionalPrefix.Length, entryName.Length - conditionalPrefix.Length - suffix.Length);
            foreach (string evaluated in IncludeConditionsLibGit2EvaluatesLikeGit)
            {
                if (condition.StartsWith(evaluated, StringComparison.Ordinal))
                {
                    // git.exe treats a pattern that starts with a slash as a path without a drive.
                    // libgit2 matches it anywhere, as if it started with "**".
                    string pattern = condition.Substring(evaluated.Length);
                    return !pattern.StartsWith("/", StringComparison.Ordinal) && !pattern.StartsWith("\\", StringComparison.Ordinal);
                }
            }

            return false;
        }

        public virtual bool? GetConfigBool(string name)
        {
            return GitConfigReadRetry.InvokeCatching(
                name,
                () => this.GetConfigBoolOnce(name),
                GitConfigReadRetry.IsTransientLibGit2Error,
                this.Tracer,
                this.configReadDelay,
                this.configReadMaxAttempts);
        }

        protected virtual bool? GetConfigBoolOnce(string name)
        {
            IntPtr configHandle;
            if (Native.Config.GetConfig(out configHandle, this.RepoHandle) != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to get config handle: {Native.GetLastError()}");
            }
            try
            {
                bool value;
                Native.ResultCode resultCode = Native.Config.GetBool(out value, configHandle, name);
                if (resultCode == Native.ResultCode.NotFound)
                {
                    return null;
                }
                else if (resultCode != Native.ResultCode.Success)
                {
                    throw new LibGit2Exception($"Failed to get config value for '{name}': {Native.GetLastError()}");
                }

                return value;
            }
            finally
            {
                Native.Config.Free(configHandle);
            }
        }

        /// <summary>
        /// Reads a boolean config value from this already-open repo, falling back to
        /// <paramref name="defaultValue"/> if the key is unset or the read fails for any reason
        /// (e.g. a corrupt/unreadable config).
        /// </summary>
        public bool GetConfigBoolOrDefault(string key, bool defaultValue)
        {
            try
            {
                return this.GetConfigBool(key) ?? defaultValue;
            }
            catch (Exception e)
            {
                this.Tracer.RelatedWarning(10140, $"Failed to read {key} config, using default: {e.Message}");
                return defaultValue;
            }
        }

        /// <summary>
        /// The git.exe arguments that read <paramref name="key"/> for <see cref="TryParseConfigBoolOutput"/>.
        /// </summary>
        internal static string GetConfigBoolArguments(string key)
        {
            return "config --type=bool " + key;
        }

        /// <summary>
        /// Parses the result of <c>git config --type=bool</c>. Git normalizes a boolean to "true" or
        /// "false", exits with 1 when the key is unset, and fails when the value is not a boolean.
        /// </summary>
        internal static bool TryParseConfigBoolOutput(string key, int exitCode, string output, string errors, out bool? value, out string error)
        {
            value = null;
            error = null;

            if (exitCode == 1 && string.IsNullOrWhiteSpace(errors))
            {
                return true;
            }

            string trimmedOutput = output?.Trim();
            if (exitCode != 0 || !bool.TryParse(trimmedOutput, out bool parsed))
            {
                error = $"Error while reading '{key}' from config: exit code {exitCode}, output '{trimmedOutput}', errors '{errors?.Trim()}'";
                return false;
            }

            value = parsed;
            return true;
        }

        /// <summary>
        /// Reads every value of each name from one config snapshot of the repo at
        /// <paramref name="repoPath"/>, or of the global, XDG, and system config when
        /// <paramref name="repoPath"/> is null. The files are those that git.exe reads under the
        /// process environment: GIT_CONFIG_GLOBAL, GIT_CONFIG_SYSTEM, and GIT_CONFIG_NOSYSTEM select
        /// them (<see cref="GitConfigEnvironment.GetLevelsGitDoesNotRead"/>). Fails when the config has
        /// an include that libgit2 can evaluate differently from git.exe, or when libgit2 finds a
        /// different global or XDG file than git.exe. Does not read GIT_CONFIG_COUNT or
        /// GIT_CONFIG_PARAMETERS, and does not check GIT_CONFIG: use <c>GitConfigReader</c>.
        /// The keys of <paramref name="values"/> are the given names, compared ordinally.
        /// </summary>
        internal static bool TryGetConfigEntries(
            ITracer tracer,
            string repoPath,
            string[] names,
            out Dictionary<string, List<string>> values,
            out string error)
        {
            values = null;
            error = null;
            Native.Init();
            IDictionary environment = Environment.GetEnvironmentVariables();
            int ignoredLevels = GitConfigEnvironment.GetLevelsGitDoesNotRead(environment);
            try
            {
                using (LibGit2Repo repo = repoPath == null
                    ? null
                    : new LibGit2Repo(tracer, repoPath, GitConfigReadRetry.Delay, GitConfigReadRetry.MaxAttempts, openFromEnvironment: true))
                {
                    values = GitConfigReadRetry.InvokeCatching(
                        string.Join(", ", names),
                        () =>
                        {
                            IntPtr configHandle = repo == null
                                ? OpenUserAndSystemConfig(environment)
                                : OpenRepoConfig(repo.RepoHandle);
                            try
                            {
                                return ReadConfigSnapshot(configHandle, "configuration group", true, snapshot =>
                                {
                                    Dictionary<string, List<string>> entries =
                                        new Dictionary<string, List<string>>(StringComparer.Ordinal);
                                    foreach (string name in names)
                                    {
                                        List<string> configuredValues = GetMultiVarConfigValues(snapshot, name, ignoredLevels);
                                        if (configuredValues.Count > 0)
                                        {
                                            entries.Add(name, configuredValues);
                                        }
                                    }

                                    return entries;
                                },
                                ignoredLevels);
                            }
                            finally
                            {
                                Native.Config.Free(configHandle);
                            }
                        },
                        GitConfigReadRetry.IsTransientLibGit2Error,
                        tracer,
                        GitConfigReadRetry.Delay);
                }

                return true;
            }
            catch (Exception e) when (e is InvalidDataException || e is LibGit2Exception)
            {
                error = "Error while reading Git configuration: " + DescribeConfigReadFailure(e.Message, ignoredLevels, environment);
                return false;
            }
            finally
            {
                Native.Shutdown();
            }
        }

        /// <summary>
        /// libgit2 opens the files of levels that git.exe does not read, and the files that they
        /// include. A failure to read one of them, such as a sharing violation, does not affect
        /// git.exe. The returned text names the file and keeps the reason, but not in the
        /// "'path': reason" form that <see cref="GitConfigReadRetry.IsTransientFileAccessError"/>
        /// matches, so that the reader reads with git.exe. A failed file that is not a level file
        /// is treated this way only when an ignored level file has an include. A path that a
        /// GIT_CONFIG_GLOBAL or GIT_CONFIG_SYSTEM variable selects is a file that git.exe reads,
        /// even when it is also the path of an ignored level.
        /// </summary>
        internal static string DescribeConfigReadFailure(string message, int ignoredLevels, IDictionary environment)
        {
            try
            {
                GitConfigEnvironment.GetFileSelection(environment, out string global, out string system, out bool noSystem);
                List<string> ignoredFiles = new List<string> { FindConfigFile(Native.Config.FindProgramData, "ProgramData") };
                if (IsIgnoredLevel(GitConfigEnvironment.XdgLevel, ignoredLevels))
                {
                    ignoredFiles.Add(FindConfigFile(Native.Config.FindXdg, "XDG"));
                }

                if (global == GitConfigEnvironment.NullDevice || (!noSystem && system == GitConfigEnvironment.NullDevice))
                {
                    ignoredFiles.Add(GitConfigEnvironment.NullDevice);
                }

                string normalizedMessage = message.Replace('\\', '/');
                foreach (string path in ignoredFiles)
                {
                    // git.exe reads /dev/null as the empty NUL device, so it is ignored even when selected.
                    if (path == null ||
                        (path != GitConfigEnvironment.NullDevice && (IsSameConfigPath(path, global) || (!noSystem && IsSameConfigPath(path, system)))))
                    {
                        continue;
                    }

                    // libgit2 quotes the path in its error text: "... 'C:/path/config': reason".
                    string quotedPath = path.Replace('\\', '/') + "': ";
                    int pathEnd = normalizedMessage.IndexOf(quotedPath, StringComparison.OrdinalIgnoreCase);
                    if (pathEnd >= 0 && (path == GitConfigEnvironment.NullDevice || (pathEnd > 0 && normalizedMessage[pathEnd - 1] == '\'')))
                    {
                        string reason = normalizedMessage.Substring(pathEnd + quotedPath.Length);
                        return $"libgit2 could not read the config file '{path}', which git does not read. Reason: {reason}";
                    }
                }

                // libgit2 also reads the files that an ignored file includes, and its error names the
                // included file. When an ignored file has an include, the failed file can be one that
                // git.exe does not read.
                int separator = normalizedMessage.LastIndexOf("': ", StringComparison.Ordinal);
                if (separator > 0 && GitConfigReadRetry.IsTransientFileAccessError(message))
                {
                    string includingFile = ignoredFiles.Find(path =>
                        path != null &&
                        path != GitConfigEnvironment.NullDevice &&
                        !IsSameConfigPath(path, global) &&
                        (noSystem || !IsSameConfigPath(path, system)) &&
                        HasIncludeSection(path));
                    if (includingFile != null)
                    {
                        int pathStart = normalizedMessage.LastIndexOf('\'', separator - 1);
                        string failedFile = normalizedMessage.Substring(pathStart + 1, separator - pathStart - 1);
                        string reason = normalizedMessage.Substring(separator + 3);
                        return $"libgit2 could not read the config file '{failedFile}'. git does not read '{includingFile}', and that file has an include, so the failed file can be one that git does not read. Reason: {reason}";
                    }
                }
            }
            catch (LibGit2Exception)
            {
                // Keep the original failure.
            }

            return message;
        }

        private static bool IsSameConfigPath(string path, string selected)
        {
            return selected != null &&
                string.Equals(path.Replace('\\', '/').TrimEnd('/'), selected.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True when the config file has an include or includeIf section, or cannot be read.
        /// </summary>
        private static bool HasIncludeSection(string path)
        {
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string text = line.TrimStart();
                        if (text.StartsWith("[", StringComparison.Ordinal) &&
                            text.Substring(1).TrimStart().StartsWith("include", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return true;
            }
        }

        /// <summary>
        /// True when the environment selects Git config that libgit2 cannot select, such as
        /// GIT_CONFIG (<see cref="GitConfigEnvironment.RequiresGit"/>).
        /// </summary>
        internal static bool EnvironmentChangesGitConfig(IDictionary environment)
        {
            return GitConfigEnvironment.RequiresGit(environment);
        }

        private static IntPtr OpenRepoConfig(IntPtr repoHandle)
        {
            if (Native.Config.GetConfig(out IntPtr configHandle, repoHandle) != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to get config handle: {Native.GetLastError()}");
            }

            return configHandle;
        }

        /// <summary>
        /// Opens the global, XDG, and system config files that git.exe reads outside a repository.
        /// git_config_open_default ignores GIT_CONFIG_GLOBAL, GIT_CONFIG_SYSTEM, and GIT_CONFIG_NOSYSTEM,
        /// so this adds each file as libgit2 does for a repository opened with GIT_REPOSITORY_OPEN_FROM_ENV.
        /// It does not add the ProgramData file, which git.exe does not read.
        /// </summary>
        private static IntPtr OpenUserAndSystemConfig(IDictionary environment)
        {
            GitConfigEnvironment.GetFileSelection(environment, out string global, out string system, out bool noSystem);
            if (Native.Config.New(out IntPtr configHandle) != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to create a config handle: {Native.GetLastError()}");
            }

            try
            {
                AddConfigFile(configHandle, global ?? FindConfigFile(Native.Config.FindGlobal, "global"), GitConfigEnvironment.GlobalLevel);
                if (global == null)
                {
                    AddConfigFile(configHandle, FindConfigFile(Native.Config.FindXdg, "XDG"), GitConfigEnvironment.XdgLevel);
                }

                if (!noSystem)
                {
                    AddConfigFile(configHandle, system ?? FindConfigFile(Native.Config.FindSystem, "system"), GitConfigEnvironment.SystemLevel);
                }

                return configHandle;
            }
            catch
            {
                Native.Config.Free(configHandle);
                throw;
            }
        }

        private static void AddConfigFile(IntPtr configHandle, string path, int level)
        {
            // A missing file adds no entries. git.exe opens /dev/null as the NUL device, and
            // libgit2 as a path on the current drive.
            if (path == null || path == GitConfigEnvironment.NullDevice)
            {
                return;
            }

            Native.ResultCode result = Native.Config.AddFileOnDisk(configHandle, path, level, IntPtr.Zero, force: 0);
            if (result != Native.ResultCode.Success && result != Native.ResultCode.NotFound)
            {
                throw new LibGit2Exception($"Failed to add the config file '{path}': {Native.GetLastError()}");
            }
        }

        public void ForEachMultiVarConfig(string key, MultiVarConfigCallback callback)
        {
            List<string> values = GitConfigReadRetry.InvokeCatching(
                key,
                () => this.GetMultiVarConfigValues(key),
                GitConfigReadRetry.IsTransientLibGit2Error,
                this.Tracer,
                this.configReadDelay,
                this.configReadMaxAttempts);

            foreach (string value in values)
            {
                callback(value);
            }
        }

        public static void ForEachMultiVarConfigInGlobalAndSystemConfig(string key, MultiVarConfigCallback callback)
        {
            List<string> values = GitConfigReadRetry.InvokeCatching(
                key,
                () => GetGlobalAndSystemMultiVarConfigValues(key),
                GitConfigReadRetry.IsTransientLibGit2Error,
                NullTracer.Instance,
                GitConfigReadRetry.Delay);

            foreach (string value in values)
            {
                callback(value);
            }
        }

        protected virtual List<string> GetMultiVarConfigValues(string key)
        {
            if (Native.Config.GetConfig(out IntPtr configHandle, this.RepoHandle) != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to get config handle: {Native.GetLastError()}");
            }

            try
            {
                return GetMultiVarConfigValues(configHandle, key);
            }
            finally
            {
                Native.Config.Free(configHandle);
            }
        }

        private static List<string> GetGlobalAndSystemMultiVarConfigValues(string key)
        {
            if (Native.Config.GetGlobalAndSystemConfig(out IntPtr configHandle) != Native.ResultCode.Success)
            {
                throw new LibGit2Exception($"Failed to get global and system config handle: {Native.GetLastError()}");
            }

            try
            {
                return GetMultiVarConfigValues(configHandle, key);
            }
            finally
            {
                Native.Config.Free(configHandle);
            }
        }

        private static bool IsIgnoredLevel(int level, int ignoredLevels)
        {
            return level >= 0 && level < 32 && (ignoredLevels & (1 << level)) != 0;
        }

        private static List<string> GetMultiVarConfigValues(IntPtr configHandle, string key, int ignoredLevels = 0)
        {
            List<string> values = new List<string>();
            Native.Config.GitConfigMultivarCallback nativeCallback = (entryPtr, payload) =>
            {
                try
                {
                    Native.Config.GitConfigEntry entry = Marshal.PtrToStructure<Native.Config.GitConfigEntry>(entryPtr);
                    if (!IsIgnoredLevel(entry.Level, ignoredLevels))
                    {
                        values.Add(entry.GetValue());
                    }
                }
                catch (Exception)
                {
                    return Native.ResultCode.Failure;
                }
                return 0;
            };
            Native.ResultCode result = Native.Config.GetMultivarForeach(
                configHandle,
                key,
                regex: null,
                nativeCallback,
                IntPtr.Zero);
            if (result != Native.ResultCode.Success && result != Native.ResultCode.NotFound)
            {
                throw new LibGit2Exception($"Failed to get multivar config for '{key}': {Native.GetLastError()}");
            }

            return values;
        }

        /// <summary>
        /// Determine if the given index of a tree is a subtree and if it is missing.
        /// If it is a missing subtree, return the SHA of the subtree.
        /// </summary>
        private bool IsMissingSubtree(IntPtr treeHandle, uint i, out string entrySha)
        {
            entrySha = null;
            IntPtr entryHandle = Native.Tree.GetEntryByIndex(treeHandle, i);
            if (entryHandle == IntPtr.Zero)
            {
                return false;
            }

            var entryMode = Native.Tree.GetEntryFileMode(entryHandle);
            if (entryMode != Native.Tree.TreeEntryFileModeDirectory)
            {
                return false;
            }

            var entryId = Native.Tree.GetEntryId(entryHandle);
            if (entryId == IntPtr.Zero)
            {
                return false;
            }

            var rawEntrySha = Native.IntPtrToGitOid(entryId);
            entrySha = rawEntrySha.ToString();

            if (this.ObjectExists(entrySha))
            {
                return false;
            }
            return true;
            /* Both the entryHandle and the entryId handle are owned by the treeHandle, so we shouldn't free them or it will lead to corruption of the later entries */
        }


        public void Dispose()
        {
            this.Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!this.disposedValue)
            {
                if (this.odbHandle != IntPtr.Zero)
                {
                    Native.Odb.Free(this.odbHandle);
                    this.odbHandle = IntPtr.Zero;
                }

                // The protected constructors for test doubles do not initialize libgit2, so their
                // instances have no libgit2 reference to release.
                if (this.initializedNative)
                {
                    Native.Repo.Free(this.RepoHandle);
                    Native.Shutdown();
                }

                this.disposedValue = true;
            }
        }

        /// <summary>
        /// Normalize a path for case-insensitive safe.directory comparison:
        /// replace backslashes with forward slashes, convert to upper-case,
        /// and trim trailing slashes.
        /// </summary>
        internal static string NormalizePathForSafeDirectoryComparison(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            string normalized = path.Replace('\\', '/').ToUpperInvariant();
            return normalized.TrimEnd('/');
        }

        /// <summary>
        /// Retrieve all configured safe.directory values from global and system git config.
        /// Virtual so tests can provide fake entries without touching real config.
        /// </summary>
        protected virtual void GetSafeDirectoryConfigEntries(MultiVarConfigCallback callback)
        {
            ForEachMultiVarConfigInGlobalAndSystemConfig("safe.directory", callback);
        }

        /// <summary>
        /// Try to open a repository at the given path.  Virtual so tests can
        /// avoid the native P/Invoke call.
        /// </summary>
        protected virtual Native.ResultCode TryOpenRepo(string path, out IntPtr repoHandle)
        {
            if (this.openFromEnvironment)
            {
                // With a path, GIT_REPOSITORY_OPEN_FROM_ENV ignores GIT_DIR. It honors GIT_COMMON_DIR,
                // as git.exe does.
                return Native.Repo.OpenExt(
                    out repoHandle,
                    path,
                    Native.Repo.OpenNoSearch | Native.Repo.OpenFromEnvironment,
                    ceilingDirectories: null);
            }

            return Native.Repo.Open(out repoHandle, path);
        }

        protected virtual void InitNative()
        {
            Native.Init();
        }

        protected virtual void ShutdownNative()
        {
            Native.Shutdown();
        }

        protected virtual string GetLastNativeError()
        {
            return Native.GetLastError();
        }

        protected bool CheckSafeDirectoryConfigForCaseSensitivityIssue(ITracer tracer, string repoPath, out IntPtr repoHandle)
        {
            /* Libgit2 has a bug where it is case sensitive for safe.directory (especially the
             * drive letter) when git.exe isn't. Until a fix can be made and propagated, work
             * around it by matching the repo path we request to the configured safe directory.
             *
             * See https://github.com/libgit2/libgit2/issues/7037
             */
            repoHandle = IntPtr.Zero;

            string normalizedRequestedPath = NormalizePathForSafeDirectoryComparison(repoPath);

            string configuredMatchingDirectory = null;
            GetSafeDirectoryConfigEntries((string value) =>
            {
                string normalizedConfiguredPath = NormalizePathForSafeDirectoryComparison(value);
                if (normalizedConfiguredPath == normalizedRequestedPath)
                {
                    configuredMatchingDirectory = value;
                }
            });

            return configuredMatchingDirectory != null && TryOpenRepo(configuredMatchingDirectory, out repoHandle) == Native.ResultCode.Success;
        }

        /// <summary>
        /// Raw libgit2 P/Invoke declarations. See the marshalling contract on
        /// <see cref="LibGit2Repo"/>: every string parameter/return/field passed to or from
        /// libgit2 MUST be <c>[MarshalAs(UnmanagedType.LPUTF8Str)]</c> (never the ANSI default,
        /// never <see cref="CharSet.Unicode"/>).
        /// </summary>
        public static partial class Native
        {
            public enum ResultCode : int
            {
                Success = 0,
                Failure = -1,
                NotFound = -3,
            }

            public const string Git2NativeLibName = GVFSConstants.LibGit2LibraryName;

            public enum ObjectTypes
            {
                Commit = 1,
                Tree = 2,
                Blob = 3,
            }

            public static GitOid IntPtrToGitOid(IntPtr oidPtr)
            {
                return Marshal.PtrToStructure<GitOid>(oidPtr);
            }

            [DllImport(Git2NativeLibName, EntryPoint = "git_libgit2_init")]
            public static extern void Init();

            [DllImport(Git2NativeLibName, EntryPoint = "git_libgit2_shutdown")]
            public static extern int Shutdown();

            [DllImport(Git2NativeLibName, EntryPoint = "git_revparse_single")]
            public static extern ResultCode RevParseSingle(out IntPtr objectHandle, IntPtr repoHandle, [MarshalAs(UnmanagedType.LPUTF8Str)] string oid);

            public static string GetLastError()
            {
                IntPtr ptr = GetLastGitError();
                if (ptr == IntPtr.Zero)
                {
                    return "Operation was successful";
                }

                // git_error.message is a borrowed UTF-8 char* owned by libgit2. Keep it as an
                // IntPtr and copy it with Marshal.PtrToStringUTF8 so the interop marshaller never
                // frees libgit2's heap memory (same pattern as GitConfigEntry).
                GitError error = Marshal.PtrToStructure<GitError>(ptr);
                return error.Message == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(error.Message);
            }

            [DllImport(Git2NativeLibName, EntryPoint = "git_error_last")]
            private static extern IntPtr GetLastGitError();

            [StructLayout(LayoutKind.Sequential)]
            private struct GitError
            {
                public IntPtr Message;

                public int Klass;
            }

            public static class Repo
            {
                // git_repository_open_flag_t
                public const uint OpenNoSearch = 1 << 0;
                public const uint OpenFromEnvironment = 1 << 4;

                [DllImport(Git2NativeLibName, EntryPoint = "git_repository_open")]
                public static extern ResultCode Open(out IntPtr repoHandle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

                [DllImport(Git2NativeLibName, EntryPoint = "git_repository_open_ext")]
                public static extern ResultCode OpenExt(
                    out IntPtr repoHandle,
                    [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
                    uint flags,
                    [MarshalAs(UnmanagedType.LPUTF8Str)] string ceilingDirectories);

                [DllImport(Git2NativeLibName, EntryPoint = "git_repository_free")]
                public static extern void Free(IntPtr repoHandle);
            }

            public static class Odb
            {
                [DllImport(Git2NativeLibName, EntryPoint = "git_repository_odb")]
                public static extern ResultCode GetOdb(out IntPtr odbHandle, IntPtr repoHandle);

                /// <returns>1 if the object exists, 0 otherwise</returns>
                [DllImport(Git2NativeLibName, EntryPoint = "git_odb_exists")]
                public static extern int Exists(IntPtr odbHandle, ref GitOid id);

                [DllImport(Git2NativeLibName, EntryPoint = "git_odb_free")]
                public static extern void Free(IntPtr odbHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_oid_fromstr")]
                public static extern ResultCode OidFromStr(out GitOid oid, [MarshalAs(UnmanagedType.LPUTF8Str)] string str);
            }

            public static partial class Config
            {
                [DllImport(Git2NativeLibName, EntryPoint = "git_config_find_global")]
                public static extern ResultCode FindGlobal(ref GitBuf path);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_find_xdg")]
                public static extern ResultCode FindXdg(ref GitBuf path);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_find_system")]
                public static extern ResultCode FindSystem(ref GitBuf path);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_find_programdata")]
                public static extern ResultCode FindProgramData(ref GitBuf path);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_new")]
                public static extern ResultCode New(out IntPtr configHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_add_file_ondisk")]
                public static extern ResultCode AddFileOnDisk(
                    IntPtr configHandle,
                    [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
                    int level,
                    IntPtr repoHandle,
                    int force);

                [DllImport(Git2NativeLibName, EntryPoint = "git_buf_dispose")]
                public static extern void DisposeBuf(ref GitBuf buffer);

                [StructLayout(LayoutKind.Sequential)]
                public struct GitBuf
                {
                    public IntPtr Ptr;
                    public UIntPtr Reserved;
                    public UIntPtr Size;
                }

                [DllImport(Git2NativeLibName, EntryPoint = "git_repository_config")]
                public static extern ResultCode GetConfig(out IntPtr configHandle, IntPtr repoHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_open_default")]
                public static extern ResultCode GetGlobalAndSystemConfig(out IntPtr configHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_snapshot")]
                public static extern ResultCode Snapshot(out IntPtr snapshotConfigHandle, IntPtr configHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_get_string")]
                public static extern ResultCode GetString(out IntPtr value, IntPtr configHandle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_get_multivar_foreach")]
                public static extern ResultCode GetMultivarForeach(
                    IntPtr configHandle,
                    [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
                    [MarshalAs(UnmanagedType.LPUTF8Str)] string regex,
                    GitConfigMultivarCallback callback,
                    IntPtr payload);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_foreach_match")]
                public static extern ResultCode ForeachMatch(
                    IntPtr configHandle,
                    [MarshalAs(UnmanagedType.LPUTF8Str)] string regex,
                    GitConfigMultivarCallback callback,
                    IntPtr payload);

                [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
                public delegate ResultCode GitConfigMultivarCallback(
                    IntPtr entryPtr,
                    IntPtr payload);

                [StructLayout(LayoutKind.Sequential)]
                public struct GitConfigEntry
                {
                    public IntPtr Name;
                    public IntPtr Value;
                    public IntPtr BackendType;
                    public IntPtr OriginPath;
                    public uint IncludeDepth;
                    public int Level;

                    public string GetValue()
                    {
                        return Value != IntPtr.Zero ? MarshalUtf8String(Value) : null;
                    }

                    public string GetName()
                    {
                        return Name != IntPtr.Zero ? MarshalUtf8String(Name) : null;
                    }

                    private static string MarshalUtf8String(IntPtr ptr)
                    {
                        if (ptr == IntPtr.Zero)
                        {
                            return null;
                        }

                        int length = 0;
                        while (Marshal.ReadByte(ptr, length) != 0)
                        {
                            length++;
                        }

                        byte[] buffer = new byte[length];
                        Marshal.Copy(ptr, buffer, 0, length);
                        return System.Text.Encoding.UTF8.GetString(buffer);
                    }
                }

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_get_bool")]
                public static extern ResultCode GetBool(out bool value, IntPtr configHandle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

                [DllImport(Git2NativeLibName, EntryPoint = "git_config_free")]
                public static extern void Free(IntPtr configHandle);
            }

            public static class Object
            {
                [DllImport(Git2NativeLibName, EntryPoint = "git_object_type")]
                public static extern ObjectTypes GetType(IntPtr objectHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_object_free")]
                public static extern void Free(IntPtr objHandle);
            }

            public static class Commit
            {
                /// <returns>A handle to an oid owned by LibGit2</returns>
                [DllImport(Git2NativeLibName, EntryPoint = "git_commit_tree_id")]
                public static extern IntPtr GetTreeId(IntPtr commitHandle);
            }

            public static class Blob
            {
                [DllImport(Git2NativeLibName, EntryPoint = "git_blob_rawsize")]
                [return: MarshalAs(UnmanagedType.U8)]
                public static extern long GetRawSize(IntPtr objectHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_blob_rawcontent")]
                public static unsafe extern byte* GetRawContent(IntPtr objectHandle);
            }

            public static class Tree
            {
                [DllImport(Git2NativeLibName, EntryPoint = "git_tree_entrycount")]
                public static extern uint GetEntryCount(IntPtr treeHandle);

                [DllImport(Git2NativeLibName, EntryPoint = "git_tree_entry_byindex")]
                public static extern IntPtr GetEntryByIndex(IntPtr treeHandle, uint index);

                [DllImport(Git2NativeLibName, EntryPoint = "git_tree_entry_id")]
                public static extern IntPtr GetEntryId(IntPtr entryHandle);

                /* git_tree_entry_type requires the object to exist, so we can't use it to check if
                 * a missing entry is a tree. Instead, we can use the file mode to determine if it is a tree. */
                [DllImport(Git2NativeLibName, EntryPoint = "git_tree_entry_filemode")]
                public static extern uint GetEntryFileMode(IntPtr entryHandle);

                public const uint TreeEntryFileModeDirectory = 0x4000;

            }
        }
    }
}