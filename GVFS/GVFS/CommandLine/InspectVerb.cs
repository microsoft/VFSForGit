using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Virtualization.Projection;
using System;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Text;

namespace GVFS.CommandLine
{
    public class InspectVerb : GVFSVerb.ForExistingEnlistment
    {
        private FileSystemPathInspection initialFileSystem;
        private DateTime startedUtc;
        private PathInspection currentReport;
        private string canonicalTarget;

        public InspectVerb()
            : base(validateOrigin: false)
        {
        }

        public string TargetPath { get; set; }
        public bool Json { get; set; }
        public string OutputDirectory { get; set; }

        protected override string VerbName => "inspect";

        protected override void PreCreateEnlistment()
        {
            string fullPath = this.TargetPath;
            this.startedUtc = DateTime.UtcNow;
            this.initialFileSystem = GVFSPlatform.Instance.InspectFileSystemPath(fullPath, System.IO.Path.GetPathRoot(fullPath));
            this.canonicalTarget = InspectionPaths.GetCanonicalTarget(this.initialFileSystem, fullPath);
            string directory = InspectionPaths.GetDiscoveryDirectory(this.initialFileSystem);
            if (directory == null)
            {
                throw new IOException("No physical ancestor directory is available for enlistment discovery. " +
                    (this.initialFileSystem.Error ?? this.initialFileSystem.StatusDetail));
            }

            this.EnlistmentRootPathParameter = directory;
        }

        public static Command CreateCommand()
        {
            Command inspect = new Command("inspect", "Inspect GVFS state without recovery operations");
            Command path = new Command("path", "Inspect a file or directory across filesystem, index, projection, and GVFS databases");
            Argument<string> target = new Argument<string>("path") { Description = "An absolute path or a path relative to the current directory" };
            // Bare --json must stay on schema version 1, even after newer schemas exist, so existing scripts remain compatible.
            Option<bool> json = new Option<bool>("--json") { Description = "Write the structured report to standard output" };
            Option<string> output = new Option<string>("--output") { Description = "Save evidence in a new directory outside the working tree" };
            path.Add(target);
            path.Add(json);
            path.Add(output);
            path.SetAction(parse =>
            {
                InspectVerb verb = new InspectVerb
                {
                    TargetPath = parse.GetValue(target),
                    Json = parse.GetValue(json),
                    OutputDirectory = parse.GetValue(output),
                };
                Environment.Exit(verb.Run(Console.Out, Console.Error));
            });
            inspect.Add(path);
            return inspect;
        }

        internal int Run(TextWriter output, TextWriter errors)
        {
            int exitCode = (int)ReturnCode.GenericError;
            try
            {
                exitCode = this.RunWithEvidence(output, errors);
                return exitCode;
            }
            finally
            {
                if (this.currentReport != null)
                {
                    this.RecordTelemetry(this.currentReport, exitCode, errors);
                }
            }
        }

