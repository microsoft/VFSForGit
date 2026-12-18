using GVFS.Common.FileSystem;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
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

        public static Result Init(Enlistment enlistment)
        {
            return new GitProcess(enlistment).InvokeGitOutsideEnlistment("init \"" + enlistment.WorkingDirectoryBackingRoot + "\"");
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

            Result result = this.InvokeGitAgainstDotGitFolder(
                GenerateCredentialVerbCommand("reject"),
                stdin => stdin.Write(stdinConfig),
                null,
                usePreCommandHook: false);

            if (result.ExitCodeIsFailure)
            {
                tracer.RelatedWarning(10109, "Git could not reject credentials: {0}", result.Errors);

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

            Result result = this.InvokeGitAgainstDotGitFolder(
                GenerateCredentialVerbCommand("approve"),
                stdin => stdin.Write(stdinConfig),
                null,
                usePreCommandHook: false);

            if (result.ExitCodeIsFailure)
            {
                tracer.RelatedWarning(10110, "Git could not approve credentials: {0}", result.Errors);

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

            using (ITracer activity = tracer.StartActivity(10111, "TryGetCertificatePassword", EventLevel.Informational))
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
                    hasVisibleConsoleWindow);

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

            using (ITracer activity = tracer.StartActivity(10112, nameof(this.TryGetCredential), EventLevel.Informational))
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
                    timeoutMs);

                if (gitCredentialOutput.ExitCodeIsFailure)
                {
                    this.TraceAuthenticationConfiguration(tracer, repoUrl, gitCredentialOutput.CredentialFillEnvironment);
                    EventMetadata errorData = new EventMetadata();
                    errorData.Add("hasVisibleConsoleWindow", hasVisibleConsoleWindow);
                    AddCredentialFillResult(errorData, gitCredentialOutput);

                    if (gitCredentialOutput.Errors.StartsWith("Operation timed out"))
                    {
                        errorMessage = "Credential manager did not respond within " + (timeoutMs / 1000) + " seconds";
                        tracer.RelatedWarning(10113,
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
                activity.RelatedInfo(10114, consoleMetadata, "Credential fill console window visibility");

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
                    this.gitDirPath,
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
                tracer.RelatedEvent(10115,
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

        public void DeleteFromLocalConfig(string settingName)
        {
            // git config operations never need the pre-command hook (no
            // working-tree mutation). Skipping it also keeps mount bootstrap
            // robust against a stale hook config that TryUpdateHooks will
            // repair shortly. See GetFromConfig for the longer rationale.
            this.InvokeGitAgainstDotGitFolder("config --local --unset-all " + settingName, usePreCommandHook: false);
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
            Result result = this.InvokeConfigRead(
                section,
                () => this.InvokeGitAgainstDotGitFolder($"config --get-urlmatch {section} {repositoryUrl}", usePreCommandHook: false));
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
                StringComparer.OrdinalIgnoreCase,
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
                StringComparer.OrdinalIgnoreCase,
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
        /// Reads every value of the keys that match <paramref name="pattern"/>, with includes.
        /// When the working directory does not exist, the read fails if <paramref name="requiresRepository"/>
        /// is true, and otherwise reads only the global and system configuration.
        /// The keys of <paramref name="entries"/> are Git's normalized names, compared ordinally.
        /// </summary>
        internal bool TryGetConfigEntries(
            string pattern,
            bool requiresRepository,
            CancellationToken cancellation,
            out Dictionary<string, List<string>> entries,
            out string error)
        {
            bool useRepository = this.workingDirectoryRoot != null && Directory.Exists(this.workingDirectoryRoot);
            if (!useRepository && requiresRepository)
            {
                entries = null;
                error = MissingWorkingDirectoryError(this.workingDirectoryRoot);
                return false;
            }

            if (useRepository && !Directory.Exists(this.gitDirPath) && !File.Exists(this.gitDirPath))
            {
                entries = null;
                error = "The Git configuration metadata path is unavailable.";
                return false;
            }

            Result result = GitProcessConfigReader.ReadRaw(
                pattern,
                () =>
                {
                    // git config reads no objects, so the read-object hook cannot run. The override
                    // that disables it would appear in the results as a core.virtualizeobjects value.
                    Process process = this.GetGitProcess(
                        "config --includes --null --get-regexp -- " + QuoteGitPath(pattern),
                        useRepository ? this.workingDirectoryRoot : Environment.SystemDirectory,
                        useRepository ? this.gitDirPath : null,
                        useReadObjectHook: true,
                        gitObjectsDirectory: null,
                        usePreCommandHook: false);

                    // libgit2 ignores these variables. Without a repository, an inherited GIT_DIR
                    // would make git.exe read that repository's local configuration.
                    process.StartInfo.Environment.Remove("GIT_COMMON_DIR");
                    if (!useRepository)
                    {
                        process.StartInfo.Environment.Remove("GIT_DIR");
                        process.StartInfo.Environment.Remove("GIT_WORK_TREE");
                    }

                    return process;
                },
                string.Empty,
                cancellation,
                this.tracer);
            return TryParseConfigQuery(result, out entries, out error);
        }

        internal static string MissingWorkingDirectoryError(string workingDirectoryRoot)
        {
            return $"The Git working directory '{workingDirectoryRoot}' does not exist.";
        }

        internal static bool TryParseConfigQuery(Result result, out Dictionary<string, List<string>> entries, out string error)
        {
            entries = null;
            error = null;
            if (result.OutputTruncated || result.ErrorsTruncated)
            {
                error = "Git configuration output exceeded the read limit.";
                return false;
            }

            if (result.ExitCode == 1 && string.IsNullOrEmpty(result.Output) && string.IsNullOrWhiteSpace(result.Errors))
            {
                entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                return true;
            }

            if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Errors))
            {
                error = $"Git configuration query failed with exit code {result.ExitCode}: {result.Errors}";
                return false;
            }

            if (string.IsNullOrEmpty(result.Output) || !result.Output.EndsWith('\0'))
            {
                error = "Git configuration output contains an incomplete entry.";
                return false;
            }

            return TryParseConfigEntries(result, StringComparer.Ordinal, out entries);
        }

        /// <summary>
        /// Reads a boolean with Git within one deadline for all attempts and retry delays.
        /// Returns null for an unset key and reports read errors without choosing a default.
        /// </summary>
        public bool TryGetBoolFromConfig(
            string settingName,
            GitConfigBoolScope scope,
            TimeSpan timeout,
            ITracer tracer,
            out bool? value,
            out string error)
        {
            tracer = tracer ?? NullTracer.Instance;
            bool useRepository = scope == GitConfigBoolScope.Merged && this.workingDirectoryRoot != null;
            if (useRepository && !Directory.Exists(this.workingDirectoryRoot))
            {
                value = null;
                error = $"Cannot read '{settingName}': the enlistment directory is unavailable.";
                tracer.RelatedWarning(11341, error);
                return false;
            }

            return GitProcessConfigReader.TryReadBool(
                settingName,
                scope,
                (arguments, cancellation) => GitProcessConfigReader.ReadRaw(
                    settingName,
                    () => this.GetGitProcess(
                        arguments,
                        Environment.SystemDirectory,
                        useRepository ? this.gitDirPath : null,
                        useReadObjectHook: false,
                        gitObjectsDirectory: null,
                        usePreCommandHook: !useRepository),
                    string.Empty,
                    cancellation,
                    tracer),
                timeout,
                tracer,
                out value,
                out error);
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

        public Result StatusPorcelain()
        {
            string command = "status -uall --porcelain -z";
            return this.InvokeGitInWorkingDirectoryRoot(command, useReadObjectHook: false);
        }

        /// <summary>
        /// Returns staged file changes (index vs HEAD) as null-separated pairs of
        /// status and path: "A\0path1\0M\0path2\0D\0path3\0".
        /// Status codes: A=added, M=modified, D=deleted, R=renamed, C=copied.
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

            return this.InvokeGitInWorkingDirectoryRoot(command, useReadObjectHook: false);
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

        public virtual Process GetGitProcess(string command, string workingDirectory, string dotGitDirectory, bool useReadObjectHook, string gitObjectsDirectory, bool usePreCommandHook, bool mayRequireAuth = false, bool? hasVisibleConsoleWindow = null)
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
            bool mayRequireAuth = false,
            bool? hasVisibleConsoleWindow = null)
        {
            if (failedToSetEncoding && writeStdIn != null)
            {
                return new Result(string.Empty, "Attempting to use to stdin, but the process does not have the right input encodings set.", Result.GenericFailureCode);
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

                        this.executingProcess.BeginOutputReadLine();
                        this.executingProcess.BeginErrorReadLine();

                        if (!this.executingProcess.WaitForExit(timeoutMs))
                        {
                            this.executingProcess.Kill();

                            return new Result(output.ToString(), "Operation timed out: " + errors.ToString(), Result.GenericFailureCode, output.Truncated, errors.Truncated)
                            {
                                CredentialFillEnvironment = credentialFillEnvironment,
                            };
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

        private static string GenerateCredentialVerbCommand(string verb)
        {
            return $"-c {GitConfigSetting.CredentialUseHttpPath}=true credential {verb}";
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
            int timeoutMs = Timeout.Infinite)
        {
            // Each attempt gets only the time that remains of the caller's timeout.
            Stopwatch timer = Stopwatch.StartNew();
            bool firstAttempt = true;
            return GitConfigReadRetry.InvokeResult(
                "credential fill",
                () =>
                {
                    int attemptTimeoutMs = firstAttempt || timeoutMs == Timeout.Infinite
                        ? timeoutMs
                        : (int)Math.Max(0, timeoutMs - timer.ElapsedMilliseconds);
                    firstAttempt = false;
                    return this.InvokeGitAgainstDotGitFolder(
                        command,
                        stdin => stdin.Write(input),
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
            tracer.RelatedWarning(10116, errorData, "Git could not get credentials", Keywords.Network | Keywords.Telemetry);
            TraceCredentialFillErrorOutput(tracer, errors);
        }

        private static void TraceCredentialFillErrorOutput(ITracer tracer, string errors)
        {
            // Git can echo unparseable helper output, including secrets, to stderr. Telemetry events and
            // the error message that is returned to callers carry no stderr; the text stays in the local log.
            tracer.RelatedWarning(10117, "Git credential fill error output: " + errors);
        }

        private static string GetCredentialFillFailureMessage(Result result)
        {
            return "Git credential fill failed with exit code " + result.ExitCode + "; see the log for its error output";
        }

        private static void TraceCredentialFillMissingPassword(ITracer tracer, EventMetadata errorData, Result result)
        {
            AddCredentialFillResult(errorData, result);
            errorData.Add("OutputKeys", GetCredentialOutputKeys(result.Output, result.OutputTruncated));
            tracer.RelatedWarning(10118, errorData, MissingPasswordErrorMessage, Keywords.Network | Keywords.Telemetry);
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
        private static bool TryParseConfigEntries(Result result, StringComparer keyComparer, out Dictionary<string, List<string>> configEntries)
        {
            configEntries = null;
            if (result.ExitCodeIsFailure)
            {
                return false;
            }

            configEntries = new Dictionary<string, List<string>>(keyComparer);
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
            int timeout = -1)
        {
            return this.InvokeGitImpl(
                command,
                workingDirectory: Environment.SystemDirectory,
                dotGitDirectory: null,
                useReadObjectHook: false,
                writeStdIn: writeStdIn,
                parseStdOutLine: parseStdOutLine,
                timeoutMs: timeout);
        }

        /// <summary>
        /// Invokes git.exe from an enlistment's repository root
        /// </summary>
        private Result InvokeGitInWorkingDirectoryRoot(
            string command,
            bool useReadObjectHook,
            Action<StreamWriter> writeStdIn = null,
            Action<string> parseStdOutLine = null)
        {
            return this.InvokeGitImpl(
                command,
                workingDirectory: this.workingDirectoryRoot,
                dotGitDirectory: null,
                useReadObjectHook: useReadObjectHook,
                writeStdIn: writeStdIn,
                parseStdOutLine: parseStdOutLine,
                timeoutMs: -1);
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

            internal Result(string stdout, string stderr, int exitCode, Exception failureException)
                : this(stdout, stderr, exitCode, outputTruncated: false, errorsTruncated: false, failureException)
            {
            }

            public Result(string stdout, string stderr, int exitCode, bool outputTruncated, bool errorsTruncated)
                : this(stdout, stderr, exitCode, outputTruncated, errorsTruncated, failureException: null)
            {
            }

            internal Result(string stdout, string stderr, int exitCode, bool outputTruncated, bool errorsTruncated, Exception failureException)
            {
                this.Output = stdout;
                this.Errors = stderr;
                this.ExitCode = exitCode;
                this.OutputTruncated = outputTruncated;
                this.ErrorsTruncated = errorsTruncated;
                this.FailureException = failureException;
            }

            public string Output { get; }
            public string Errors { get; }
            public int ExitCode { get; }
            internal Exception FailureException { get; }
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
