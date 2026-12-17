using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Tracing;
using System;
using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace GVFS.Mount
{
    public class InProcessMountVerb
    {
        private TextWriter output;

        public InProcessMountVerb()
        {
            this.output = Console.Out;
            this.ReturnCode = ReturnCode.Success;

            this.InitializeDefaultParameterValues();
        }

        public ReturnCode ReturnCode { get; private set; }

        public string Verbosity { get; set; }

        public string KeywordsCsv { get; set; }

        public bool ShowDebugWindow { get; set; }

        public string StartedByService { get; set; }

        public bool StartedByVerb { get; set; }

        public string EnlistmentRootPathParameter { get; set; }

        internal bool RemovedGitConfigParameters { get; set; }

        public static RootCommand BuildRootCommand(bool removedGitConfigParameters = false)
        {
            RootCommand rootCommand = new RootCommand("Starts the background mount process");

            Argument<string> enlistmentRootPathArg = new Argument<string>("enlistment-root-path")
            {
                Arity = ArgumentArity.ExactlyOne
            };
            rootCommand.Add(enlistmentRootPathArg);

            Option<string> verbosityOption = new Option<string>("--verbosity", new[] { "-v" })
            {
                Description = "Sets the verbosity of console logging",
                DefaultValueFactory = (_) => GVFSConstants.VerbParameters.Mount.DefaultVerbosity
            };
            rootCommand.Add(verbosityOption);

            Option<string> keywordsOption = new Option<string>("--keywords", new[] { "-k" })
            {
                Description = "A CSV list of logging filter keywords",
                DefaultValueFactory = (_) => GVFSConstants.VerbParameters.Mount.DefaultKeywords
            };
            rootCommand.Add(keywordsOption);

            Option<bool> debugWindowOption = new Option<bool>("--debug-window", new[] { "-d" }) { Description = "Show the debug window" };
            rootCommand.Add(debugWindowOption);

            Option<string> startedByServiceOption = new Option<string>("--StartedByService", new[] { "-s" })
            {
                Description = "Service initiated mount.",
                DefaultValueFactory = (_) => "false"
            };
            rootCommand.Add(startedByServiceOption);

            Option<bool> startedByVerbOption = new Option<bool>("--StartedByVerb", new[] { "-b" }) { Description = "Verb initiated mount." };
            rootCommand.Add(startedByVerbOption);

            rootCommand.SetAction((ParseResult result) =>
            {
                InProcessMountVerb verb = new InProcessMountVerb();
                verb.EnlistmentRootPathParameter = result.GetValue(enlistmentRootPathArg);
                verb.Verbosity = result.GetValue(verbosityOption) ?? "";
                verb.KeywordsCsv = result.GetValue(keywordsOption) ?? "";
                verb.ShowDebugWindow = result.GetValue(debugWindowOption);
                verb.StartedByService = result.GetValue(startedByServiceOption) ?? "false";
                verb.StartedByVerb = result.GetValue(startedByVerbOption);
                verb.RemovedGitConfigParameters = removedGitConfigParameters;

                // Invoke() converts an unhandled action exception to exit code 1.
                // Preserve the GenericError code set by ReportErrorAndExit.
                try
                {
                    verb.Execute();
                    return (int)ReturnCode.Success;
                }
                catch (MountAbortedException e)
                {
                    return (int)e.Verb.ReturnCode;
                }
            });

            return rootCommand;
        }

        public void InitializeDefaultParameterValues()
        {
            this.Verbosity = GVFSConstants.VerbParameters.Mount.DefaultVerbosity;
            this.KeywordsCsv = GVFSConstants.VerbParameters.Mount.DefaultKeywords;
        }

        public void Execute()
        {
            if (this.StartedByVerb)
            {
                // If this process was started by a verb it means that StartBackgroundVFS4GProcess was used
                // and we should be running in the background.  PrepareProcessToRunInBackground will perform
                // any platform specific preparation required to run as a background process.
                GVFSPlatform.Instance.PrepareProcessToRunInBackground();
            }

            GVFSEnlistment enlistment = this.CreateEnlistment(this.EnlistmentRootPathParameter);

            EventLevel verbosity;
            Keywords keywords;
            this.ParseEnumArgs(out verbosity, out keywords);

            // Create the IDs before the tracer, so every event of this mount carries them.
            // A worktree mount reads the primary enlistment ID once and uses it everywhere.
            string mountId = Guid.NewGuid().ToString("N");
            string primaryEnlistmentId = null;
            string primaryEnlistmentIdError = null;
            string enlistmentId;
            if (enlistment.IsWorktree)
            {
                enlistment.TryGetPrimaryEnlistmentId(out primaryEnlistmentId, out primaryEnlistmentIdError);
                enlistmentId = enlistment.GetWorktreeEnlistmentId(primaryEnlistmentId);
            }
            else
            {
                enlistmentId = enlistment.GetEnlistmentId();
            }

            (JsonTracer tracer, MountProcessResources mountResources) = this.CreateTracer(enlistment, enlistmentId, mountId, verbosity, keywords);
            if (primaryEnlistmentIdError != null)
            {
                tracer.RelatedWarning(10417,
                    new EventMetadata { { "Error", primaryEnlistmentIdError } },
                    "Could not read the primary enlistment ID",
                    Keywords.Telemetry);
            }

            if (this.RemovedGitConfigParameters)
            {
                // The value can contain credentials, so the event records only the removal.
                tracer.RelatedEvent(11431,
                    EventLevel.Informational,
                    "RemovedInheritedGitConfigParameters",
                    null,
                    Keywords.Telemetry);
            }

            // Everything below this point has a live tracer (and therefore a log
            // file on disk), so wrap it in a catch-all: any exception that isn't
            // already a MountAbortedException (e.g. a transient failure reading
            // git config from CacheServerResolver.GetCacheServerFromConfig) must
            // still be traced and reported instead of escaping silently and
            // leaving behind an empty log with no explanation.
            try
            {
                CacheServerInfo cacheServer = CacheServerResolver.GetCacheServerFromConfig(enlistment, tracer);

                tracer.WriteStartEvent(
                    enlistment.WorkingDirectoryRoot,
                    enlistment.RepoUrl,
                    cacheServer.Url,
                    new EventMetadata
                    {
                        { "IsElevated", GVFSPlatform.Instance.IsElevated() },
                        { nameof(this.EnlistmentRootPathParameter), this.EnlistmentRootPathParameter },
                        { nameof(this.StartedByService), this.StartedByService },
                        { nameof(this.StartedByVerb), this.StartedByVerb },
                    });

                AppDomain.CurrentDomain.UnhandledException += (object sender, UnhandledExceptionEventArgs e) =>
                {
                    this.UnhandledGVFSExceptionHandler(tracer, sender, e);
                };

                using GitConfigOptionsProvider optionsProvider = new GitConfigOptionsProvider(tracer, enlistment);
                tracer.SetLogRotationOptions(optionsProvider.GetLogRotationOptions());

                InProcessMount mountHelper = new InProcessMount(tracer, mountResources, enlistment, mountId, primaryEnlistmentId, cacheServer, optionsProvider, this.ShowDebugWindow);

                try
                {
                    mountHelper.Mount(verbosity, keywords);
                }
                catch (Exception ex)
                {
                    this.ReportErrorAndExit(tracer, "Failed to mount: {0}", ex.Message);
                }
            }
            catch (MountAbortedException)
            {
                throw;
            }
            catch (Exception ex)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Exception", ex.ToString());
                tracer.RelatedError(10419, metadata, "Mount failed unexpectedly");
                this.ReportErrorAndExit("Mount failed unexpectedly: {0}", ex.Message);
            }
        }

        internal static (JsonTracer Tracer, MountProcessResources Resources) CreateTracer(string enlistmentId, string mountId, bool disableTelemetry = false)
        {
            JsonTracer tracer = new JsonTracer(10421, GVFSConstants.GVFSEtwProviderName, "GVFSMount", enlistmentId, mountId, disableTelemetry);
            MountProcessResources resources = new MountProcessResources(tracer);
            // Environment.Exit bypasses tracer disposal. Do not use Dispose here:
            // its pipe drain can wait indefinitely if the collector stops reading.
            AppDomain.CurrentDomain.ProcessExit += (sender, args) =>
            {
                Stopwatch elapsed = Stopwatch.StartNew();
                TimeSpan budget = TimeSpan.FromSeconds(2);
                tracer.TryFlushTelemetry(budget);
                if (!resources.WaitForTeardown(GetRemainingExitBudget(budget, elapsed)))
                {
                    tracer.RelatedWarning(11201, "Mount teardown timed out. Process exit will close any remaining mount resources.");
                    return;
                }
                TimeSpan remaining = GetRemainingExitBudget(budget, elapsed);
                if (remaining > TimeSpan.Zero)
                {
                    tracer.TryFlushTelemetry(remaining);
                }
            };
            return (tracer, resources);
        }

        private static TimeSpan GetRemainingExitBudget(TimeSpan budget, Stopwatch elapsed)
        {
            TimeSpan remaining = budget - elapsed.Elapsed;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        private void UnhandledGVFSExceptionHandler(ITracer tracer, object sender, UnhandledExceptionEventArgs e)
        {
            Exception exception = e.ExceptionObject as Exception;

            EventMetadata metadata = new EventMetadata();
            metadata.Add("Exception", exception.ToString());
            metadata.Add("IsTerminating", e.IsTerminating);
            tracer.RelatedError(10420, metadata, "UnhandledGVFSExceptionHandler caught unhandled exception");
        }

        private (JsonTracer Tracer, MountProcessResources Resources) CreateTracer(GVFSEnlistment enlistment, string enlistmentId, string mountId, EventLevel verbosity, Keywords keywords)
        {
            (JsonTracer tracer, MountProcessResources resources) = CreateTracer(enlistmentId, mountId);
            tracer.AddLogFileEventListener(
                GVFSEnlistment.GetNewGVFSLogFileName(enlistment.GVFSLogsRoot, GVFSConstants.LogFileTypes.MountProcess),
                verbosity,
                keywords);
            if (this.ShowDebugWindow)
            {
                tracer.AddDiagnosticConsoleEventListener(verbosity, keywords);
            }

            return (tracer, resources);
        }

        private void ParseEnumArgs(out EventLevel verbosity, out Keywords keywords)
        {
            if (!Enum.TryParse(this.KeywordsCsv, out keywords))
            {
                this.ReportErrorAndExit("Error: Invalid logging filter keywords: " + this.KeywordsCsv);
            }

            if (!Enum.TryParse(this.Verbosity, out verbosity))
            {
                this.ReportErrorAndExit("Error: Invalid logging verbosity: " + this.Verbosity);
            }
        }

        private GVFSEnlistment CreateEnlistment(string enlistmentRootPath)
        {
            string gitBinPath = GVFSPlatform.Instance.GitInstallation.GetInstalledGitBinPath();
            if (string.IsNullOrWhiteSpace(gitBinPath))
            {
                this.ReportErrorAndExit("Error: " + GVFSConstants.GitIsNotInstalledError);
            }

            GVFSEnlistment enlistment = null;
            try
            {
                enlistment = GVFSEnlistment.CreateFromDirectory(enlistmentRootPath, gitBinPath, authentication: null);
            }
            catch (InvalidRepoException e)
            {
                this.ReportErrorAndExit(
                    "Error: '{0}' is not a valid GVFS enlistment. {1}",
                    enlistmentRootPath,
                    e.Message);
            }

            return enlistment;
        }

        private void ReportErrorAndExit(string error, params object[] args)
        {
            this.ReportErrorAndExit(null, error, args);
        }

        private void ReportErrorAndExit(ITracer tracer, string error, params object[] args)
        {
            if (tracer != null)
            {
                tracer.RelatedError(10422, error, args);
            }

            if (error != null)
            {
                this.output.WriteLine(error, args);
            }

            if (this.ShowDebugWindow)
            {
                Console.WriteLine("\nPress Enter to Exit");
                Console.ReadLine();
            }

            this.ReturnCode = ReturnCode.GenericError;
            throw new MountAbortedException(this);
        }
    }
}
