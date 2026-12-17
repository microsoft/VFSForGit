using GVFS.Common.FileSystem;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GVFS.Common.Git
{
    public class GitProcess : ICredentialStore
    {
        private const int HResultEHANDLE = -2147024890; // 0x80070006 E_HANDLE

        /// <summary>
        /// Upper bound on the number of characters buffered from a git process's stderr. Bounding
        /// stderr prevents a pathologically noisy git command (e.g. 'multi-pack-index write' repeatedly
        /// reporting "could not load pack N" against a corrupt packfile) from growing the capture buffer
        /// until GVFS.Mount hits an OutOfMemoryException. stderr is a diagnostic stream, so truncating it
        /// is safe: callers can observe it via <see cref="Result.ErrorsTruncated"/> and should log it,
        /// but must not fail solely because of it.
        /// </summary>
        private const int MaxCapturedStdErrChars = 10 * 1024 * 1024; // ~20 MB of UTF-16

        /// <summary>
        /// Upper bound on the number of characters buffered from a git process's stdout when the caller
        /// buffers the whole result (i.e. does not stream it line-by-line). Sized to hold the
        /// machine-readable (-z) output of the largest real repositories - on the order of 2.8M
        /// status/diff records on the biggest os.2020 branches - with headroom, while staying far below
        /// the .NET maximum array/string size so the buffer itself cannot OOM. stdout can carry
        /// correctness-critical data (e.g. the full staged-file list), so truncation here is surfaced via
        /// <see cref="Result.OutputTruncated"/> and those callers fail safe rather than act on a partial
        /// result.
        /// </summary>
        private const int MaxCapturedStdOutChars = 128 * 1024 * 1024; // ~256 MB of UTF-16

        /// <summary>
        /// Upper bound on how long the NUL-streaming path waits for a git process to exit after its
        /// stdout has reached EOF, when the caller did not set a finite timeout. Once stdout closes the
        /// process is normally about to exit, so this only matters in the pathological case where git
        /// wedges or a timeout tree-kill only partially succeeds (a surviving grandchild still holding
        /// the pipe). Bounding the wait guarantees the streaming path can never pin the calling thread
        /// indefinitely - the maintenance/prefetch hang this streaming change is meant to avoid.
        /// </summary>
        private const int DefaultPostReadGraceMs = 60 * 1000;

        private const string MissingPasswordErrorMessage = "Git credential fill returned no password";
        private const int MaxCredentialOutputKeys = 32;
        private const int MaxCredentialOutputKeyLength = 32;

        private static readonly Encoding UTF8NoBOM = new UTF8Encoding(false);

        // Key names defined by the git credential protocol. They are names, not values, so they are
        // safe to trace. Any other key is reported as "<other>".
        private static readonly HashSet<string> CredentialOutputKeyAllowlist = new HashSet<string>(StringComparer.Ordinal)
        {
            "authtype",
            "capability[]",
            "continue",
            "credential",
            "ephemeral",
            "host",
            "oauth_refresh_token",
            "password",
            "password_expiry_utc",
            "path",
            "protocol",
            "quit",
            "state[]",
            "url",
            "username",
            "wwwauth[]"
        };

        private static bool failedToSetEncoding = false;
        private static string expireTimeDateString;

        /// <summary>
        /// First git version that supports 'git init --ref-format' and the reftable ref
        /// backend (git 2.45). Earlier git can neither create a reftable repository nor
        /// understand the option, so the '--ref-format=files' pin is only added from here on.
        /// </summary>
        private static readonly GitVersion FirstGitVersionSupportingRefFormat = new GitVersion(2, 45, 0, (string)null);

        /// <summary>
        /// Lock taken for duration of running executingProcess.
        /// </summary>
        private Lock executionLock = new Lock();

        /// <summary>
        /// Lock taken when changing the running state of executingProcess.
        ///
        /// Can be taken within executionLock.
        /// </summary>
        private Lock processLock = new Lock();

        private string gitBinPath;
        private string workingDirectoryRoot;
        private string gitDirPath;
        private readonly ITracer tracer;
        private readonly Action<TimeSpan> configReadDelay;
        private Process executingProcess;
        private bool stopping;

        // The GIT_INDEX_FILE of the next command that this process runs, or null for the default index.
        private string indexFileOverride;
        private long lastAuthenticationConfigurationTimestamp;

        static GitProcess()
        {
            // If the encoding is UTF8, .Net's default behavior will include a BOM
            // We need to use the BOM-less encoding because Git doesn't understand it
            if (Console.InputEncoding.CodePage == UTF8NoBOM.CodePage)
            {
                try
                {
                    Console.InputEncoding = UTF8NoBOM;
                }
                catch (IOException ex) when (ex.HResult == HResultEHANDLE)
                {
                    // If the standard input for a console is redirected / not available,
                    // then we might not be able to set the InputEncoding here.
                    // In practice, this can happen if we attempt to run a GitProcess from within a Service,
                    // such as GVFS.Service.
                    // Record that we failed to set the encoding, but do not quite the process.
                    // This means that git commands that use stdin will not work, but
                    // for our scenarios, we do not expect these calls at this this time.
                    // We will check and fail if we attempt to write to stdin in in a git call below.
                    GitProcess.failedToSetEncoding = true;
                }
            }
        }

        public GitProcess(Enlistment enlistment)
            : this(enlistment.GitBinPath, enlistment.WorkingDirectoryBackingRoot, NullTracer.Instance, GitConfigReadRetry.Delay)
        {
        }

        public GitProcess(Enlistment enlistment, ITracer tracer)
            : this(enlistment.GitBinPath, enlistment.WorkingDirectoryBackingRoot, tracer, GitConfigReadRetry.Delay)
        {
        }

        internal GitProcess(Enlistment enlistment, ITracer tracer, Action<TimeSpan> configReadDelay)
            : this(enlistment.GitBinPath, enlistment.WorkingDirectoryBackingRoot, tracer, configReadDelay)
        {
        }

        public GitProcess(string gitBinPath, string workingDirectoryRoot)
            : this(gitBinPath, workingDirectoryRoot, NullTracer.Instance, GitConfigReadRetry.Delay)
        {
        }

        internal GitProcess(string gitBinPath, string workingDirectoryRoot, ITracer tracer, Action<TimeSpan> configReadDelay)
        {
            if (string.IsNullOrWhiteSpace(gitBinPath))
            {
                throw new ArgumentException(nameof(gitBinPath));
            }

            this.gitBinPath = gitBinPath;
            this.workingDirectoryRoot = workingDirectoryRoot;
            this.tracer = tracer ?? NullTracer.Instance;
            this.configReadDelay = configReadDelay ?? GitConfigReadRetry.Delay;

            if (this.workingDirectoryRoot != null)
            {
                // Deliberately not Enlistment.DotGitRoot. In a linked worktree, --git-dir must be
                // the path of the worktree's .git file, not the gitdir: target stored inside it.
                // Given that file, git reads the gitdir: pointer itself. It resolves files in the
                // per-worktree git directory by default (for example HEAD, index, ORIG_HEAD,
                // logs/HEAD, MERGE_HEAD, CHERRY_PICK_HEAD, BISECT_START, FETCH_HEAD, rebase-merge/,
                // refs/bisect, refs/worktree, refs/rewritten). Only an explicit shared set goes
                // through commondir to the shared git directory (config, objects, packed-refs,
                // refs/heads, hooks).
                // Passing Enlistment.DotGitRoot would bind commands to the main worktree instead.
                // Built from an Enlistment, workingDirectoryRoot is WorkingDirectoryBackingRoot,
                // the same root that the base Enlistment uses to derive DotGitRoot.
                this.gitDirPath = Path.Combine(this.workingDirectoryRoot, GVFSConstants.DotGit.Root);
            }
        }

        public static string ExpireTimeDateString
        {
            get
            {
                if (expireTimeDateString == null)
                {
                    expireTimeDateString = DateTime.Now.Subtract(TimeSpan.FromDays(1)).ToShortDateString();
                }

                return expireTimeDateString;
            }
        }

        public bool LowerPriority { get; set; }

        /// <summary>
        /// Runs 'git init' for a new enlistment. The caller passes the already-resolved
        /// installed git version (the clone flow validates it earlier via
        /// GVFSVerb.CheckGitVersion) so this does not shell out for 'git --version' again;
        /// pass null when the version is unknown, which conservatively omits the
        /// version-gated '--ref-format=files' pin.
        /// </summary>
        public static Result Init(Enlistment enlistment, GitVersion installedGitVersion)
        {
            // --object-format=sha1 is pinned explicitly so that GVFS does not silently pick up
            // a future git default of sha256. AzDO (the only GVFS-protocol server implementer)
            // has no plans to support sha256, and GVFS's own code assumes 20-byte/40-hex-char
            // sha1 object IDs throughout, so a sha256 repo would corrupt data or crash.
            string arguments = "init --object-format=sha1";

            // --ref-format=files is pinned for the same reason on the ref storage axis: GVFS
            // writes refs directly (e.g. CloneVerb writes .git/packed-refs) rather than through
            // git's ref backend, and the reftable backend ignores those writes. Pinning here
            // overrides a user's global init.defaultRefFormat=reftable so 'gvfs clone' produces
            // a usable files-format enlistment instead of a broken one. The option only exists
            // in git 2.45+, which is also the first git that can create a reftable repo at all,
            // so older git needs no pin and would reject the unknown option. A null version
            // (undetermined) omits the pin; CloneVerb.TryInitRepo still fails fast if the repo
            // turns out to be reftable.
            if (SupportsRefFormatOption(installedGitVersion))
            {
                arguments += " --ref-format=files";
            }

            arguments += " \"" + enlistment.WorkingDirectoryBackingRoot + "\"";
            return enlistment.CreateGitProcess().InvokeGitOutsideEnlistment(arguments);
        }

        internal static bool SupportsRefFormatOption(GitVersion installedGitVersion)
        {
            return installedGitVersion != null && !installedGitVersion.IsLessThan(FirstGitVersionSupportingRefFormat);
        }

        public static ConfigResult GetFromGlobalConfig(string gitBinPath, string settingName)
        {
            GitProcess git = new GitProcess(gitBinPath, workingDirectoryRoot: null);
            return new ConfigResult(git.InvokeConfigRead(
                settingName,
                () => git.InvokeGitOutsideEnlistment("config --global " + settingName)),
                settingName);
        }

        public static ConfigResult GetFromSystemConfig(string gitBinPath, string settingName)
        {
            GitProcess git = new GitProcess(gitBinPath, workingDirectoryRoot: null);
            return new ConfigResult(git.InvokeConfigRead(
                settingName,
                () => git.InvokeGitOutsideEnlistment("config --system " + settingName)),
                settingName);
        }

        public static ConfigResult GetFromFileConfig(string gitBinPath, string configFile, string settingName)
        {
            GitProcess git = new GitProcess(gitBinPath, workingDirectoryRoot: null);
            return new ConfigResult(git.InvokeConfigRead(
                settingName,
                () => git.InvokeGitOutsideEnlistment("config --file " + configFile + " " + settingName)),
                settingName);
        }

        public static bool TryGetVersion(string gitBinPath, out GitVersion gitVersion, out string error)
        {
            GitProcess gitProcess = new GitProcess(gitBinPath, null);
            Result result = gitProcess.InvokeGitOutsideEnlistment("--version");
            string version = result.Output;

            if (result.ExitCodeIsFailure || !GitVersion.TryParseGitVersionCommandResult(version, out gitVersion))
            {
                gitVersion = null;
                error = "Unable to determine installed git version. " + version;
                return false;
            }

            error = null;
            return true;
        }

        /// <summary>
        /// Tries to kill the run git process.  Make sure you only use this on git processes that can safely be killed!
        /// </summary>
        /// <param name="processName">Name of the running process</param>
        /// <param name="exitCode">Exit code of the kill.  -1 means there was no running process.</param>
        /// <param name="error">Error message of the kill</param>
        /// <returns></returns>
        public bool TryKillRunningProcess(out string processName, out int exitCode, out string error)
        {
            this.stopping = true;
            processName = null;
            exitCode = -1;
            error = null;

            lock (this.processLock)
            {
                Process process = this.executingProcess;

                if (process != null)
                {
                    processName = process.ProcessName;

                    return GVFSPlatform.Instance.TryKillProcessTree(process.Id, out exitCode, out error);
                }

                return true;
            }
        }

        public virtual bool TryDeleteCredential(ITracer tracer, string repoUrl, string username, string password, out string errorMessage)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("url={0}\n", repoUrl);

            // Passing the username and password that we want to signal rejection for is optional.
            // Credential helpers that support it can use the provided username/password values to
            // perform a check that they're being asked to delete the same stored credential that
            // the caller is asking them to erase.
            // Ideally, we would provide these values if available, however it does not work as expected
            // with our main credential helper - Windows GCM. With GCM for Windows, the credential acquired
            // with credential fill for dev.azure.com URLs are not erased when the user name / password are passed in.
            // Until the default credential helper works with this pattern, reject credential with just the URL.

            sb.Append("\n");

            string stdinConfig = sb.ToString();

            Result result = this.InvokeGitAgainstDotGitFolderOrOutsideEnlistment(
                GenerateCredentialVerbCommand("reject"),
                stdin => stdin.Write(stdinConfig),
                usePreCommandHook: false);

            if (result.ExitCodeIsFailure)
            {
                tracer.RelatedWarning("Git could not reject credentials: {0}", result.Errors);

                errorMessage = result.Errors;
                return false;
            }

            errorMessage = null;
            return true;
        }

        public virtual bool TryStoreCredential(ITracer tracer, string repoUrl, string username, string password, out string errorMessage)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendFormat("url={0}\n", repoUrl);
            sb.AppendFormat("username={0}\n", username);
            sb.AppendFormat("password={0}\n", password);
            sb.Append("\n");

            string stdinConfig = sb.ToString();

            Result result = this.InvokeGitAgainstDotGitFolderOrOutsideEnlistment(
                GenerateCredentialVerbCommand("approve"),
                stdin => stdin.Write(stdinConfig),
                usePreCommandHook: false);

            if (result.ExitCodeIsFailure)
            {
                tracer.RelatedWarning("Git could not approve credentials: {0}", result.Errors);

                errorMessage = result.Errors;
                return false;
            }

            errorMessage = null;
            return true;
        }

        /// <summary>
        /// Input for certificate credentials looks like
        /// <code> protocol=cert
        /// path=[http.sslCert value]
        /// username =</code>
        /// </summary>
        public virtual bool TryGetCertificatePassword(
            ITracer tracer,
            string certificatePath,
            out string password,
            out string errorMessage)
        {
            password = null;
            errorMessage = null;

            using (ITracer activity = tracer.StartActivity("TryGetCertificatePassword", EventLevel.Informational))
            {
                // Record whether the current process has a visible console window, using the same value
                // GetGitProcess uses to decide whether to detach git from a hidden console. Capturing it
                // once here keeps the logged value authoritative and diagnosable on both the success and
                // failure paths when a credential prompt fails to appear.
                bool hasVisibleConsoleWindow = CurrentProcessHasVisibleConsoleWindowSafe();

                // See GetFromConfig for why pre-command hook is disabled
                // for bootstrap-time git operations.
                Result gitCredentialOutput = this.InvokeCredentialFill(
                    tracer,
                    "credential fill",
                    "protocol=cert\npath=" + certificatePath + "\nusername=\n\n",
                    hasVisibleConsoleWindow,
                    out _);

                if (gitCredentialOutput.ExitCodeIsFailure)
                {
                    EventMetadata errorData = new EventMetadata();
                    errorData.Add("CertificatePath", certificatePath);
                    errorData.Add("hasVisibleConsoleWindow", hasVisibleConsoleWindow);
                    AddCredentialFillResult(errorData, gitCredentialOutput);
                    TraceCredentialFillFailure(tracer, errorData, gitCredentialOutput.Errors);
                    errorMessage = GetCredentialFillFailureMessage(gitCredentialOutput);

                    return false;
                }

                password = ParseValue(gitCredentialOutput.Output, "password=");

                bool success = !string.IsNullOrEmpty(password);

                EventMetadata metadata = new EventMetadata
                {
                    { "Success", success },
                    { "CertificatePath", certificatePath },
                    { "hasVisibleConsoleWindow", hasVisibleConsoleWindow }
                };

                if (!success)
                {
                    errorMessage = MissingPasswordErrorMessage;
                    EventMetadata rejectedData = new EventMetadata();
                    rejectedData.Add("CertificatePath", certificatePath);
                    rejectedData.Add("hasVisibleConsoleWindow", hasVisibleConsoleWindow);
                    TraceCredentialFillMissingPassword(tracer, rejectedData, gitCredentialOutput);
                }

                activity.Stop(metadata);
                return success;
            }
        }

        public virtual bool TryGetCredential(
            ITracer tracer,
            string repoUrl,
            out string username,
            out string password,
            out string errorMessage,
            int timeoutMs = -1)
        {
            username = null;
            password = null;
            errorMessage = null;

            using (ITracer activity = tracer.StartActivity(nameof(this.TryGetCredential), EventLevel.Informational))
            {
                // Record whether the current process has a visible console window, using the same value
                // GetGitProcess uses to decide whether to detach git from a hidden console. Capturing it
                // once here keeps the logged value authoritative and diagnosable on both the success and
                // failure paths (including the timeout that a hidden, unanswered prompt produces).
                bool hasVisibleConsoleWindow = CurrentProcessHasVisibleConsoleWindowSafe();

                // See GetFromConfig for why pre-command hook is disabled
                // for bootstrap-time git operations.
                Result gitCredentialOutput = this.InvokeCredentialFill(
                    tracer,
                    GenerateCredentialVerbCommand("fill"),
                    $"url={repoUrl}\n\n",
                    hasVisibleConsoleWindow,
                    out bool usedDotGitFolder,
                    timeoutMs);

                if (gitCredentialOutput.ExitCodeIsFailure)
                {
                    this.TraceAuthenticationConfiguration(tracer, repoUrl, gitCredentialOutput.CredentialFillEnvironment);
                    EventMetadata errorData = new EventMetadata();
                    errorData.Add("hasVisibleConsoleWindow", hasVisibleConsoleWindow);
                    AddCredentialFillResult(errorData, gitCredentialOutput);

                    // Records whether repo-local configuration (and therefore a
                    // repo-local credential.helper) was visible to git.
                    errorData.Add(nameof(usedDotGitFolder), usedDotGitFolder);

                    if (gitCredentialOutput.Errors.StartsWith("Operation timed out"))
                    {
                        errorMessage = "Credential manager did not respond within " + (timeoutMs / 1000) + " seconds";
                        tracer.RelatedWarning(
                            errorData,
                            "Git credential fill timed out after " + timeoutMs + "ms",
                            Keywords.Network | Keywords.Telemetry);
                        TraceCredentialFillErrorOutput(tracer, gitCredentialOutput.Errors);
                    }
                    else
                    {
                        errorMessage = GetCredentialFillFailureMessage(gitCredentialOutput);
                        TraceCredentialFillFailure(tracer, errorData, gitCredentialOutput.Errors);
                    }

                    return false;
                }

                // Record whether the current process had a visible console window. GetGitProcess uses
                // this to decide whether to detach git from a hidden console so the credential prompt is
                // not left behind other windows; logging it keeps that decision diagnosable from telemetry
                // when a prompt fails to appear.
                EventMetadata consoleMetadata = new EventMetadata();
                consoleMetadata.Add("hasVisibleConsoleWindow", hasVisibleConsoleWindow);
                activity.RelatedInfo(consoleMetadata, "Credential fill console window visibility");

                // Some helpers return only a token. An absent username is valid;
                // an absent password is not.
                username = ParseValue(gitCredentialOutput.Output, "username=") ?? string.Empty;
                password = ParseValue(gitCredentialOutput.Output, "password=");

                bool success = !string.IsNullOrEmpty(password);
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Success", success);
                if (!success)
                {
                    errorMessage = MissingPasswordErrorMessage;
                    EventMetadata rejectedData = new EventMetadata();
                    rejectedData.Add("hasVisibleConsoleWindow", hasVisibleConsoleWindow);
                    this.TraceAuthenticationConfiguration(tracer, repoUrl, gitCredentialOutput.CredentialFillEnvironment);
                    TraceCredentialFillMissingPassword(tracer, rejectedData, gitCredentialOutput);
                }

                activity.Stop(metadata);
                return success;
            }
        }

        public bool IsValidRepo()
        {
            // Mount-time bootstrap check - skip pre-command hook so a broken
            // hook config in the enlistment can be detected and repaired
            // rather than blocking the mount that would fix it.
            Result result = this.InvokeGitAgainstDotGitFolder("rev-parse --show-toplevel", usePreCommandHook: false);
            return result.ExitCodeIsSuccess;
        }

        protected virtual EventMetadata GetAuthenticationConfiguration(string repoUrl, Dictionary<string, string> credentialFillEnvironment, ITracer tracer)
        {
            return AuthenticationConfiguration.Collect(
                repoUrl,
                command => this.GetGitProcess(
                    $"-c {GitConfigSetting.CredentialUseHttpPath}=true " + command,
                    Environment.SystemDirectory,
                    this.DotGitRootExists() ? this.gitDirPath : null,
                    useReadObjectHook: false,
                    gitObjectsDirectory: null,
                    usePreCommandHook: false),
                credentialFillEnvironment,
                tracer);
        }

        private void TraceAuthenticationConfiguration(ITracer tracer, string repoUrl, Dictionary<string, string> credentialFillEnvironment)
        {
            long now = Stopwatch.GetTimestamp();
            long previous = Interlocked.Read(ref this.lastAuthenticationConfigurationTimestamp);
            if (previous != 0 && Stopwatch.GetElapsedTime(previous, now) < TimeSpan.FromMinutes(5))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref this.lastAuthenticationConfigurationTimestamp, now, previous) == previous)
            {
                tracer.RelatedEvent(
                    EventLevel.Informational,
                    "AuthenticationConfiguration",
                    this.GetAuthenticationConfiguration(repoUrl, credentialFillEnvironment, tracer),
                    Keywords.Network | Keywords.Telemetry);
            }
        }

        public Result RevParse(string gitRef)
        {
            return this.InvokeGitAgainstDotGitFolder("rev-parse " + gitRef);
        }

        public Result GetCurrentBranchName()
        {
            return this.InvokeGitAgainstDotGitFolder("name-rev --name-only HEAD");
        }

        public Result DeleteFromLocalConfig(string settingName)
        {
            // git config operations never need the pre-command hook (no
            // working-tree mutation). Skipping it also keeps mount bootstrap
            // robust against a stale hook config that TryUpdateHooks will
            // repair shortly. See GetFromConfig for the longer rationale.
            return this.InvokeGitAgainstDotGitFolder("config --local --unset-all " + settingName, usePreCommandHook: false);
        }

        public Result SetInLocalConfig(string settingName, string value, bool replaceAll = false)
        {
            // See DeleteFromLocalConfig for why pre-command hook is disabled.
            return this.InvokeGitAgainstDotGitFolder(
                string.Format(
                    "config --local {0} \"{1}\" \"{2}\"",
                    replaceAll ? "--replace-all " : string.Empty,
                    settingName,
                    value),
                usePreCommandHook: false);
        }

        public Result AddInLocalConfig(string settingName, string value)
        {
            // See DeleteFromLocalConfig for why pre-command hook is disabled.
            return this.InvokeGitAgainstDotGitFolder(
                string.Format(
                    "config --local --add {0} {1}",
                    settingName,
                    value),
                usePreCommandHook: false);
        }

        public Result SetInFileConfig(string configFile, string settingName, string value, bool replaceAll = false)
        {
            return this.InvokeGitOutsideEnlistment(string.Format(
                "config --file \"{0}\" {1}\"{2}\" \"{3}\"",
                 configFile,
                 replaceAll ? "--replace-all " : string.Empty,
                 settingName,
                 value));
        }

        public Result DeleteFromFileConfig(string configFile, string settingName)
        {
            return this.InvokeGitOutsideEnlistment($"config --file \"{configFile}\" --unset-all {settingName}");
        }

        public bool TryGetConfigUrlMatch(string section, string repositoryUrl, out Dictionary<string, GitConfigSetting> configSettings)
        {
            // See GetFromConfig for why pre-command hook is disabled.
            // This runs from the GitAuthentication constructor, which happens before
            // clone creates the enlistment, so it must tolerate a missing .git folder.
            Result result = this.InvokeConfigRead(
                section,
                () => this.InvokeGitAgainstDotGitFolderOrOutsideEnlistment(
                    $"config --get-urlmatch {section} {repositoryUrl}",
                    writeStdIn: null,
                    usePreCommandHook: false));
            if (result.ExitCodeIsFailure)
            {
                configSettings = null;
                return false;
            }

            configSettings = GitConfigHelper.ParseKeyValues(result.Output, ' ');
            return true;
        }

        public bool TryGetAllConfig(bool localOnly, out Dictionary<string, GitConfigSetting> configSettings)
        {
            configSettings = null;
            string localParameter = localOnly ? "--local" : string.Empty;
            // See GetFromConfig for why pre-command hook is disabled.
            ConfigResult result = new ConfigResult(
                this.InvokeConfigRead(
                    "--list",
                    () => this.InvokeGitAgainstDotGitFolder("config --list " + localParameter, usePreCommandHook: false)),
                "--list");

            if (result.TryParseAsString(out string output, out string _, string.Empty))
            {
                configSettings = GitConfigHelper.ParseKeyValues(output);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Lists the local config with every value of every key, in file order. A key
        /// without a value, which git reads as boolean true, has a null value.
        /// </summary>
        public bool TryGetLocalConfigEntries(out Dictionary<string, List<string>> configEntries)
        {
            // See GetFromConfig for why pre-command hook is disabled.
            return TryParseConfigEntries(
                this.InvokeConfigRead("--list --local", () => this.InvokeGitAgainstDotGitFolder("config --list --local -z", usePreCommandHook: false)),
                out configEntries);
        }

        /// <summary>
        /// Lists a config file like <see cref="TryGetLocalConfigEntries"/>. Git fails when
        /// the file does not exist, so check for the file before you call this.
        /// </summary>
        public bool TryGetFileConfigEntries(string configFile, out Dictionary<string, List<string>> configEntries)
        {
            return TryParseConfigEntries(
                this.InvokeConfigRead(configFile, () => this.InvokeGitOutsideEnlistment($"config --file \"{configFile}\" --list -z")),
                out configEntries);
        }

        /// <summary>
        /// Get the config value give a setting name
        /// </summary>
        /// <param name="settingName">The name of the config setting</param>
        /// <param name="forceOutsideEnlistment">
        /// If false, will run the call from inside the enlistment if the working dir found,
        /// otherwise it will run it from outside the enlistment.
        /// </param>
        /// <returns>The value found for the setting.</returns>
        public virtual ConfigResult GetFromConfig(string settingName, bool forceOutsideEnlistment = false, PhysicalFileSystem fileSystem = null)
        {
            Result result = this.ReadConfig(settingName, string.Format("config {0}", settingName), forceOutsideEnlistment, fileSystem);
            return new ConfigResult(result, settingName);
        }

        /// <summary>
        /// Reads a boolean config value. <paramref name="value"/> is null when the key is unset.
        /// Matches <see cref="LibGit2Repo.TryReadConfigBoolWithGit"/>.
        /// </summary>
        public bool TryGetBoolFromConfig(string settingName, out bool? value, out string error)
        {
            Result result = this.ReadConfig(settingName, LibGit2Repo.GetConfigBoolArguments(settingName), forceOutsideEnlistment: false, fileSystem: null);
            return LibGit2Repo.TryParseConfigBoolOutput(settingName, result.ExitCode, result.Output, result.Errors, out value, out error);
        }

        public ConfigResult GetFromLocalConfig(string settingName)
        {
            // See GetFromConfig above for why pre-command hook is disabled here.
            return new ConfigResult(
                this.InvokeConfigRead(
                    settingName,
                    () => this.InvokeGitAgainstDotGitFolder("config --local " + settingName, usePreCommandHook: false)),
                settingName);
        }

        /// <summary>
        /// Safely gets the config value give a setting name
        /// </summary>
        /// <param name="settingName">The name of the config setting</param>
        /// <param name="forceOutsideEnlistment">
        /// If false, will run the call from inside the enlistment if the working dir found,
        /// otherwise it will run it from outside the enlistment.
        /// </param>
        /// <param value>The value found for the config setting.</param>
        /// <returns>True if the config call was successful, false otherwise.</returns>
        public bool TryGetFromConfig(string settingName, bool forceOutsideEnlistment, out string value, PhysicalFileSystem fileSystem = null)
        {
            value = null;
            try
            {
                ConfigResult result = this.GetFromConfig(settingName, forceOutsideEnlistment, fileSystem);
                return result.TryParseAsString(out value, out string _);
            }
            catch
            {
            }

            return false;
        }

        /// <summary>
        /// Reads a boolean git-config value, returning <paramref name="defaultValue"/> when the setting is
        /// unset or unreadable. Uses git's boolean semantics (true/yes/on/1 =&gt; true; false/no/off/0/empty
        /// =&gt; false).
        /// </summary>
        public virtual bool GetConfigBoolOrDefault(string settingName, bool defaultValue)
        {
            if (this.TryGetFromConfig(settingName, forceOutsideEnlistment: false, out string value) && value != null)
            {
                switch (value.Trim().ToLowerInvariant())
                {
                    case "true":
                    case "yes":
                    case "on":
                    case "1":
                        return true;
                    case "false":
                    case "no":
                    case "off":
                    case "0":
                        return false;
                }
            }

            // Unset, unreadable, or an unrecognized value falls back to the (safe) default.
            return defaultValue;
        }

        /// <summary>
        /// Reads an integer git-config value, returning <paramref name="defaultValue"/> when the setting is
        /// unset or unparseable.
        /// </summary>
        public virtual int GetConfigIntOrDefault(string settingName, int defaultValue)
        {
            try
            {
                ConfigResult result = this.GetFromConfig(settingName, forceOutsideEnlistment: false);
                if (result.TryParseAsInt(defaultValue, int.MinValue, out int value, out string _))
                {
                    return value;
                }
            }
            catch
            {
            }

            return defaultValue;
        }

        public ConfigResult GetOriginUrl()
        {
            /* Disable precommand hook because this config call is used during mounting process
             * which needs to be able to fix a bad precommand hook configuration. */
            const string ConfigName = "remote.origin.url";
            return new ConfigResult(
                this.InvokeConfigRead(
                    ConfigName,
                    () => this.InvokeGitAgainstDotGitFolder("config --local " + ConfigName, usePreCommandHook: false)),
                ConfigName);
        }

        public Result DiffTree(string sourceTreeish, string targetTreeish, Action<string> onResult)
        {
            return this.InvokeGitAgainstDotGitFolder("diff-tree -r -t " + sourceTreeish + " " + targetTreeish, null, onResult);
        }

        public Result CreateBranchWithUpstream(string branchToCreate, string upstreamBranch)
        {
            return this.InvokeGitAgainstDotGitFolder("branch " + branchToCreate + " --track " + upstreamBranch);
        }

        public Result ForceCheckout(string target)
        {
            return this.InvokeGitInWorkingDirectoryRoot("checkout -f " + target, useReadObjectHook: false);
        }

        public Result Reset(string target, string paths)
        {
            return this.InvokeGitInWorkingDirectoryRoot($"reset {target} {paths}", useReadObjectHook: false);
        }

        /// <summary>
        /// Make the sparse-directory entries of the index match the cone file with
        /// <c>git sparse-checkout reapply</c>. Git expands each sparse-directory entry that the
        /// cone now includes, and collapses each directory that the cone no longer includes.
        /// </summary>
        /// <remarks>
        /// For a mounted enlistment:
        /// <list type="bullet">
        /// <item>The virtual file system stays on. Git then keeps the skip-worktree bits that
        /// the mount reports, and it does not write working-tree files.</item>
        /// <item>The hooks path stays as it is, because Git asks the virtual file system hook
        /// which paths are present.</item>
        /// <item>The read-object hook stays on, because Git can read tree objects that are not
        /// local yet when it expands a directory.</item>
        /// <item><c>COMMAND_HOOK_LOCK</c> makes Git skip the pre-command and post-command hooks,
        /// so this process does not ask for the GVFS lock or for a cone change.</item>
        /// <item><c>index.deleteSparseDirectories=false</c> stops Git from deleting the
        /// working-tree directories that leave the cone.</item>
        /// </list>
        /// Git does not do the same with <c>update-index --force-write-index</c>: it does not
        /// expand a sparse-directory entry that the cone now includes.
        /// </remarks>
        public Result ReapplySparseCheckout()
        {
            return this.InvokeGitImpl(
                "-c index.deleteSparseDirectories=false sparse-checkout reapply",
                workingDirectory: this.workingDirectoryRoot,
                dotGitDirectory: null,
                useReadObjectHook: true,
                writeStdIn: null,
                parseStdOutLine: null,
                timeoutMs: -1,
                usePreCommandHook: false);
        }

        /// <summary>
        /// Make the sparse index in <paramref name="indexFile"/> full while the enlistment is not
        /// mounted, with <see cref="Sparse.SparseIndexOptIn.ExpandIndexWithoutMountArguments"/>.
        /// This also works with a Git that does not support the sparse index under a virtual
        /// file system.
        /// </summary>
        /// <param name="indexFile">
        /// A copy of the index (<c>GIT_INDEX_FILE</c>), so that the caller can check the result
        /// before it replaces the index.
        /// </param>
        /// <remarks>
        /// The read-object hook needs the mount, so it is off. When Git cannot read the tree of a
        /// sparse-directory entry, it drops the files of that tree, writes an error, and exits with
        /// 0, so the caller first checks each tree with <see cref="CountTreeEntries"/>.
        /// </remarks>
        public Result ExpandSparseIndexWithoutMount(string indexFile)
        {
            return this.InvokeGitOnIndexCopy(Sparse.SparseIndexOptIn.ExpandIndexWithoutMountArguments, indexFile, timeoutMs: -1);
        }

        /// <summary>
        /// Make the copy of an index in <paramref name="indexFile"/> full, for the projection seed of
        /// a starting mount, with <see cref="GetProjectionSeedArguments"/>.
        /// </summary>
        /// <remarks>
        /// <c>GIT_INDEX_FILE</c> makes Git read and write only the copy. Git writes the result to
        /// <c>&lt;indexFile&gt;.lock</c> and renames it, so the copy is never a part of an index.
        /// The read-object hook needs the mount, so it is off. For a tree that Git cannot read, see
        /// <see cref="ExpandSparseIndexWithoutMount"/>: the caller must not use the result when
        /// <see cref="Result.Errors"/> has text. Git stops the command after <paramref name="timeoutMs"/>.
        /// </remarks>
        public Result WriteProjectionSeed(string indexFile, int timeoutMs)
        {
            ArgumentNullException.ThrowIfNull(indexFile);
            return this.InvokeGitOnIndexCopy(GetProjectionSeedArguments(indexFile + ".hooks"), indexFile, timeoutMs);
        }

        /// <summary>
        /// The arguments of <see cref="WriteProjectionSeed"/>. They make a full index as
        /// <see cref="Sparse.SparseIndexOptIn.ExpandIndexWithoutMountArguments"/> does, but the mount
        /// runs them before it applies the required Git config, so they also turn off what that
        /// config turns off or what could act outside the copy:
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        /// <item>Hooks: an empty <c>core.hooksPath</c> makes Git look for hooks at the root of the
        /// drive, so the path is a folder that does not exist, and the <c>hook.&lt;event&gt;.enabled</c>
        /// settings turn off the hooks from the config.</item>
        /// <item><c>core.fsmonitor</c>, <c>core.splitIndex</c>, and <c>core.untrackedCache</c>: a
        /// monitor process, shared index files next to the index, and an untracked cache.</item>
        /// <item><c>core.protectNTFS</c>: Git refuses the paths that the expansion of the
        /// projection refuses, and writes an error.</item>
        /// <item><c>--no-replace-objects</c>: Git reads the recorded trees, as the expansion does.</item>
        /// <item><c>advice.sparseIndexExpanded</c>: no hint on standard error.</item>
        /// </list>
        /// </remarks>
        /// <param name="missingHooksPath">A folder that does not exist.</param>
        public static string GetProjectionSeedArguments(string missingHooksPath)
        {
            return
                "-c core.virtualfilesystem= " +
                $"-c core.hooksPath=\"{missingHooksPath}\" -c hook.post-index-change.enabled=false -c hook.post-indexchanged.enabled=false " +
                "-c index.sparse=false -c core.sparseCheckout=false -c sparse.expectFilesOutsideOfPatterns=true " +
                "-c core.fsmonitor=false -c core.splitIndex=false -c core.untrackedCache=false -c core.protectNTFS=true " +
                "-c advice.sparseIndexExpanded=false --no-replace-objects update-index --force-write-index";
        }

        private Result InvokeGitOnIndexCopy(string arguments, string indexFile, int timeoutMs)
        {
            ArgumentNullException.ThrowIfNull(indexFile);

            this.indexFileOverride = indexFile;
            try
            {
                return this.InvokeGitImpl(
                    arguments,
                    workingDirectory: this.workingDirectoryRoot,
                    dotGitDirectory: null,
                    useReadObjectHook: false,
                    writeStdIn: null,
                    parseStdOutLine: null,
                    timeoutMs: timeoutMs,
                    usePreCommandHook: false);
            }
            finally
            {
                this.indexFileOverride = null;
            }
        }

        /// <summary>
        /// Count the entries that a sparse-directory entry for <paramref name="treeId"/> stands for,
        /// with <c>git ls-tree -r</c>: every blob and gitlink in the tree and its subtrees. Git fails
        /// when a tree is not in the object store.
        /// </summary>
        /// <param name="useReadObjectHook">
        /// True to let the read-object hook download a missing tree. The hook needs the mount.
        /// </param>
        public Result CountTreeEntries(string treeId, bool useReadObjectHook, out long count)
        {
            long lines = 0;
            Result result = this.InvokeGitImpl(
                "ls-tree -r " + treeId,
                workingDirectory: this.workingDirectoryRoot,
                dotGitDirectory: null,
                useReadObjectHook: useReadObjectHook,
                writeStdIn: null,
                parseStdOutLine: line =>
                {
                    if (!string.IsNullOrEmpty(line))
                    {
                        lines++;
                    }
                },
                timeoutMs: -1,
                usePreCommandHook: false);
            count = lines;
            return result;
        }

        /// <summary>
        /// List the sparse-directory entries of the index with <c>git ls-files --sparse</c>.
        /// </summary>
        /// <remarks>
        /// <c>ls-files --sparse</c> reads a sparse index without expanding it. The virtual file
        /// system stays on, so Git keeps the skip-worktree bits that the mount reports.
        /// <c>COMMAND_HOOK_LOCK</c> makes Git skip the pre-command and post-command hooks.
        /// </remarks>
        public Result ListSparseDirectories(Action<string> onSparseDirectory)
        {
            ArgumentNullException.ThrowIfNull(onSparseDirectory);

            return this.InvokeGitImpl(
                "ls-files --sparse -z",
                workingDirectory: this.workingDirectoryRoot,
                dotGitDirectory: null,
                useReadObjectHook: false,
                writeStdIn: null,
                parseStdOutLine: null,
                timeoutMs: -1,
                usePreCommandHook: false,
                parseStdOutToken: path =>
                {
                    if (path.EndsWith(GVFSConstants.GitPathSeparatorString, StringComparison.Ordinal))
                    {
                        onSparseDirectory(path);
                    }
                });
        }

        /// <summary>
        /// List the paths that differ between HEAD and the index or the working tree, with
        /// <c>git status --porcelain=v2</c>: changed and unmerged tracked paths, and untracked
        /// files. An untracked folder ends with '/'. Git does not list ignored files.
        /// </summary>
        /// <remarks>
        /// <c>git status</c> reads a sparse index without expanding it, and it compares the
        /// content of a file whose stat data changed, so a file that has the content of HEAD
        /// again is not listed. <c>--no-optional-locks</c> stops Git from writing the refreshed
        /// index, so this does not need the GVFS lock. <c>--no-deserialize</c> stops Git from
        /// reading the GVFS status cache. The virtual file system stays on, so Git checks only
        /// the paths that the mount reports, and it looks for untracked files only there.
        /// <c>COMMAND_HOOK_LOCK</c> makes Git skip the pre-command and post-command hooks.
        /// </remarks>
        public Result ListPathsThatDifferFromHead(Action<string> onPath, int timeoutMs)
        {
            ArgumentNullException.ThrowIfNull(onPath);

            return this.InvokeGitImpl(
                "--no-optional-locks status --porcelain=v2 -z --untracked-files=normal --no-renames --ignore-submodules=all --no-deserialize",
                workingDirectory: this.workingDirectoryRoot,
                dotGitDirectory: null,
                useReadObjectHook: true,
                writeStdIn: null,
                parseStdOutLine: null,
                timeoutMs: timeoutMs,
                usePreCommandHook: false,
                parseStdOutToken: record =>
                {
                    string path = GetPorcelainV2Path(record);
                    if (path != null)
                    {
                        onPath(path);
                    }
                });
        }

        /// <summary>Run <c>git version --build-options</c>.</summary>
        public Result VersionBuildOptions()
        {
            return this.InvokeGitOutsideEnlistment("version --build-options");
        }

        /// <summary>
        /// Return true when the output of <c>git version --build-options</c> has a line that is
        /// exactly <paramref name="option"/>, apart from white space at the ends.
        /// </summary>
        internal static bool HasBuildOption(string buildOptionsOutput, string option)
        {
            if (buildOptionsOutput == null)
            {
                return false;
            }

            foreach (string line in buildOptionsOutput.Split('\n'))
            {
                if (string.Equals(line.Trim(), option, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Read the blob of each path in the index (stage 0) with <c>git ls-files --sparse -s</c>
        /// and in HEAD with <c>git ls-tree -l</c>. Add each path that has the same regular-file
        /// blob in both to <paramref name="matchingBlobs"/>, and each path that the index does not
        /// have to <paramref name="notInIndex"/>.
        /// </summary>
        /// <remarks>
        /// Neither command writes the index. <c>--sparse</c> stops <c>ls-files</c> from expanding
        /// a sparse index. <c>--literal-pathspecs</c> makes Git match each path exactly. The
        /// commands need no skip-worktree bits, so the virtual file system is off, and Git does
        /// not run its hook. <c>sparse.expectFilesOutsideOfPatterns</c> stops Git from looking
        /// for projected files outside the cone. The paths
        /// go on the command line, in several commands when they are too long for one, so Git
        /// does not read standard input and the output streams while Git runs. The read-object
        /// hook stays on, because the HEAD tree can be not local yet. <c>COMMAND_HOOK_LOCK</c>
        /// makes Git skip the pre-command and post-command hooks.
        /// </remarks>
        /// <param name="timeoutMs">The time that all the commands together can take.</param>
        public Result GetBlobsThatMatchHead(IReadOnlyList<string> gitPaths, StringComparer pathComparer, IDictionary<string, HeadBlob> matchingBlobs, ICollection<string> notInIndex, int timeoutMs)
        {
            ArgumentNullException.ThrowIfNull(gitPaths);
            ArgumentNullException.ThrowIfNull(pathComparer);
            ArgumentNullException.ThrowIfNull(matchingBlobs);
            ArgumentNullException.ThrowIfNull(notInIndex);

            Dictionary<string, string> indexBlobs = new Dictionary<string, string>(pathComparer);
            Dictionary<string, HeadBlob> headBlobs = new Dictionary<string, HeadBlob>(pathComparer);
            Result result = new Result(string.Empty, string.Empty, Result.SuccessCode);
            Stopwatch stopwatch = Stopwatch.StartNew();
            Result timedOut = new Result(string.Empty, "The blob lookup took longer than " + timeoutMs + " ms", Result.GenericFailureCode);
            foreach (string pathspecs in GetPathspecArguments(gitPaths))
            {
                int remainingMs = timeoutMs - (int)stopwatch.ElapsedMilliseconds;
                if (remainingMs <= 0)
                {
                    return timedOut;
                }

                result = this.InvokeGitImpl(
                    "-c core.virtualfilesystem= -c sparse.expectFilesOutsideOfPatterns=true --literal-pathspecs ls-files --sparse -s -z -- " + pathspecs,
                    workingDirectory: this.workingDirectoryRoot,
                    dotGitDirectory: null,
                    useReadObjectHook: false,
                    writeStdIn: null,
                    parseStdOutLine: null,
                    timeoutMs: remainingMs,
                    usePreCommandHook: false,
                    parseStdOutToken: record =>
                    {
                        if (TryParseLsFilesStageRecord(record, out string path, out string sha))
                        {
                            indexBlobs[path] = sha;
                        }
                    });
                if (result.ExitCodeIsFailure)
                {
                    return result;
                }

                remainingMs = timeoutMs - (int)stopwatch.ElapsedMilliseconds;
                if (remainingMs <= 0)
                {
                    return timedOut;
                }

                result = this.InvokeGitImpl(
                    "-c core.virtualfilesystem= -c sparse.expectFilesOutsideOfPatterns=true --literal-pathspecs ls-tree -l -z HEAD -- " + pathspecs,
                    workingDirectory: this.workingDirectoryRoot,
                    dotGitDirectory: null,
                    useReadObjectHook: true,
                    writeStdIn: null,
                    parseStdOutLine: null,
                    timeoutMs: remainingMs,
                    usePreCommandHook: false,
                    parseStdOutToken: record =>
                    {
                        if (TryParseLsTreeLongRecord(record, out string path, out HeadBlob blob))
                        {
                            headBlobs[path] = blob;
                        }
                    });
                if (result.ExitCodeIsFailure)
                {
                    return result;
                }
            }

            foreach (string path in gitPaths)
            {
                if (!indexBlobs.TryGetValue(path, out string indexSha))
                {
                    notInIndex.Add(path);
                }
                else if (headBlobs.TryGetValue(path, out HeadBlob headBlob) &&
                    string.Equals(indexSha, headBlob.Sha, StringComparison.Ordinal))
                {
                    matchingBlobs[path] = headBlob;
                }
            }

            return result;
        }

        /// <summary>
        /// Quote the paths for a command line, and split them into groups that fit in one command.
        /// </summary>
        internal static IEnumerable<string> GetPathspecArguments(IReadOnlyList<string> gitPaths, int maxLength = 24000)
        {
            StringBuilder arguments = new StringBuilder();
            foreach (string path in gitPaths)
            {
                string quoted = QuoteGitPath(path);
                if (arguments.Length > 0 && arguments.Length + quoted.Length + 1 > maxLength)
                {
                    yield return arguments.ToString();
                    arguments.Clear();
                }

                if (arguments.Length > 0)
                {
                    arguments.Append(' ');
                }

                arguments.Append(quoted);
            }

            if (arguments.Length > 0)
            {
                yield return arguments.ToString();
            }
        }

        /// <summary>
        /// Parse a <c>git ls-files -s -z</c> record of a regular file at stage 0:
        /// "&lt;mode&gt; &lt;oid&gt; 0\t&lt;path&gt;". Return false for any other record, for
        /// example a sparse-directory entry, a symbolic link, or a conflict stage.
        /// </summary>
        internal static bool TryParseLsFilesStageRecord(string record, out string path, out string sha)
        {
            path = null;
            sha = null;
            int tab = record?.IndexOf('\t') ?? -1;
            if (tab <= 0 || tab == record.Length - 1)
            {
                return false;
            }

            string[] fields = record.Substring(0, tab).Split(' ');
            if (fields.Length != 3 || !IsRegularFileMode(fields[0]) || !IsSha(fields[1]) || fields[2] != "0")
            {
                return false;
            }

            path = record.Substring(tab + 1);
            sha = fields[1].ToLowerInvariant();
            return true;
        }

        /// <summary>
        /// Parse a <c>git ls-tree -l -z</c> record of a regular file:
        /// "&lt;mode&gt; blob &lt;oid&gt; &lt;size&gt;\t&lt;path&gt;" (Git pads the size with spaces).
        /// Return false for any other record.
        /// </summary>
        internal static bool TryParseLsTreeLongRecord(string record, out string path, out HeadBlob blob)
        {
            path = null;
            blob = default;
            int tab = record?.IndexOf('\t') ?? -1;
            if (tab <= 0 || tab == record.Length - 1)
            {
                return false;
            }

            string[] fields = record.Substring(0, tab).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4 ||
                !IsRegularFileMode(fields[0]) ||
                fields[1] != "blob" ||
                !IsSha(fields[2]) ||
                !long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out long size))
            {
                return false;
            }

            path = record.Substring(tab + 1);
            blob = new HeadBlob(fields[2].ToLowerInvariant(), size);
            return true;
        }

        private static bool IsRegularFileMode(string mode)
        {
            return mode == "100644" || mode == "100755";
        }

        private static bool IsSha(string value)
        {
            return value.Length == GVFSConstants.ShaStringLength && SHA1Util.IsValidShaFormat(value);
        }

        /// Return the path of a <c>git status --porcelain=v2 -z</c> record for a changed,
        /// unmerged, or untracked entry, or null for any other record. The path of an untracked
        /// folder ends with '/'.
        /// </summary>
        internal static string GetPorcelainV2Path(string record)
        {
            // "1 XY sub mH mI mW hH hI path", "u XY sub m1 m2 m3 mW h1 h2 h3 path", and
            // "? path". The path is the rest of the record, so it can contain spaces.
            int pathField;
            if (record.StartsWith("1 ", StringComparison.Ordinal))
            {
                pathField = 8;
            }
            else if (record.StartsWith("u ", StringComparison.Ordinal))
            {
                pathField = 10;
            }
            else if (record.StartsWith("? ", StringComparison.Ordinal))
            {
                pathField = 1;
            }
            else
            {
                return null;
            }

            string[] fields = record.Split(' ', pathField + 1);
            return fields.Length == pathField + 1 && fields[pathField].Length > 0 ? fields[pathField] : null;
        }

        public Result Status(bool allowObjectDownloads, bool useStatusCache, bool showUntracked = false)
        {
            string command = "status";
            if (!useStatusCache)
            {
                command += " --no-deserialize";
            }

            if (showUntracked)
            {
                command += " -uall";
            }

            return this.InvokeGitInWorkingDirectoryRoot(command, useReadObjectHook: allowObjectDownloads);
        }

        /// <summary>
        /// Buffers the entire "git status" porcelain -z output and returns it on <see cref="Result.Output"/>.
        /// Bounded by the stdout capture cap; check <see cref="Result.OutputTruncated"/> before acting on
        /// the result. This is the fallback used when streaming is disabled via
        /// <see cref="GVFSConstants.GitConfig.StreamGitStatusOutput"/>.
        /// </summary>
        public Result StatusPorcelain()
        {
            return this.InvokeGitInWorkingDirectoryRoot(StatusPorcelainCommand, useReadObjectHook: false);
        }

        /// <summary>
        /// Streams "git status" output in porcelain -z form, delivering each NUL-terminated record to
        /// <paramref name="parseStdOutToken"/> as it is read. This avoids buffering the entire status
        /// output, which can be large in a big working tree.
        /// </summary>
        /// <param name="parseStdOutToken">Receives each NUL-terminated record as it is read.</param>
        /// <param name="timeoutMs">
        /// Watchdog timeout in milliseconds, or -1 (<see cref="System.Threading.Timeout.Infinite"/>) for
        /// no bound. If positive and the read does not finish in time, the git process is killed and the
        /// result reports failure.
        /// </param>
        public Result StatusPorcelain(Action<string> parseStdOutToken, int timeoutMs = -1)
        {
            return this.InvokeGitInWorkingDirectoryRoot(StatusPorcelainCommand, useReadObjectHook: false, parseStdOutToken: parseStdOutToken, timeoutMs: timeoutMs);
        }

        /// <summary>
        /// Buffers staged file changes (index vs HEAD) as NUL-separated records and returns them on
        /// <see cref="Result.Output"/> in the form "A\0path1\0M\0path2\0...". Bounded by the stdout
        /// capture cap; check <see cref="Result.OutputTruncated"/> before acting on the result. This is
        /// the fallback used when streaming is disabled via
        /// <see cref="GVFSConstants.GitConfig.StreamGitStatusOutput"/>.
        /// </summary>
        /// <param name="pathspecs">Inline pathspecs to scope the diff, or null for all.</param>
        /// <param name="pathspecFromFile">
        /// Path to a file containing additional pathspecs (one per line), forwarded
        /// as --pathspec-from-file to git. Null if not used.
        /// </param>
        /// <param name="pathspecFileNul">
        /// When true and pathspecFromFile is set, pathspec entries in the file are
        /// separated by NUL instead of newline (--pathspec-file-nul).
        /// </param>
        public Result DiffCachedNameStatus(string[] pathspecs = null, string pathspecFromFile = null, bool pathspecFileNul = false)
        {
            string command = DiffCachedNameStatusCommand(pathspecs, pathspecFromFile, pathspecFileNul);
            return this.InvokeGitInWorkingDirectoryRoot(command, useReadObjectHook: false);
        }

        /// <summary>
        /// Streams staged file changes (index vs HEAD) as NUL-separated records: each change is emitted
        /// as two records, a status token ("A", "M", "D", ...) followed by a path token. The records are
        /// delivered to <paramref name="parseStdOutToken"/> as they are read, so an arbitrarily large
        /// staged set is processed without buffering the whole list.
        /// </summary>
        /// <param name="parseStdOutToken">Receives each NUL-terminated record (status, path, status, path, ...).</param>
        /// <param name="pathspecs">Inline pathspecs to scope the diff, or null for all.</param>
        /// <param name="pathspecFromFile">
        /// Path to a file containing additional pathspecs (one per line), forwarded
        /// as --pathspec-from-file to git. Null if not used.
        /// </param>
        /// <param name="pathspecFileNul">
        /// When true and pathspecFromFile is set, pathspec entries in the file are
        /// separated by NUL instead of newline (--pathspec-file-nul).
        /// </param>
        /// <param name="timeoutMs">
        /// Watchdog timeout in milliseconds, or -1 (<see cref="System.Threading.Timeout.Infinite"/>) for
        /// no bound.
        /// </param>
        public Result DiffCachedNameStatus(Action<string> parseStdOutToken, string[] pathspecs = null, string pathspecFromFile = null, bool pathspecFileNul = false, int timeoutMs = -1)
        {
            string command = DiffCachedNameStatusCommand(pathspecs, pathspecFromFile, pathspecFileNul);
            return this.InvokeGitInWorkingDirectoryRoot(command, useReadObjectHook: false, parseStdOutToken: parseStdOutToken, timeoutMs: timeoutMs);
        }

        private const string StatusPorcelainCommand = "status -uall --porcelain -z";

        private static string DiffCachedNameStatusCommand(string[] pathspecs, string pathspecFromFile, bool pathspecFileNul)
        {
            string command = "diff --cached --name-status -z --no-renames";

            if (pathspecFromFile != null)
            {
                command += " --pathspec-from-file=" + QuoteGitPath(pathspecFromFile);
                if (pathspecFileNul)
                {
                    command += " --pathspec-file-nul";
                }
            }

            if (pathspecs != null && pathspecs.Length > 0)
            {
                command += " -- " + string.Join(" ", pathspecs.Select(p => QuoteGitPath(p)));
            }

            return command;
        }

        /// <summary>
        /// Writes the staged (index) version of the specified files to the working
        /// tree with correct line endings and attributes. Batches multiple paths into
        /// a single git process invocation where possible, respecting the Windows
        /// command line length limit.
        /// </summary>
        public List<Result> CheckoutIndexForFiles(IEnumerable<string> paths)
        {
            // Windows command line limit is 32,767 characters. Leave headroom for
            // the base command and other arguments.
            const int MaxCommandLength = 30000;
            const string BaseCommand = "-c core.hookspath= checkout-index --force --";

            List<Result> results = new List<Result>();
            StringBuilder command = new StringBuilder(BaseCommand);
            foreach (string path in paths)
            {
                string quotedPath = " " + QuoteGitPath(path);

                if (command.Length + quotedPath.Length > MaxCommandLength && command.Length > BaseCommand.Length)
                {
                    // Flush current batch
                    results.Add(this.InvokeGitInWorkingDirectoryRoot(command.ToString(), useReadObjectHook: false));
                    command.Clear();
                    command.Append(BaseCommand);
                }

                command.Append(quotedPath);
            }

            // Flush remaining paths
            if (command.Length > BaseCommand.Length)
            {
                results.Add(this.InvokeGitInWorkingDirectoryRoot(command.ToString(), useReadObjectHook: false));
            }

            return results;
        }

        /// <summary>
        /// Wraps a path in double quotes for use as a git command argument,
        /// escaping any embedded double quotes and any backslashes that
        /// immediately precede a double quote (to prevent them from being
        /// interpreted as escape characters by the Windows C runtime argument
        /// parser). Lone backslashes used as path separators are left as-is.
        /// </summary>
        public static string QuoteGitPath(string path)
        {
            StringBuilder sb = new StringBuilder(path.Length + 4);
            sb.Append('"');

            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] == '"')
                {
                    sb.Append('\\');
                    sb.Append('"');
                }
                else if (path[i] == '\\')
                {
                    // Count consecutive backslashes
                    int backslashCount = 0;
                    while (i < path.Length && path[i] == '\\')
                    {
                        backslashCount++;
                        i++;
                    }

                    if (i < path.Length && path[i] == '"')
                    {
                        // Backslashes before a quote: double them all, then escape the quote
                        sb.Append('\\', backslashCount * 2);
                        sb.Append('\\');
                        sb.Append('"');
                    }
                    else if (i == path.Length)
                    {
                        // Backslashes at end of string (before closing quote): double them
                        sb.Append('\\', backslashCount * 2);
                    }
                    else
                    {
                        // Backslashes not before a quote: keep as-is (path separators)
                        sb.Append('\\', backslashCount);
                        i--; // Re-process current non-backslash char
                    }
                }
                else
                {
                    sb.Append(path[i]);
                }
            }

            sb.Append('"');
            return sb.ToString();
        }

        public Result SerializeStatus(bool allowObjectDownloads, string serializePath)
        {
            // specify ignored=matching and --untracked-files=complete
            // so the status cache can answer status commands run by Visual Studio
            // or tools with similar requirements.
            return this.InvokeGitInWorkingDirectoryRoot(
                string.Format("--no-optional-locks status \"--serialize={0}\" --ignored=matching --untracked-files=complete", serializePath),
                useReadObjectHook: allowObjectDownloads);
        }

        public Result UnpackObjects(Stream packFileStream)
        {
            return this.InvokeGitAgainstDotGitFolder(
                "unpack-objects",
                stdin =>
                {
                    packFileStream.CopyTo(stdin.BaseStream);
                    stdin.Write('\n');
                },
                null);
        }

        public Result PackObjects(string filenamePrefix, string gitObjectsDirectory, Action<StreamWriter> packFileStream)
        {
            string packFilePath = Path.Combine(gitObjectsDirectory, GVFSConstants.DotGit.Objects.Pack.Name, filenamePrefix);

            // Since we don't provide paths we won't be able to complete good deltas
            // avoid the unnecessary computation by setting window/depth to 0
            return this.InvokeGitAgainstDotGitFolder(
                $"pack-objects {packFilePath} --non-empty --window=0 --depth=0 -q",
                packFileStream,
                parseStdOutLine: null,
                gitObjectsDirectory: gitObjectsDirectory);
        }

        /// <summary>
        /// Write a new commit graph in the specified pack directory. Crawl the given pack-
        /// indexes for commits and then close under everything reachable or exists in the
        /// previous graph file.
        ///
        /// This will update the graph-head file to point to the new commit graph and delete
        /// any expired graph files that previously existed.
        /// </summary>
        public Result WriteCommitGraph(string objectDir, List<string> packs)
        {
            // Do not expire commit-graph files that have been modified in the last hour.
            // This will prevent deleting any commit-graph files that are currently in the commit-graph-chain.
            string command = $"commit-graph write --stdin-packs --split --size-multiple=4 --expire-time={ExpireTimeDateString} --object-dir \"{objectDir}\"";
            return this.InvokeGitInWorkingDirectoryRoot(
                command,
                useReadObjectHook: true,
                writeStdIn: writer =>
                {
                    foreach (string packIndex in packs)
                    {
                        writer.WriteLine(packIndex);
                    }

                    // We need to close stdin or else the process will not terminate.
                    writer.Close();
                });
        }

        public Result VerifyCommitGraph(string objectDir)
        {
            string command = "commit-graph verify --shallow --object-dir \"" + objectDir + "\"";
            return this.InvokeGitInWorkingDirectoryRoot(command, useReadObjectHook: true);
        }

        public Result IndexPack(string packfilePath, string idxOutputPath)
        {
            /* Git's default thread count is Environment.ProcessorCount / 2, with a maximum of 20.
             * Testing shows that we can get a 5% decrease in gvfs clone time for large repositories by using more threads, but
             * we won't go over ProcessorCount or 20. */
            var threadCount = Math.Min(Environment.ProcessorCount, 20);
            string command = $"index-pack --threads={threadCount} -o \"{idxOutputPath}\" \"{packfilePath}\"";

            // If index-pack is invoked within an enlistment, then it reads all the other objects and pack indexes available
            // in the enlistment in order to verify references from within this pack file, even if --verify or similar
            // options are not passed.
            // Since we aren't verifying, we invoke index-pack outside the enlistment for performance.
            return this.InvokeGitOutsideEnlistment(command);
        }

        /// <summary>
        /// Write a new multi-pack-index (MIDX) in the specified pack directory.
        ///
        /// If no new packfiles are found, then this is a no-op.
        /// </summary>
        public Result WriteMultiPackIndex(string objectDir)
        {
            // We override the config settings so we keep writing the MIDX file even if it is disabled for reads.
            return this.InvokeGitAgainstDotGitFolder("-c core.multiPackIndex=true multi-pack-index write --object-dir=\"" + objectDir + "\" --no-progress");
        }

        public Result VerifyMultiPackIndex(string objectDir)
        {
            return this.InvokeGitAgainstDotGitFolder("-c core.multiPackIndex=true multi-pack-index verify --object-dir=\"" + objectDir + "\" --no-progress");
        }

        /// <summary>
        /// Verifies the integrity of a single packfile via its .idx. Returns a failure exit code if the
        /// pack is truncated or otherwise unreadable. Used by pack maintenance recovery to determine
        /// which pack is corrupt - the "could not load pack N" ordinal reported by the multi-pack-index
        /// is an internal position, not a filename, so it cannot be mapped to a file directly.
        /// </summary>
        public Result VerifyPack(string packIndexPath)
        {
            return this.InvokeGitAgainstDotGitFolder("verify-pack \"" + packIndexPath + "\"");
        }

        public Result RemoteAdd(string remoteName, string url)
        {
            return this.InvokeGitAgainstDotGitFolder("remote add " + remoteName + " " + url);
        }

        public Result CatFileGetType(string objectId)
        {
            return this.InvokeGitAgainstDotGitFolder("cat-file -t " + objectId);
        }

        public Result LsTree(string treeish, Action<string> parseStdOutLine, bool recursive, bool showAllTrees = false, bool showDirectories = false)
        {
            return this.InvokeGitAgainstDotGitFolder(
                "ls-tree " + (recursive ? "-r " : string.Empty) + (showAllTrees ? "-t " : string.Empty) + (showDirectories ? "-d " : string.Empty) + treeish,
                null,
                parseStdOutLine);
        }

        /// <summary>
        /// Runs git ls-files -s to list all tracked files with their mode, SHA, and path.
        /// Reads from the index (fast) rather than walking tree objects (slow).
        /// </summary>
        public Result LsFilesStaging(Action<string> parseStdOutLine)
        {
            return this.InvokeGitInWorkingDirectoryRoot(
                "ls-files -s",
                useReadObjectHook: false,
                parseStdOutLine: parseStdOutLine);
        }

        public Result LsFiles(Action<string> parseStdOutLine)
        {
            return this.InvokeGitInWorkingDirectoryRoot(
                "ls-files -v",
                useReadObjectHook: false,
                parseStdOutLine: parseStdOutLine);
        }

        public Result SetUpstream(string branchName, string upstream)
        {
            return this.InvokeGitAgainstDotGitFolder("branch --set-upstream-to=" + upstream + " " + branchName);
        }

        public Result UpdateBranchSymbolicRef(string refToUpdate, string targetRef)
        {
            return this.InvokeGitAgainstDotGitFolder("symbolic-ref " + refToUpdate + " " + targetRef);
        }

        public Result UpdateBranchSha(string refToUpdate, string targetSha)
        {
            // If oldCommitResult doesn't fail, then the branch exists and update-ref will want the old sha
            Result oldCommitResult = this.RevParse(refToUpdate);
            string oldSha = string.Empty;
            if (oldCommitResult.ExitCodeIsSuccess)
            {
                oldSha = oldCommitResult.Output.TrimEnd('\n');
            }

            return this.InvokeGitAgainstDotGitFolder("update-ref --no-deref " + refToUpdate + " " + targetSha + " " + oldSha);
        }

        public Result ReadTree(string treeIsh)
        {
            return this.InvokeGitAgainstDotGitFolder("read-tree " + treeIsh);
        }

        public Result PrunePacked(string gitObjectDirectory)
        {
            return this.InvokeGitAgainstDotGitFolder(
                "prune-packed -q",
                writeStdIn: null,
                parseStdOutLine: null,
                gitObjectsDirectory: gitObjectDirectory);
        }

        public Result MultiPackIndexExpire(string gitObjectDirectory)
        {
            return this.InvokeGitAgainstDotGitFolder($"multi-pack-index expire --object-dir=\"{gitObjectDirectory}\" --no-progress");
        }

        public Result MultiPackIndexRepack(string gitObjectDirectory, string batchSize)
        {
            return this.InvokeGitAgainstDotGitFolder($"-c pack.threads=1 -c repack.packKeptObjects=true multi-pack-index repack --object-dir=\"{gitObjectDirectory}\" --batch-size={batchSize} --no-progress");
        }

        public Process GetGitProcess(string command, string workingDirectory, string dotGitDirectory, bool useReadObjectHook, string gitObjectsDirectory, bool usePreCommandHook, bool mayRequireAuth = false, bool? hasVisibleConsoleWindow = null)
        {
            ProcessStartInfo processInfo = ProcessHelper.CreateGitStartInfo(this.gitBinPath);
            processInfo.WorkingDirectory = workingDirectory;
            processInfo.UseShellExecute = false;
            processInfo.RedirectStandardInput = true;
            processInfo.RedirectStandardOutput = true;
            processInfo.RedirectStandardError = true;
            processInfo.WindowStyle = ProcessWindowStyle.Hidden;

            // CreateNoWindow=false avoids allocating a hidden conhost.exe per child
            // process. This is safe because both stdout and stderr are redirected via
            // pipes, so the child never needs a console for I/O. If a future change
            // stops redirecting either stream (to forward output to the parent console
            // instead), CreateNoWindow must be set to true for that case — otherwise
            // the non-redirected stream inherits the parent's console handle, which
            // may be absent when running as a service, causing lost output.
            //
            // When a command may require authentication, git can launch the credential
            // manager. Detaching from a hidden console (CreateNoWindow=true) makes that
            // prompt appear on top instead of behind other windows. See
            // GVFSPlatform.CurrentProcessHasVisibleConsoleWindow for the full rationale.
            // A caller that already probed the console visibility passes the result in
            // hasVisibleConsoleWindow so the logged and acted-on value stay identical;
            // otherwise probe here. The && short-circuits the probe when auth cannot
            // be required.
            processInfo.CreateNoWindow = mayRequireAuth && !(hasVisibleConsoleWindow ?? CurrentProcessHasVisibleConsoleWindowSafe());

            processInfo.StandardOutputEncoding = UTF8NoBOM;
            processInfo.StandardErrorEncoding = UTF8NoBOM;

            // Removing trace variables that might change git output and break parsing
            // List of environment variables: https://git-scm.com/book/gr/v2/Git-Internals-Environment-Variables
            foreach (string key in processInfo.EnvironmentVariables.Keys.Cast<string>().ToList())
            {
                // If GIT_TRACE is set to a fully-rooted path, then Git sends the trace
                // output to that path instead of stdout (GIT_TRACE=1) or stderr (GIT_TRACE=2).
                if (key.StartsWith("GIT_TRACE", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        if (!Path.IsPathRooted(processInfo.EnvironmentVariables[key]))
                        {
                            processInfo.EnvironmentVariables.Remove(key);
                        }
                    }
                    catch (ArgumentException)
                    {
                        processInfo.EnvironmentVariables.Remove(key);
                    }
                }
            }

            processInfo.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            processInfo.EnvironmentVariables["GCM_VALIDATE"] = "0";

            if (gitObjectsDirectory != null)
            {
                processInfo.EnvironmentVariables["GIT_OBJECT_DIRECTORY"] = gitObjectsDirectory;
            }

            if (this.indexFileOverride != null)
            {
                processInfo.EnvironmentVariables["GIT_INDEX_FILE"] = this.indexFileOverride;
            }

            if (!useReadObjectHook)
            {
                command = "-c " + GitConfigSetting.CoreVirtualizeObjectsName + "=false " + command;
            }

            if (!usePreCommandHook)
            {
                processInfo.EnvironmentVariables["COMMAND_HOOK_LOCK"] = "true";
            }

            if (!string.IsNullOrEmpty(dotGitDirectory))
            {
                command = "--git-dir=\"" + dotGitDirectory + "\" " + command;
            }

            processInfo.Arguments = command;

            Process executingProcess = new Process();
            executingProcess.StartInfo = processInfo;

            return executingProcess;
        }

        protected virtual Result InvokeGitImpl(
            string command,
            string workingDirectory,
            string dotGitDirectory,
            bool useReadObjectHook,
            Action<StreamWriter> writeStdIn,
            Action<string> parseStdOutLine,
            int timeoutMs,
            string gitObjectsDirectory = null,
            bool usePreCommandHook = true,
            Action<string> parseStdOutToken = null,
            bool mayRequireAuth = false,
            bool? hasVisibleConsoleWindow = null)
        {
            if (failedToSetEncoding && writeStdIn != null)
            {
                return new Result(string.Empty, "Attempting to use to stdin, but the process does not have the right input encodings set.", Result.GenericFailureCode);
            }

            // NUL-delimited streaming reads stdout synchronously on this thread, so it cannot be combined
            // with line streaming. A finite timeout is honored via a watchdog (see the streaming branch
            // below) rather than the WaitForExit(timeoutMs) path used for buffered reads.
            if (parseStdOutToken != null && parseStdOutLine != null)
            {
                throw new InvalidOperationException($"{nameof(parseStdOutToken)} cannot be combined with {nameof(parseStdOutLine)}.");
            }

            Dictionary<string, string> credentialFillEnvironment = null;
            try
            {
                // From https://msdn.microsoft.com/en-us/library/system.diagnostics.process.standardoutput.aspx
                // To avoid deadlocks, use asynchronous read operations on at least one of the streams.
                // Do not perform a synchronous read to the end of both redirected streams.
                using (this.executingProcess = this.GetGitProcess(command, workingDirectory, dotGitDirectory, useReadObjectHook, gitObjectsDirectory: gitObjectsDirectory, usePreCommandHook: usePreCommandHook, mayRequireAuth: mayRequireAuth, hasVisibleConsoleWindow: hasVisibleConsoleWindow))
                {
                    // Bound how much stdout/stderr we buffer so a pathologically noisy git command
                    // cannot grow these buffers without limit until GVFS.Mount hits an
                    // OutOfMemoryException. stderr gets a tight cap (it is diagnostic); stdout gets a
                    // large cap sized for the biggest real repositories. Truncation is surfaced on the
                    // Result so callers of correctness-critical commands can fail safe.
                    BoundedGitOutputBuffer output = new BoundedGitOutputBuffer(MaxCapturedStdOutChars);
                    BoundedGitOutputBuffer errors = new BoundedGitOutputBuffer(MaxCapturedStdErrChars);

                    this.executingProcess.ErrorDataReceived += (sender, args) =>
                    {
                        if (args.Data != null)
                        {
                            errors.AppendLine(args.Data);
                        }
                    };

                    // In NUL-delimited streaming mode we read stdout ourselves (below) rather than using
                    // the line-based async reader, so we do not subscribe OutputDataReceived.
                    if (parseStdOutToken == null)
                    {
                        this.executingProcess.OutputDataReceived += (sender, args) =>
                        {
                            if (args.Data != null)
                            {
                                if (parseStdOutLine != null)
                                {
                                    parseStdOutLine(args.Data);
                                }
                                else
                                {
                                    output.AppendLine(args.Data);
                                }
                            }
                        };
                    }

                    lock (this.executionLock)
                    {
                        lock (this.processLock)
                        {
                            if (this.stopping)
                            {
                                return new Result(string.Empty, nameof(GitProcess) + " is stopping", Result.GenericFailureCode);
                            }

                            if (mayRequireAuth && command == GenerateCredentialVerbCommand("fill"))
                            {
                                credentialFillEnvironment = this.executingProcess.StartInfo.Environment
                                    .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                            }

                            this.executingProcess.Start();

                            if (this.LowerPriority)
                            {
                                try
                                {
                                    this.executingProcess.PriorityClass = ProcessPriorityClass.BelowNormal;
                                }
                                catch (InvalidOperationException)
                                {
                                    // This is thrown if the process completes before we can set its priority.
                                }
                            }
                        }

                        writeStdIn?.Invoke(this.executingProcess.StandardInput);
                        this.executingProcess.StandardInput.Close();

                        // Always drain stderr asynchronously so the child can never block writing to it.
                        this.executingProcess.BeginErrorReadLine();

                        if (parseStdOutToken != null)
                        {
                            // Read stdout synchronously, splitting on NUL and handing each record to the
                            // callback as it arrives. Because stderr is drained asynchronously above, a
                            // synchronous stdout read cannot deadlock. Only a single record is held in
                            // memory at a time, so an arbitrarily large result (e.g. every staged file in
                            // a monorepo) is processed without buffering the whole thing.
                            //
                            // Optional watchdog: the synchronous read would otherwise block forever on a
                            // git that never closes stdout. When a finite timeout is configured, arm a
                            // timer that kills the process tree; the blocked Read then returns EOF and we
                            // surface a timeout. Default (timeoutMs == Timeout.Infinite) leaves streaming
                            // unbounded, matching the buffered path.
                            bool killedByTimeout = false;
                            bool readCompleted = false;
                            Timer watchdog = null;
                            if (timeoutMs != Timeout.Infinite)
                            {
                                watchdog = new Timer(
                                    _ =>
                                    {
                                        lock (this.processLock)
                                        {
                                            // Only kill if the read is still in progress. Guarding on
                                            // readCompleted (set under the same lock once the read returns)
                                            // prevents a late callback from reporting a false timeout or
                                            // killing a subsequent process reused on this instance.
                                            if (!readCompleted && this.executingProcess != null)
                                            {
                                                killedByTimeout = true;
                                                GVFSPlatform.Instance.TryKillProcessTree(this.executingProcess.Id, out int _, out string _);
                                            }
                                        }
                                    },
                                    state: null,
                                    dueTime: timeoutMs,
                                    period: Timeout.Infinite);
                            }

                            try
                            {
                                ReadStdOutTokens(this.executingProcess.StandardOutput, parseStdOutToken);
                            }
                            catch
                            {
                                // The stdout read or a streaming callback threw. The child git process is
                                // still running; disposing the Process wrapper (the using block below) would
                                // not end the child, leaking it. Kill the process tree before letting the
                                // exception propagate. Do not set 'stopping' here (unlike
                                // TryKillRunningProcess): this instance may be reused for later git calls.
                                lock (this.processLock)
                                {
                                    if (this.executingProcess != null)
                                    {
                                        GVFSPlatform.Instance.TryKillProcessTree(this.executingProcess.Id, out int _, out string _);
                                    }
                                }

                                throw;
                            }
                            finally
                            {
                                // Disarm the watchdog under the lock so an in-flight callback either ran
                                // before this or becomes a no-op, then dispose the timer.
                                lock (this.processLock)
                                {
                                    readCompleted = true;
                                }

                                watchdog?.Dispose();
                            }

                            // stdout is at EOF, so git is normally about to exit. Bound this final wait:
                            // neither the watchdog (now disposed) nor a caller timeout covers it, so a
                            // wedged git or a partially-successful tree-kill (a surviving grandchild still
                            // holding the pipe) would otherwise pin this thread forever - the exact
                            // maintenance/prefetch hang this change is meant to avoid. Reuse the caller's
                            // timeout as the grace when one was set, otherwise a generous fixed ceiling.
                            int postReadGraceMs = timeoutMs != Timeout.Infinite ? timeoutMs : DefaultPostReadGraceMs;
                            if (!this.WaitForExitWithCancellation(postReadGraceMs, out bool _))
                            {
                                // git is still alive after stdout closed. Kill the tree again and fail
                                // rather than trust a partial exit code or block indefinitely.
                                lock (this.processLock)
                                {
                                    if (this.executingProcess != null)
                                    {
                                        GVFSPlatform.Instance.TryKillProcessTree(this.executingProcess.Id, out int _, out string _);
                                    }
                                }

                                // Distinct, self-identifying message so a field occurrence is measurable
                                // through the caller's error logging (GitProcess has no tracer of its own).
                                return new Result(string.Empty, "GitProcess streaming read: git did not exit within " + postReadGraceMs + "ms after stdout closed; killed process tree. " + errors.ToString(), Result.GenericFailureCode, outputTruncated: false, errorsTruncated: errors.Truncated);
                            }

                            // git has exited, so this parameterless WaitForExit() is now instant and
                            // guarantees the async stderr readers have flushed before we read Errors.
                            this.executingProcess.WaitForExit();

                            if (killedByTimeout)
                            {
                                return new Result(string.Empty, "Operation timed out: " + errors.ToString(), Result.GenericFailureCode, outputTruncated: false, errorsTruncated: errors.Truncated);
                            }
                        }
                        else
                        {
                            this.executingProcess.BeginOutputReadLine();

                            if (!this.executingProcess.WaitForExit(timeoutMs))
                            {
                                this.executingProcess.Kill();

                                return new Result(output.ToString(), "Operation timed out: " + errors.ToString(), Result.GenericFailureCode, output.Truncated, errors.Truncated)
                                {
                                    CredentialFillEnvironment = credentialFillEnvironment,
                                };
                            }
                        }

                        // A timed wait does not wait for redirected-stream callbacks to finish.
                        this.executingProcess.WaitForExit();
                    }

                    return new Result(output.ToString(), errors.ToString(), this.executingProcess.ExitCode, output.Truncated, errors.Truncated)
                    {
                        CredentialFillEnvironment = credentialFillEnvironment,
                    };
                }
            }
            catch (Win32Exception e)
            {
                return new Result(string.Empty, e.Message, Result.GenericFailureCode)
                {
                    CredentialFillEnvironment = credentialFillEnvironment,
                };
            }
            finally
            {
                this.executingProcess = null;
            }
        }

        /// <summary>
        /// Waits up to <paramref name="timeoutMs"/> (or indefinitely when negative) for
        /// <see cref="executingProcess"/> to exit. When <paramref name="cancellationToken"/> can be
        /// canceled, polls at a short interval so a cancellation (e.g. mount shutdown) is observed
        /// promptly, since <see cref="Process.WaitForExit(int)"/> has no cancellation-aware overload;
        /// otherwise it waits in a single call. Shared by the streaming and buffered paths so both bound
        /// their waits identically.
        /// </summary>
        /// <returns>True if the process exited; false if it timed out or was canceled (the caller should kill it).</returns>
        private bool WaitForExitWithCancellation(int timeoutMs, out bool cancellationRequested, CancellationToken cancellationToken = default)
        {
            cancellationRequested = false;

            if (!cancellationToken.CanBeCanceled)
            {
                // No cancellation to observe, so a single bounded wait suffices - no need to poll.
                return this.executingProcess.WaitForExit(timeoutMs);
            }

            const int PollIntervalMs = 100;
            Stopwatch stopwatch = Stopwatch.StartNew();
            while (true)
            {
                int waitMs = PollIntervalMs;
                if (timeoutMs >= 0)
                {
                    long remainingMs = timeoutMs - stopwatch.ElapsedMilliseconds;
                    if (remainingMs <= 0)
                    {
                        return false;
                    }

                    waitMs = (int)Math.Min(PollIntervalMs, remainingMs);
                }

                if (this.executingProcess.WaitForExit(waitMs))
                {
                    return true;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    cancellationRequested = true;
                    return false;
                }
            }
        }

        private static string GenerateCredentialVerbCommand(string verb)
        {
            return $"-c {GitConfigSetting.CredentialUseHttpPath}=true credential {verb}";
        }

        /// <summary>
        /// Reads a redirected stdout stream that is NUL-delimited (git's "-z" machine-readable format),
        /// invoking <paramref name="parseStdOutToken"/> once per NUL-terminated record as it is read.
        /// Only a single record is accumulated at a time, so an arbitrarily large result is processed
        /// without buffering the entire stream.
        /// </summary>
        internal static void ReadStdOutTokens(StreamReader reader, Action<string> parseStdOutToken)
        {
            StringBuilder token = new StringBuilder();
            char[] buffer = new char[8192];
            int read;

            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] == '\0')
                    {
                        parseStdOutToken(token.ToString());
                        token.Clear();
                    }
                    else
                    {
                        token.Append(buffer[i]);
                    }
                }
            }

            // git's -z output always terminates the final record with a NUL, so there should be nothing
            // left here. Flush any trailing partial record defensively rather than dropping it.
            if (token.Length > 0)
            {
                parseStdOutToken(token.ToString());
            }
        }

        private static bool CurrentProcessHasVisibleConsoleWindowSafe()
        {
            try
            {
                return GVFSPlatform.Instance.CurrentProcessHasVisibleConsoleWindow();
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                // If the native console probe cannot run, assume a visible console so callers keep
                // the previous behavior (CreateNoWindow=false) rather than aborting the command.
                return true;
            }
        }

        private Result InvokeCredentialFill(
            ITracer tracer,
            string command,
            string input,
            bool hasVisibleConsoleWindow,
            out bool usedDotGitFolder,
            int timeoutMs = Timeout.Infinite)
        {
            // Each attempt gets only the time that remains of the caller's timeout.
            Stopwatch timer = Stopwatch.StartNew();
            bool firstAttempt = true;
            bool lastAttemptUsedDotGitFolder = false;
            Result result = GitConfigReadRetry.InvokeResult(
                "credential fill",
                () =>
                {
                    int attemptTimeoutMs = firstAttempt || timeoutMs == Timeout.Infinite
                        ? timeoutMs
                        : (int)Math.Max(0, timeoutMs - timer.ElapsedMilliseconds);
                    firstAttempt = false;
                    return this.InvokeGitAgainstDotGitFolderOrOutsideEnlistment(
                        command,
                        stdin => stdin.Write(input),
                        out lastAttemptUsedDotGitFolder,
                        parseStdOutLine: null,
                        usePreCommandHook: false,
                        timeoutMs: attemptTimeoutMs,
                        mayRequireAuth: true,
                        hasVisibleConsoleWindow: hasVisibleConsoleWindow);
                },
                IsCredentialConfigReadFailure,
                tracer,
                this.configReadDelay,
                canWait: delay => timeoutMs == Timeout.Infinite || timeoutMs - timer.ElapsedMilliseconds > delay.TotalMilliseconds,
                beforeRetry: result => TraceCredentialFillErrorOutput(tracer, result.Errors));
            usedDotGitFolder = lastAttemptUsedDotGitFolder;
            return result;
        }

        private static bool IsCredentialConfigReadFailure(Result result)
        {
            if (!result.ExitCodeIsFailure || result.ErrorsTruncated || result.OutputTruncated ||
                !string.IsNullOrEmpty(result.Output))
            {
                return false;
            }

            // Only retry Git's config-read failure, not a credential helper or prompt failure.
            bool configReadFailed = false;
            bool transientAccessFailure = false;
            foreach (string errorLine in result.Errors.Split('\n'))
            {
                string line = errorLine.TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                if (line == "fatal: unknown error occurred while reading the configuration files")
                {
                    configReadFailed = true;
                }
                else if (line.StartsWith("warning: unable to access '", StringComparison.Ordinal) &&
                    GitConfigReadRetry.IsTransientFileAccessError(line))
                {
                    transientAccessFailure = true;
                }
                else
                {
                    return false;
                }
            }

            return configReadFailed && transientAccessFailure;
        }

        private Result ReadConfig(string settingName, string command, bool forceOutsideEnlistment, PhysicalFileSystem fileSystem)
        {
            fileSystem = fileSystem ?? new PhysicalFileSystem();

            // This method is called at clone time, so the physical repo may not exist yet.
            // Pre-command hook never applies to `git config` reads (no working tree
            // mutation happens), and skipping the hook makes us robust to a broken
            // hook config in the enlistment - which is exactly what we'd be trying
            // to repair via TryUpdateHooks at mount time.
            return
                fileSystem.DirectoryExists(this.workingDirectoryRoot) && !forceOutsideEnlistment
                    ? this.InvokeConfigRead(settingName, () => this.InvokeGitAgainstDotGitFolder(command, usePreCommandHook: false))
                    : this.InvokeConfigRead(settingName, () => this.InvokeGitOutsideEnlistment(command));
        }

        private Result InvokeConfigRead(string configName, Func<Result> readConfig)
        {
            return GitProcessConfigReader.Read(
                configName,
                readConfig,
                this.tracer,
                this.configReadDelay);
        }

        private static void AddCredentialFillResult(EventMetadata data, Result result)
        {
            // Describes the failure without the text of stderr, which can contain a secret.
            data.Add("ExitCode", result.ExitCode);
            data.Add("ErrorsLength", result.Errors.Length);
            data.Add("ErrorsTruncated", result.ErrorsTruncated);
        }

        private static void TraceCredentialFillFailure(ITracer tracer, EventMetadata errorData, string errors)
        {
            tracer.RelatedWarning(errorData, "Git could not get credentials", Keywords.Network | Keywords.Telemetry);
            TraceCredentialFillErrorOutput(tracer, errors);
        }

        private static void TraceCredentialFillErrorOutput(ITracer tracer, string errors)
        {
            // Git can echo unparseable helper output, including secrets, to stderr. Telemetry events and
            // the error message that is returned to callers carry no stderr; the text stays in the local log.
            tracer.RelatedWarning("Git credential fill error output: " + errors);
        }

        private static string GetCredentialFillFailureMessage(Result result)
        {
            return "Git credential fill failed with exit code " + result.ExitCode + "; see the log for its error output";
        }

        private static void TraceCredentialFillMissingPassword(ITracer tracer, EventMetadata errorData, Result result)
        {
            AddCredentialFillResult(errorData, result);
            errorData.Add("OutputKeys", GetCredentialOutputKeys(result.Output, result.OutputTruncated));
            tracer.RelatedWarning(errorData, MissingPasswordErrorMessage, Keywords.Network | Keywords.Telemetry);
        }

        /// <summary>
        /// Summarizes the output of "git credential fill" for diagnostics.
        /// The output is a list of "key=value" lines that can include the
        /// plaintext secret, so the summary never includes a value.
        /// Lines end at "\n", as in git. Each line maps to a known key name,
        /// "&lt;other&gt;" for an unknown key, or "&lt;malformed&gt;" for a line
        /// without a key. The summary lists at most
        /// <see cref="MaxCredentialOutputKeys"/> lines.
        /// </summary>
        private static string GetCredentialOutputKeys(string credentialOutput, bool outputTruncated)
        {
            if (string.IsNullOrEmpty(credentialOutput))
            {
                return string.Empty;
            }

            if (outputTruncated)
            {
                return "<truncated>";
            }

            StringBuilder keys = new StringBuilder();
            int keyCount = 0;
            int position = 0;
            while (position < credentialOutput.Length)
            {
                int lineEnd = credentialOutput.IndexOf('\n', position);
                if (lineEnd < 0)
                {
                    lineEnd = credentialOutput.Length;
                }

                ReadOnlySpan<char> line = credentialOutput.AsSpan(position, lineEnd - position).TrimEnd('\r');
                position = lineEnd + 1;
                if (line.IsWhiteSpace())
                {
                    continue;
                }

                if (keyCount == MaxCredentialOutputKeys)
                {
                    keys.Append(",...");
                    break;
                }

                if (keyCount > 0)
                {
                    keys.Append(',');
                }

                int separatorIndex = line.IndexOf('=');
                if (separatorIndex <= 0)
                {
                    keys.Append("<malformed>");
                }
                else if (separatorIndex > MaxCredentialOutputKeyLength)
                {
                    keys.Append("<other>");
                }
                else
                {
                    string key = line.Slice(0, separatorIndex).ToString();
                    keys.Append(CredentialOutputKeyAllowlist.Contains(key) ? key : "<other>");
                }

                keyCount++;
            }

            return keys.ToString();
        }

        /// <summary>
        /// Returns the value of the "key=value" line that starts with <paramref name="prefix"/>,
        /// or null if no line has that prefix. Lines end at "\n", the last line need not end with one,
        /// and a repeated key takes its last value. This is how git reads credential output.
        /// </summary>
        /// <remarks>
        /// The scan reads all of the output, with no early exit, because the last value wins. The
        /// output is bounded by <see cref="MaxCapturedStdOutChars"/> and a real helper writes a few lines.
        /// Unlike git, which stops reading at the first empty line, this skips empty lines and keeps
        /// reading. That accepts every output that git accepts.
        /// </remarks>
        private static string ParseValue(string contents, string prefix)
        {
            string value = null;
            int position = 0;
            while (position < contents.Length)
            {
                int lineEnd = contents.IndexOf('\n', position);
                if (lineEnd < 0)
                {
                    lineEnd = contents.Length;
                }

                ReadOnlySpan<char> line = contents.AsSpan(position, lineEnd - position).TrimEnd('\r');
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    value = line.Slice(prefix.Length).ToString();
                }

                position = lineEnd + 1;
            }

            return value;
        }

        /// <summary>
        /// Parses `git config --list -z` output. Each entry ends with NUL and is either
        /// "key", for a key without a value, or "key\nvalue". GitProcess reads output by
        /// line, so the separator arrives as "\r\n" and a final line break follows.
        /// </summary>
        private static bool TryParseConfigEntries(Result result, out Dictionary<string, List<string>> configEntries)
        {
            configEntries = null;
            if (result.ExitCodeIsFailure)
            {
                return false;
            }

            configEntries = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in (result.Output ?? string.Empty).Split('\0'))
            {
                int separator = entry.IndexOf('\n');
                string key = (separator < 0 ? entry : entry.Substring(0, separator)).TrimEnd('\r');
                if (key.Length == 0)
                {
                    continue;
                }

                string value = separator < 0 ? null : entry.Substring(separator + 1);

                if (!configEntries.TryGetValue(key, out List<string> values))
                {
                    values = new List<string>();
                    configEntries.Add(key, values);
                }

                values.Add(value);
            }

            return true;
        }

        /// <summary>
        /// Invokes git.exe without a working directory set.
        /// </summary>
        /// <remarks>
        /// For commands where git doesn't need to be (or can't be) run from inside an enlistment.
        /// eg. 'git init' or 'git version'
        /// </remarks>
        private Result InvokeGitOutsideEnlistment(string command)
        {
            return this.InvokeGitOutsideEnlistment(command, null, null);
        }

        private Result InvokeGitOutsideEnlistment(
            string command,
            Action<StreamWriter> writeStdIn,
            Action<string> parseStdOutLine,
            int timeout = -1,
            bool usePreCommandHook = true,
            bool mayRequireAuth = false,
            bool? hasVisibleConsoleWindow = null)
        {
            return this.InvokeGitImpl(
                command,
                workingDirectory: Environment.SystemDirectory,
                dotGitDirectory: null,
                useReadObjectHook: false,
                writeStdIn: writeStdIn,
                parseStdOutLine: parseStdOutLine,
                timeoutMs: timeout,
                usePreCommandHook: usePreCommandHook,
                mayRequireAuth: mayRequireAuth,
                hasVisibleConsoleWindow: hasVisibleConsoleWindow);
        }

        /// <summary>
        /// Invokes git.exe against an enlistment's .git folder when that folder exists,
        /// and outside the enlistment when it does not.
        /// </summary>
        /// <remarks>
        /// For commands that prefer an enlistment's configuration but do not require a
        /// repository to run. Naming a --git-dir that is absent is not merely redundant:
        /// git resolves that path before it evaluates an 'includeIf "gitdir:..."'
        /// condition, so a user who has such a section in their config gets
        /// "fatal: Invalid path ...: No such file or directory" and the command never
        /// runs. The condition does not have to match for this to happen.
        ///
        /// The credential verbs need this because 'gvfs clone' authenticates before it
        /// creates the enlistment. This method should be used only with commands that
        /// still behave correctly with no repository, because there is no repo-local
        /// configuration to read on the fallback path.
        /// </remarks>
        private Result InvokeGitAgainstDotGitFolderOrOutsideEnlistment(
            string command,
            Action<StreamWriter> writeStdIn,
            Action<string> parseStdOutLine = null,
            bool usePreCommandHook = true,
            int timeoutMs = -1,
            bool mayRequireAuth = false,
            bool? hasVisibleConsoleWindow = null)
        {
            return this.InvokeGitAgainstDotGitFolderOrOutsideEnlistment(
                command,
                writeStdIn,
                out bool _,
                parseStdOutLine,
                usePreCommandHook,
                timeoutMs,
                mayRequireAuth,
                hasVisibleConsoleWindow);
        }

        /// <summary>
        /// Overload that reports which route was taken, so callers can record it.
        /// </summary>
        /// <param name="usedDotGitFolder">
        /// True when --git-dir was passed and repo-local configuration was therefore
        /// visible to git; false when the command ran with no repository.
        /// </param>
        private Result InvokeGitAgainstDotGitFolderOrOutsideEnlistment(
            string command,
            Action<StreamWriter> writeStdIn,
            out bool usedDotGitFolder,
            Action<string> parseStdOutLine = null,
            bool usePreCommandHook = true,
            int timeoutMs = -1,
            bool mayRequireAuth = false,
            bool? hasVisibleConsoleWindow = null)
        {
            // Evaluate once so the reported route always matches the route taken.
            usedDotGitFolder = this.DotGitRootExists();

            if (usedDotGitFolder)
            {
                return this.InvokeGitAgainstDotGitFolder(
                    command,
                    writeStdIn,
                    parseStdOutLine,
                    usePreCommandHook: usePreCommandHook,
                    timeoutMs: timeoutMs,
                    mayRequireAuth: mayRequireAuth,
                    hasVisibleConsoleWindow: hasVisibleConsoleWindow);
            }

            return this.InvokeGitOutsideEnlistment(
                command,
                writeStdIn,
                parseStdOutLine,
                timeout: timeoutMs,
                usePreCommandHook: usePreCommandHook,
                mayRequireAuth: mayRequireAuth,
                hasVisibleConsoleWindow: hasVisibleConsoleWindow);
        }

        /// <summary>
        /// Determines whether the enlistment's .git exists. In a linked worktree .git is a
        /// file that points at the real git directory rather than a folder, so check for both.
        /// </summary>
        private bool DotGitRootExists()
        {
            if (string.IsNullOrEmpty(this.gitDirPath))
            {
                return false;
            }

            return Directory.Exists(this.gitDirPath) || File.Exists(this.gitDirPath);
        }

        /// <summary>
        /// Invokes git.exe from an enlistment's repository root
        /// </summary>
        private Result InvokeGitInWorkingDirectoryRoot(
            string command,
            bool useReadObjectHook,
            Action<StreamWriter> writeStdIn = null,
            Action<string> parseStdOutLine = null,
            Action<string> parseStdOutToken = null,
            int timeoutMs = -1)
        {
            return this.InvokeGitImpl(
                command,
                workingDirectory: this.workingDirectoryRoot,
                dotGitDirectory: null,
                useReadObjectHook: useReadObjectHook,
                writeStdIn: writeStdIn,
                parseStdOutLine: parseStdOutLine,
                timeoutMs: timeoutMs,
                parseStdOutToken: parseStdOutToken);
        }

        /// <summary>
        /// Invokes git.exe against this process's --git-dir path. In a linked worktree this is
        /// the worktree's .git file, not the gitdir target named inside it.
        /// This method should be used only with git-commands that ignore the working directory
        /// </summary>
        private Result InvokeGitAgainstDotGitFolder(string command, bool usePreCommandHook = true)
        {
            return this.InvokeGitAgainstDotGitFolder(command, null, null, usePreCommandHook: usePreCommandHook);
        }

        private Result InvokeGitAgainstDotGitFolder(
            string command,
            Action<StreamWriter> writeStdIn,
            Action<string> parseStdOutLine,
            bool usePreCommandHook = true,
            string gitObjectsDirectory = null,
            int timeoutMs = -1,
            bool mayRequireAuth = false,
            bool? hasVisibleConsoleWindow = null)
        {
            // This git command should not need/use the working directory of the repo.
            // Run git.exe in Environment.SystemDirectory to ensure the git.exe process
            // does not touch the working directory
            return this.InvokeGitImpl(
                command,
                workingDirectory: Environment.SystemDirectory,
                dotGitDirectory: this.gitDirPath,
                useReadObjectHook: false,
                writeStdIn: writeStdIn,
                parseStdOutLine: parseStdOutLine,
                timeoutMs: timeoutMs,
                gitObjectsDirectory: gitObjectsDirectory,
                usePreCommandHook: usePreCommandHook,
                mayRequireAuth: mayRequireAuth,
                hasVisibleConsoleWindow: hasVisibleConsoleWindow);
        }

        public class Result
        {
            public const int SuccessCode = 0;
            public const int GenericFailureCode = 1;

            public Result(string stdout, string stderr, int exitCode)
                : this(stdout, stderr, exitCode, outputTruncated: false, errorsTruncated: false)
            {
            }

            public Result(string stdout, string stderr, int exitCode, bool outputTruncated, bool errorsTruncated)
            {
                this.Output = stdout;
                this.Errors = stderr;
                this.ExitCode = exitCode;
                this.OutputTruncated = outputTruncated;
                this.ErrorsTruncated = errorsTruncated;
            }

            public string Output { get; }
            public string Errors { get; }
            public int ExitCode { get; }
            internal Dictionary<string, string> CredentialFillEnvironment { get; set; }

            /// <summary>
            /// True if the git process produced more stdout than the capture buffer allowed, so
            /// <see cref="Output"/> is incomplete. Callers whose correctness depends on the full output
            /// (e.g. the complete list of staged files) must treat this as a failure rather than acting
            /// on a partial result.
            /// </summary>
            public bool OutputTruncated { get; }

            /// <summary>
            /// True if the git process produced more stderr than the capture buffer allowed, so
            /// <see cref="Errors"/> is incomplete. This is expected for pathologically noisy commands and
            /// is safe: callers should log it for diagnostics but should not fail solely because of it.
            /// </summary>
            public bool ErrorsTruncated { get; }

            public bool ExitCodeIsSuccess
            {
                get { return this.ExitCode == Result.SuccessCode; }
            }

            public bool ExitCodeIsFailure
            {
                get { return !this.ExitCodeIsSuccess; }
            }

            public bool StderrContainsErrors()
            {
                if (!string.IsNullOrWhiteSpace(this.Errors))
                {
                    return !this.Errors
                        .Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                        .All(line => line.TrimStart().StartsWith("warning:", StringComparison.OrdinalIgnoreCase));
                }

                return false;
            }
        }

        /// <summary>
        /// Accumulates lines from a git process's redirected stdout or stderr while enforcing a hard
        /// upper bound on the number of characters buffered. Once the cap is reached, further input is
        /// dropped and a single truncation marker is appended. This prevents a noisy git command from
        /// growing an unbounded StringBuilder until GVFS.Mount hits an OutOfMemoryException. Whether
        /// truncation occurred is exposed via <see cref="Truncated"/>.
        /// </summary>
        public class BoundedGitOutputBuffer
        {
            private readonly StringBuilder builder = new StringBuilder();
            private readonly int maxChars;
            private bool truncated;

            public BoundedGitOutputBuffer(int maxChars)
            {
                this.maxChars = maxChars;
            }

            /// <summary>
            /// True once output has exceeded the cap and been truncated.
            /// </summary>
            public bool Truncated => this.truncated;

            /// <summary>
            /// Appends a single line (followed by a newline) unless doing so would exceed the cap. The
            /// first time the cap is reached, as much of the line as fits is kept and a truncation marker
            /// is appended; all subsequent lines are dropped.
            /// </summary>
            public void AppendLine(string line)
            {
                if (this.truncated)
                {
                    return;
                }

                // +1 accounts for the trailing newline we append after each line.
                if (this.builder.Length + line.Length + 1 > this.maxChars)
                {
                    int remaining = this.maxChars - this.builder.Length;
                    if (remaining > 0)
                    {
                        this.builder.Append(line, 0, Math.Min(remaining, line.Length));
                    }

                    this.builder.Append("\n[... GVFS truncated git output after " + this.maxChars + " characters to avoid OutOfMemoryException ...]\n");
                    this.truncated = true;
                    return;
                }

                this.builder.Append(line);
                this.builder.Append('\n');
            }

            public override string ToString()
            {
                return this.builder.ToString();
            }
        }

        public class ConfigResult
        {
            private readonly Result result;
            private readonly string configName;

            public ConfigResult(Result result, string configName)
            {
                this.result = result;
                this.configName = configName;
            }

            public bool TryParseAsString(out string value, out string error, string defaultValue = null)
            {
                value = defaultValue;
                error = string.Empty;

                if (this.result.ExitCodeIsFailure && this.result.StderrContainsErrors())
                {
                    error = "Error while reading '" + this.configName + "' from config: " + this.result.Errors;
                    return false;
                }

                if (this.result.ExitCodeIsSuccess)
                {
                    value = this.result.Output?.TrimEnd('\n');
                }

                return true;
            }

            public bool TryParseAsInt(int defaultValue, int minValue, out int value, out string error)
            {
                value = defaultValue;

                if (!this.TryParseAsString(out string valueString, out error))
                {
                    return false;
                }

                return GitConfigHelper.TryParseIntSetting(this.configName, valueString, defaultValue, minValue, out value, out error);
            }
        }
    }
}
