using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Hooks.HooksPlatform;
using GVFS.Platform.Windows;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace GVFS.Hooks
{
    public partial class Program
    {
        private const string PreCommandHook = "pre-command";
        private const string PostCommandHook = "post-command";

        private const int InvalidProcessId = -1;

        private const int PostCommandSpinnerDelayMs = 500;

        private static string enlistmentRoot;
        private static string enlistmentPipename;
        private static string normalizedCurrentDirectory;
        private static GVFSEnlistment.WorktreeInfo currentWorktreeInfo;
        private static Random random = new Random();

        private delegate void LockRequestDelegate(bool unattended, string[] args, int pid, NamedPipeClient pipeClient);

        public static void Main(string[] args)
        {
            try
            {
                if (args.Length < 2)
                {
                    ExitWithError("Usage: gvfs.hooks.exe --git-pid=<pid> <hook> <git verb> [<other arguments>]");
                }

                bool unattended = GVFSEnlistment.IsUnattended(tracer: null);

                string errorMessage;
                if (!GVFSHooksPlatform.TryGetNormalizedPath(Environment.CurrentDirectory, out normalizedCurrentDirectory, out errorMessage))
                {
                    ExitWithError($"Failed to determine final path for current directory {Environment.CurrentDirectory}. Error: {errorMessage}");
                }

                if (!GVFSHooksPlatform.TryGetGVFSEnlistmentRoot(Environment.CurrentDirectory, out enlistmentRoot, out errorMessage))
                {
                    // .gvfs walk-up failed — this may be a worktree placed
                    // outside the primary enlistment tree. Try resolving
                    // the enlistment root through the worktree chain.
                    GVFSEnlistment.WorktreeInfo wtInfo = GVFSEnlistment.TryGetWorktreeInfo(normalizedCurrentDirectory);
                    if (wtInfo != null)
                    {
                        enlistmentRoot = wtInfo.GetEnlistmentRoot();
                    }

                    if (enlistmentRoot == null ||
                        !Directory.Exists(Path.Combine(enlistmentRoot, WindowsPlatform.DotGVFSRoot)))
                    {
                        // Not in a GVFS repo or worktree. Nothing to hook.
                        Environment.Exit(0);
                    }
                }

                enlistmentPipename = GVFSHooksPlatform.GetNamedPipeName(enlistmentRoot);

                // If running inside a worktree, append a worktree-specific
                // suffix to the pipe name so hooks communicate with the
                // correct GVFS mount instance.
                currentWorktreeInfo = GVFSEnlistment.TryGetWorktreeInfo(normalizedCurrentDirectory);
                string worktreeSuffix = currentWorktreeInfo?.PipeSuffix;
                if (worktreeSuffix != null)
                {
                    enlistmentPipename += worktreeSuffix;
                }

                switch (GetHookType(args))
                {
                    case PreCommandHook:
                        CheckForLegalCommands(args);
                        RunLockRequest(args, unattended, AcquireGVFSLockForProcess);
                        RunPreCommands(args);
                        break;

                    case PostCommandHook:
                        // Do not release the lock if this request was only run to see if it could acquire the GVFSLock,
                        // but did not actually acquire it.
                        if (!CheckGVFSLockAvailabilityOnly(args))
                        {
                            RunLockRequest(args, unattended, ReleaseGVFSLock);
                        }

                        RunPostCommands(args);
                        break;

                    default:
                        ExitWithError("Unrecognized hook: " + string.Join(" ", args));
                        break;
                }
            }
            catch (Exception ex)
            {
                ExitWithError("Unexpected exception: " + ex.ToString());
            }
        }

        private static void RunPreCommands(string[] args)
        {
            string command = GetGitCommand(args);
            switch (command)
            {
                case "fetch":
                case "pull":
                    ProcessHelper.Run("gvfs", "prefetch --commits", redirectOutput: false);
                    break;
                case "status":
                    /* If status is being run to serialize for caching, or if --porcelain is specified, skip the health display */
                    if (!ArgsBlockHydrationStatus(args)
                        && ConfigurationAllowsHydrationStatus(args))
                    {
                        TryDisplayCachedHydrationStatus();
                    }
                    break;
                case "worktree":
                    RunWorktreePreCommand(args);
                    break;
            }

            ConeCommandKind kind = ConeCommandClassifier.Classify(command, args, IsSparseIndexConeManaged);

            // The mount wrote the mismatch file, if any, before it answered the lock request.
            string[] mismatch = ReadSparseIndexMismatch();
            if (mismatch != null)
            {
                string[] message = SparseIndexMismatchHook.GetMessage(command, args, mismatch, out bool stop);
                if (stop)
                {
                    ExitWithError(message);
                }

                foreach (string line in message)
                {
                    Console.Error.WriteLine(line);
                }
            }

            ConeRequestFailure failure = PreCommandConeRequests.Send(
                kind,
                IsConeChangePending,
                () => TrySendConeWiden(args),
                () => SendPrepareForUnstageMessage(command, args),
                () => TryApplyPendingConeChange(args),
                MayManageSparseIndexCone);

            if (failure == null)
            {
                return;
            }

            if (kind == ConeCommandKind.Other)
            {
                Console.Error.WriteLine(failure.GetStaleIndexWarning());
                return;
            }

            WaitForAbandonedConeRequests();
            if (kind == ConeCommandKind.Unstage)
            {
                ExitWithError(
                    "VFS for Git could not add the staged files to the sparse-index cone (" + failure + ").",
                    "Without them in the cone, Git would not show the changes that this command unstages.",
                    "",
                    "Run the command again. If it fails again, run 'gvfs unmount' and 'gvfs mount', and then run it again.");
            }
            else
            {
                ExitWithError(failure.GetIndexWriteStoppedMessage());
            }
        }

        private static bool ArgsBlockHydrationStatus(string[] args)
        {
            return args.Any(arg =>
                arg.StartsWith("--serialize", StringComparison.OrdinalIgnoreCase)
                || arg.StartsWith("--porcelain", StringComparison.OrdinalIgnoreCase)
                || arg.Equals("--short", StringComparison.OrdinalIgnoreCase)
                || HasShortFlag(arg, "s"));
        }

        private static void RunPostCommands(string[] args)
        {
            string command = GetGitCommand(args);
            switch (command)
            {
                case "worktree":
                    RunWorktreePostCommand(args);
                    break;
            }

            TrySendConeNarrow(args);
        }

        private static string ResolvePath(string path)
        {
            return Path.GetFullPath(
                Path.IsPathRooted(path)
                    ? path
                    : Path.Combine(normalizedCurrentDirectory, path));
        }

        private static bool HasShortFlag(string arg, string flag)
        {
            return arg.StartsWith("-") && !arg.StartsWith("--") && arg.Substring(1).Contains(flag);
        }

        private static bool ConfigurationAllowsHydrationStatus(string[] args)
        {
            // See ConfigReadMaxAttempts for why the retry budget is small here.
            return LibGit2Repo.GetConfigBoolOrDefault(
                NullTracer.Instance,
                normalizedCurrentDirectory,
                GVFSConstants.GitConfig.ShowHydrationStatus,
                GVFSConstants.GitConfig.ShowHydrationStatusDefault,
                (string key, out bool? value, out string error) => TryReadBoolConfigWithGit(args, key, out value, out error),
                ConfigReadMaxAttempts);
        }

        private static bool TryReadBoolConfigWithGit(string[] args, string key, out bool? value, out string error)
        {
            if (!TryGetParentPid(args, out int parentPid))
            {
                value = null;
                error = "Git did not supply the process Id.";
                return false;
            }

            ProcessResult result = ReadGitConfig(parentPid, key, gitPath => GitCommandResolver.CreateConfigBoolQuery(gitPath, key));
            return LibGit2Repo.TryParseConfigBoolOutput(key, result.ExitCode, result.Output, result.Errors, out value, out error);
        }

        /// <summary>
        /// Query the mount process for the cached hydration summary via named pipe.
        /// The entire operation (connect + send + receive + parse) is bounded to
        /// 100ms via Task.Wait. Exits silently on any failure — this must never block git status.
        /// </summary>
        private static void TryDisplayCachedHydrationStatus()
        {
            const int HydrationStatusTimeoutMs = 100;
            const int ConnectTimeoutMs = 50;

            try
            {
                Task<string> task = Task.Run(() =>
                {
                    using (NamedPipeClient pipeClient = new NamedPipeClient(enlistmentPipename))
                    {
                        if (!pipeClient.Connect(timeoutMilliseconds: ConnectTimeoutMs))
                        {
                            return null;
                        }

                        pipeClient.SendRequest(new NamedPipeMessages.Message(NamedPipeMessages.HydrationStatus.Request, null));
                        NamedPipeMessages.Message response = pipeClient.ReadResponse();

                        if (response.Header == NamedPipeMessages.HydrationStatus.SuccessResult
                            && NamedPipeMessages.HydrationStatus.Response.TryParse(response.Body, out NamedPipeMessages.HydrationStatus.Response status))
                        {
                            return status.ToDisplayMessage();
                        }

                        return null;
                    }
                });

                // Hard outer timeout — if the task hasn't completed (e.g., ReadResponse
                // blocked on a stalled mount process), we abandon it. The orphaned thread
                // is cleaned up when the hook process exits immediately after.
                if (task.Wait(HydrationStatusTimeoutMs) && task.Status == TaskStatus.RanToCompletion && task.Result != null)
                {
                    Console.WriteLine(task.Result);
                }
            }
            catch (Exception)
            {
                // Silently ignore — never block git status for hydration display
            }
        }

        private static void ExitWithError(params string[] messages)
        {
            foreach (string message in messages)
            {
                Console.WriteLine(message);
            }

            Environment.Exit(1);
        }

        private static void CheckForLegalCommands(string[] args)
        {
            string command = GetGitCommand(args);
            switch (command)
            {
                case "gui":
                    ExitWithError(GVFSHooksPlatform.GetGitGuiBlockedMessage());
                    break;

                case SparseCheckoutCommandGuard.SparseCheckoutCommand:
                    string[] stopMessage = SparseCheckoutCommandGuard.GetStopMessage(args, ReadSparseIndexRecord, ReadAutoSparseIndexFlag, linkedWorktree: currentWorktreeInfo != null);
                    if (stopMessage != null)
                    {
                        ExitWithError(stopMessage);
                    }

                    break;
            }
        }

        private static void RunLockRequest(string[] args, bool unattended, LockRequestDelegate requestToRun)
        {
            try
            {
                Lazy<int> parentPid = new Lazy<int>(() => GetParentPid(args));
                bool checkOwnership = GetHookType(args) == PostCommandHook &&
                    args[1].StartsWith("git-", StringComparison.Ordinal);
                bool shouldLock;
                if (checkOwnership)
                {
                    shouldLock = true;
                }
                else if (!TryShouldLock(
                    args,
                    () => ReadGitAliasKeys(parentPid.Value),
                    Environment.GetEnvironmentVariable("PATH"),
                    GitCommandResolver.GetFileAttributes,
                    out shouldLock,
                    out string resolveError))
                {
                    ExitWithError(
                        resolveError,
                        $"GVFS cannot tell if 'git {args[1].Substring("git-".Length)}' runs an alias or a program, so it stopped the command.",
                        "Run the command again. If this error continues, correct the problem that the first line describes.");
                }

                if (shouldLock)
                {
                    using (NamedPipeClient pipeClient = new NamedPipeClient(enlistmentPipename))
                    {
                        if (!pipeClient.Connect())
                        {
                            if (checkOwnership)
                            {
                                // Locks exist only in the mount process, so there is nothing to release.
                                return;
                            }

                            ExitWithError("The repo does not appear to be mounted. Use 'gvfs status' to check.");
                        }

                        int pid = parentPid.Value;
                        if (pid == Program.InvalidProcessId ||
                            !GVFSHooksPlatform.IsProcessActive(pid))
                        {
                            ExitWithError("GVFS.Hooks: Unable to find parent git.exe process " + "(PID: " + pid + ").");
                        }

                        if (checkOwnership)
                        {
                            // Executable and alias config can change after acquisition.
                            if (!GitCommandLock.TryCheckOwnership(
                                pid,
                                GVFSHooksPlatform.IsElevated(),
                                GenerateFullCommand(args),
                                request =>
                                {
                                    pipeClient.SendRequest(request);
                                    return pipeClient.ReadResponse();
                                },
                                out bool ownsLock,
                                out string error))
                            {
                                ExitWithError(error);
                            }

                            if (!ownsLock)
                            {
                                return;
                            }
                        }

                        requestToRun(unattended, args, pid, pipeClient);
                    }
                }
            }
            catch (Exception exc)
            {
                ExitWithError(
                    "Unable to initialize Git command.",
                    "Ensure that GVFS is running.",
                    exc.ToString());
            }
        }

        private static string GenerateFullCommand(string[] args)
        {
            return "git " + string.Join(" ", args.Skip(1).Where(arg => !arg.StartsWith(GitPidArg)));
        }

        private static int GetParentPid(string[] args)
        {
            if (TryGetParentPid(args, out int pid))
            {
                return pid;
            }

            ExitWithError(
                "Git did not supply the process Id.",
                "Ensure you are using the correct version of the git client.");

            return Program.InvalidProcessId;
        }

        private static bool TryGetParentPid(string[] args, out int pid)
        {
            pid = Program.InvalidProcessId;
            string pidArg = args.SingleOrDefault(x => x.StartsWith(GitPidArg));
            return !string.IsNullOrEmpty(pidArg) && int.TryParse(pidArg.Remove(0, GitPidArg.Length), out pid);
        }

        private static void AcquireGVFSLockForProcess(bool unattended, string[] args, int pid, NamedPipeClient pipeClient)
        {
            string result;
            bool checkGvfsLockAvailabilityOnly = CheckGVFSLockAvailabilityOnly(args);
            string fullCommand = GenerateFullCommand(args);
            string gitCommandSessionId = GetGitCommandSessionId();

            if (!GVFSLock.TryAcquireGVFSLockForProcess(
                    unattended,
                    pipeClient,
                    fullCommand,
                    pid,
                    GVFSHooksPlatform.IsElevated(),
                    isConsoleOutputRedirectedToFile: Console.IsOutputRedirected,
                    checkAvailabilityOnly: checkGvfsLockAvailabilityOnly,
                    gvfsEnlistmentRoot: null,
                    gitCommandSessionId: gitCommandSessionId,
                    result: out result))
            {
                ExitWithError(result);
            }

            commandHoldsGVFSLock = !checkGvfsLockAvailabilityOnly;
        }

        private static void ReleaseGVFSLock(bool unattended, string[] args, int pid, NamedPipeClient pipeClient)
        {
            string fullCommand = GenerateFullCommand(args);

            GVFSLock.ReleaseGVFSLock(
                unattended,
                pipeClient,
                fullCommand,
                pid,
                GVFSHooksPlatform.IsElevated(),
                Console.IsOutputRedirected,
                response =>
                {
                    if (response == null || response.ResponseData == null)
                    {
                        Console.WriteLine("\nError communicating with GVFS: Run 'gvfs status' to check the status of your repo");
                    }
                    else if (response.ResponseData.HasFailures)
                    {
                        if (response.ResponseData.FailureCountExceedsMaxFileNames)
                        {
                            Console.WriteLine(
                                "\nGVFS failed to update {0} files, run 'git status' to check the status of files in the repo",
                                response.ResponseData.FailedToDeleteCount + response.ResponseData.FailedToUpdateCount);
                        }
                        else
                        {
                            string deleteFailuresMessage = BuildUpdatePlaceholderFailureMessage(response.ResponseData.FailedToDeleteFileList, "delete", "git clean -f ");
                            if (deleteFailuresMessage.Length > 0)
                            {
                                Console.WriteLine(deleteFailuresMessage);
                            }

                            string updateFailuresMessage = BuildUpdatePlaceholderFailureMessage(response.ResponseData.FailedToUpdateFileList, "update", "git checkout -- ");
                            if (updateFailuresMessage.Length > 0)
                            {
                                Console.WriteLine(updateFailuresMessage);
                            }
                        }
                    }
                },
                gvfsEnlistmentRoot: null,
                waitingMessage: "Waiting for GVFS to parse index and update placeholder files",
                spinnerDelay: PostCommandSpinnerDelayMs);
        }

        private static bool CheckGVFSLockAvailabilityOnly(string[] args)
        {
            try
            {
                return GitCommandLock.IsAvailabilityOnly(args, Environment.GetEnvironmentVariable);
            }
            catch (Exception e)
            {
                ExitWithError("Failed to determine if GVFS should aquire GVFS lock: " + e.ToString());
            }

            return false;
        }

        private static string BuildUpdatePlaceholderFailureMessage(List<string> fileList, string failedOperation, string recoveryCommand)
        {
            if (fileList == null || fileList.Count == 0)
            {
                return string.Empty;
            }

            fileList.Sort(StringComparer.OrdinalIgnoreCase);
            string message = "\nGVFS was unable to " + failedOperation + " the following files. To recover, close all handles to the files and run these commands:";
            message += string.Concat(fileList.Select(x => "\n    " + recoveryCommand + x));
            return message;
        }

        private static string GetHookType(string[] args)
        {
            return args[0].ToLowerInvariant();
        }

        private static ProcessResult ReadGitAliasKeys(int parentPid)
        {
            return ReadGitConfig(parentPid, "alias keys", GitCommandResolver.CreateAliasKeyQuery);
        }

        /// <summary>
        /// Runs a git config query with the parent Git executable, so that the query reads the same
        /// config as the command that runs this hook.
        /// </summary>
        private static ProcessResult ReadGitConfig(int parentPid, string name, Func<string, ProcessStartInfo> createQuery)
        {
            string gitPath = GitCommandResolver.GetProcessPath(parentPid);
            return GitConfigReadRetry.InvokeResult(
                name,
                () => ProcessHelper.Run(createQuery(gitPath)),
                (ProcessResult result) =>
                    GitConfigReadRetry.IsTransientFileAccessError(result.Errors, lineMustContain: GitCommandResolver.UnableToAccess),
                NullTracer.Instance,
                GitConfigReadRetry.Delay,
                ConfigReadMaxAttempts);
        }

        /// <summary>
        /// Extracts the git exit code from hook args. Git appends --exit_code=N
        /// to post-command hook arguments. Returns null if the argument is
        /// missing or unparseable — callers decide what "no exit code" means
        /// for their use case.
        /// </summary>
        private static int? GetHookExitCode(string[] args)
        {
            for (int i = args.Length - 1; i >= 0; i--)
            {
                if (args[i].StartsWith("--exit_code="))
                {
                    if (int.TryParse(args[i].Substring("--exit_code=".Length), out int code))
                    {
                        return code;
                    }
                }
            }

            return null;
        }

        private static string GetGitCommandSessionId()
        {
            try
            {
                return Environment.GetEnvironmentVariable("GIT_TR2_PARENT_SID", EnvironmentVariableTarget.Process) ?? string.Empty;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static bool IsUpgradeMessageDeterministic()
        {
            try
            {
                return Environment.GetEnvironmentVariable("GVFS_UPGRADE_DETERMINISTIC", EnvironmentVariableTarget.Process) != null;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