        internal void RecordTelemetry(PathInspection report, int exitCode, TextWriter errors)
        {
            try
            {
                using (JsonTracer tracer = new JsonTracer(11430, GVFSConstants.GVFSEtwProviderName, "PathInspection", disableTelemetry: true))
                {
                    TelemetryDaemonEventListener listener = this.CreateTelemetryListener(tracer);
                    if (listener == null) { return; }
                    tracer.AddEventListener(listener);
                    tracer.Stop(PathInspectionTelemetry.CreateMetadata(report, exitCode));
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException ||
                exception is System.ComponentModel.Win32Exception)
            {
                errors.WriteLine("Path inspection telemetry failed: " + exception.GetType().Name +
                    " (0x" + exception.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + ").");
            }
        }

        internal virtual TelemetryDaemonEventListener CreateTelemetryListener(JsonTracer tracer)
        {
            string gitBinRoot = GVFSPlatform.Instance.GitInstallation.GetInstalledGitBinPath();
            return string.IsNullOrEmpty(gitBinRoot) ? null : TelemetryDaemonEventListener.CreateIfEnabled(
                gitBinRoot, GVFSConstants.GVFSEtwProviderName, enlistmentId: null, mountId: null, eventSink: tracer,
                writeTimeout: TimeSpan.FromMilliseconds(500));
        }

        private int RunWithEvidence(TextWriter output, TextWriter errors)
        {
            using (StringWriter captured = new StringWriter())
            {
                this.Output = captured;
                string failure;
                string details = null;
                int exitCode;
                try
                {
                    this.TargetPath = InspectionPaths.NormalizeTarget(System.IO.Path.GetFullPath(this.TargetPath));
                    this.EnlistmentRootPathParameter = this.TargetPath;
                    this.Execute();
                    output.Write(captured.ToString());
                    return (int)this.ReturnCode;
                }
                catch (VerbAbortedException)
                {
                    failure = captured.ToString().Trim();
                    exitCode = (int)this.ReturnCode;
                }
                catch (Exception exception) when (InspectionPaths.IsExpectedReadException(exception) || exception is ArgumentException ||
                    exception is NotSupportedException)
                {
                    failure = exception.Message;
                    details = exception.ToString();
                    exitCode = (int)ReturnCode.GenericError;
                }

                errors.WriteLine("Path inspection failed: " + DisplayString.Escape(failure));
                if (this.initialFileSystem != null)
                {
                    PathInspection evidence = this.currentReport ?? new PathInspection
                    {
                        Path = this.TargetPath,
                        StartedUtc = this.startedUtc,
                        CompletedUtc = DateTime.UtcNow,
                        FileSystem = this.initialFileSystem,
                        CommandError = failure,
                    };
                    evidence.CommandError = failure;
                    evidence.State = "Failed";
                    evidence.DiagnosticDetails = details;
                    evidence.CompletedUtc = DateTime.UtcNow;
                    this.currentReport = evidence;
                    output.WriteLine(GVFSJsonOptions.Serialize(evidence));
                }

                return exitCode;
            }
        }

        protected override void Execute(GVFSEnlistment enlistment)
        {
            string fullPath = this.canonicalTarget;
            string relativePath = InspectionPaths.RelativeToWorkingTree(fullPath, enlistment.WorkingDirectoryRoot);
            string output = null;
            IDisposable reservation = null;
            try
            {
                if (this.OutputDirectory != null)
                {
                    output = InspectionPaths.NormalizeTarget(System.IO.Path.GetFullPath(this.OutputDirectory));
                    string tree = enlistment.WorkingDirectoryRoot.TrimEnd(System.IO.Path.DirectorySeparatorChar);
                    if (output.Equals(tree, GVFSPlatform.Instance.Constants.PathComparison) ||
                        output.StartsWith(tree + System.IO.Path.DirectorySeparatorChar, GVFSPlatform.Instance.Constants.PathComparison))
                    {
                        throw new ArgumentException("The output directory must be outside the working tree.");
                    }

                    FileSystemPathInspection outputState = GVFSPlatform.Instance.InspectFileSystemPath(output, System.IO.Path.GetPathRoot(output));
                    if (outputState.Entries.Any(entry => entry.IsTarget && entry.Presence == FileSystemPathEntry.PresencePresent))
                    {
                        throw new IOException("The output directory already exists: " + output);
                    }

                    if (outputState.Status != FileSystemPathInspection.StatusComplete || outputState.Error != null ||
                        outputState.Entries.Any(entry => entry.Presence == FileSystemPathEntry.PresenceFailed ||
                            (entry.Presence == FileSystemPathEntry.PresencePresent && entry.ReparseTagValue != 0)))
                    {
                        throw new IOException("The output directory has a reparse or unreadable ancestor. Choose a plain local directory.");
                    }

                    reservation = GVFSPlatform.Instance.CreateNewInspectionDirectory(output, enlistment.WorkingDirectoryRoot);
                }

                PathInspection report = new PathInspection
                {
                    Path = fullPath,
                    RelativePath = relativePath,
                    WorkingTree = enlistment.WorkingDirectoryRoot,
                    StartedUtc = this.startedUtc,
                };
                this.currentReport = report;
                report.FileSystem = this.initialFileSystem;
                this.SaveReport(report, output, initialSnapshot: true);
                report.Index = GitIndexProjection.InspectIndex(enlistment.GitIndexPath, relativePath);
                report.PlaceholderDatabase = PathInspectionReader.ReadPlaceholders(enlistment.DotGVFSRoot, relativePath);
                report.Mount = PathInspectionClient.QueryAsync(enlistment.NamedPipeName, relativePath).GetAwaiter().GetResult();
                report.ModifiedPaths = report.Mount.ModifiedPaths.Status == InspectionStatus.Complete
                    ? report.Mount.ModifiedPaths
                    : PathInspectionReader.ReadModifiedPaths(enlistment.DotGVFSRoot, relativePath);
                report.CompletedUtc = DateTime.UtcNow;
                report.State = "Complete";
                this.SaveReport(report, output);

                if (this.Json)
                {
                    this.WriteLine(GVFSJsonOptions.Serialize(report));
                }
                else
                {
                    this.WriteLine("Path: " + fullPath);
                    this.PrintFileSystem(report.FileSystem);
                    this.PrintSource("Git index", report.Index);
                    this.PrintSource("Projection", report.Mount.Projection);
                    if (report.Mount.Error != null)
                    {
                        this.WriteLine("  Mount: " + report.Mount.Status + ": " + report.Mount.Error);
                    }

                    this.PrintSource("Placeholder DB", report.PlaceholderDatabase);
                    this.PrintSource("ModifiedPaths", report.ModifiedPaths);
                    this.WriteLine("Snapshot: best effort, not atomic. Missing records do not alone establish corruption.");
                    if (output != null)
                    {
                        this.WriteLine("Evidence: " + output);
                    }
                }
            }
            finally
            {
                reservation?.Dispose();
            }
        }

        private void WriteLine(string line)
        {
            this.Output.WriteLine(DisplayString.Escape(line));
        }

        private void PrintFileSystem(FileSystemPathInspection fileSystem)
        {
            this.WriteLine("Filesystem: " + fileSystem.Status);
            if (fileSystem.Error != null || fileSystem.StatusDetail != null)
            {
                this.WriteLine("  " + (fileSystem.Error ?? fileSystem.StatusDetail));
            }

            foreach (FileSystemPathEntry entry in fileSystem.Entries)
            {
                this.WriteLine("  " + entry.Path + ": " + entry.Presence + " tag=" + entry.ReparseTag);
                if (entry.SkipReason != null || entry.NotOnDiskEvidence != null)
                {
                    this.WriteLine("    " + (entry.SkipReason ?? entry.NotOnDiskEvidence.Message));
                }

                if (entry.ProjFsReparseData != null)
                {
                    this.WriteLine("    Reparse decode: " + entry.ProjFsReparseData.Status +
                        "; content ID: " + entry.ProjFsReparseData.ContentIdKind +
                        "; SHA: " + entry.ProjFsReparseData.ContentIdSha);
                }

                foreach (FileSystemNativeError error in entry.Errors)
                {
                    this.WriteLine("    " + error.Api + ": " + error.HResult + ": " + error.Message);
                }
            }
        }

        private void PrintSource(string label, InspectionSource source)
        {
            this.WriteLine(label + ": " + source.Status + (source.Error == null ? string.Empty : ": " + source.Error));
            if (source.Status == InspectionStatus.Complete && source.Entries.Count == 0)
            {
                this.WriteLine("  No matching records at capture time.");
            }

            foreach (InspectionEntry entry in source.Entries)
            {
                this.WriteLine("  " + entry.Path + " [" + entry.Kind + "]" +
                    (entry.Sha == null ? string.Empty : " SHA=" + entry.Sha) +
                    (entry.Stage.HasValue ? " stage=" + entry.Stage : string.Empty) +
                    (entry.Mode == null ? string.Empty : " mode=" + entry.Mode) +
                    (entry.SkipWorktree.HasValue ? " skip-worktree=" + entry.SkipWorktree : string.Empty));
            }
        }

        private void SaveReport(PathInspection report, string directory, bool initialSnapshot = false)
        {
            if (directory != null)
            {
                string destination = System.IO.Path.Combine(directory, initialSnapshot ? "filesystem.json" : "report.json");
                string staging = System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json.tmp");
                using (FileStream stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
                {
                    writer.Write(GVFSJsonOptions.Serialize(report));
                }

                File.Move(staging, destination);
                if (initialSnapshot)
                {
                    for (int i = 0; i < report.FileSystem.Entries.Count; i++)
                    {
                        string data = report.FileSystem.Entries[i].ReparseDataBase64;
                        if (data != null)
                        {
                            using (FileStream stream = new FileStream(System.IO.Path.Combine(directory, i.ToString("D4") + ".reparse.bin"),
                                FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                            {
                                stream.Write(Convert.FromBase64String(data));
                            }
                        }
                    }
                }
            }
        }
    }
}
