using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.NamedPipes;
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
            string fullPath = InspectionPaths.NormalizeTarget(System.IO.Path.GetFullPath(this.TargetPath));
            this.startedUtc = DateTime.UtcNow;
            this.initialFileSystem = GVFSPlatform.Instance.InspectFileSystemPath(fullPath, System.IO.Path.GetPathRoot(fullPath));
            string directory = this.initialFileSystem.Entries
                .Where(entry => entry.Presence == "Present" && entry.IsDirectory == true &&
                    (entry.ReparseTag == null || entry.ReparseTag == "0x00000000" || entry.ReparseTag == "0x9000001C"))
                .OrderByDescending(entry => entry.Path.Length)
                .Select(entry => entry.Path)
                .FirstOrDefault();
            if (directory == null)
            {
                throw new IOException("No physical ancestor directory is available for enlistment discovery. " + this.initialFileSystem.Error);
            }

            this.EnlistmentRootPathParameter = directory;
        }

        public static Command CreateCommand()
        {
            Command inspect = new Command("inspect", "Inspect GVFS state without recovery operations");
            Command path = new Command("path", "Inspect a file or directory across filesystem, index, projection, and GVFS databases");
            Argument<string> target = new Argument<string>("path") { Description = "An absolute path or a path relative to the current directory" };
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
                int exitCode = 0;
                try
                {
                    verb.EnlistmentRootPathParameter = InspectionPaths.NormalizeTarget(System.IO.Path.GetFullPath(verb.TargetPath));
                    verb.Execute();
                }
                catch (VerbAbortedException)
                {
                    exitCode = (int)verb.ReturnCode;
                }
                catch (Exception exception) when (InspectionPaths.IsExpectedReadException(exception) || exception is ArgumentException ||
                    exception is NotSupportedException)
                {
                    Console.Error.WriteLine("Path inspection failed: " + exception.Message);
                    exitCode = (int)ReturnCode.GenericError;
                }

                Environment.Exit(exitCode);
            });
            inspect.Add(path);
            return inspect;
        }

        protected override void Execute(GVFSEnlistment enlistment)
        {
            string fullPath = InspectionPaths.NormalizeTarget(System.IO.Path.GetFullPath(this.TargetPath));
            string relativePath = InspectionPaths.RelativeToWorkingTree(fullPath, enlistment.WorkingDirectoryRoot);
            string output = null;
            if (this.OutputDirectory != null)
            {
                output = InspectionPaths.NormalizeTarget(System.IO.Path.GetFullPath(this.OutputDirectory));
                string tree = enlistment.WorkingDirectoryRoot.TrimEnd(System.IO.Path.DirectorySeparatorChar);
                if (output.Equals(tree, GVFSPlatform.Instance.Constants.PathComparison) ||
                    output.StartsWith(tree + System.IO.Path.DirectorySeparatorChar, GVFSPlatform.Instance.Constants.PathComparison))
                {
                    throw new ArgumentException("The output directory must be outside the working tree.");
                }

                if (Directory.Exists(output) || File.Exists(output))
                {
                    throw new IOException("The output directory already exists: " + output);
                }

                FileSystemPathInspection outputState = GVFSPlatform.Instance.InspectFileSystemPath(output, System.IO.Path.GetPathRoot(output));
                if (outputState.Entries.Any(entry => entry.Presence == "Failed" ||
                    (entry.Presence == "Present" && entry.ReparseTag != "0x00000000")))
                {
                    throw new IOException("The output directory has a reparse or unreadable ancestor. Choose a plain local directory.");
                }

                Directory.CreateDirectory(output);
            }

            PathInspection report = new PathInspection
            {
                Path = fullPath,
                RelativePath = relativePath,
                WorkingTree = enlistment.WorkingDirectoryRoot,
                StartedUtc = this.startedUtc,
            };
            report.FileSystem = this.initialFileSystem;
            this.SaveReport(report, output);
            report.Index = GitIndexProjection.InspectIndex(enlistment.GitIndexPath, relativePath);
            report.PlaceholderDatabase = PathInspectionReader.ReadPlaceholders(enlistment.DotGVFSRoot, relativePath);
            report.Mount = PathInspectionClient.QueryAsync(enlistment.NamedPipeName, relativePath).GetAwaiter().GetResult();
            report.ModifiedPaths = report.Mount.ModifiedPaths.Status == "Complete"
                ? report.Mount.ModifiedPaths
                : PathInspectionReader.ReadModifiedPaths(enlistment.DotGVFSRoot, relativePath);
            report.CompletedUtc = DateTime.UtcNow;
            this.SaveReport(report, output);

            if (this.Json)
            {
                this.Output.WriteLine(GVFSJsonOptions.Serialize(report));
            }
            else
            {
                this.Output.WriteLine("Path: " + fullPath);
                this.Output.WriteLine("Filesystem: " + report.FileSystem.Status);
                foreach (FileSystemPathEntry entry in report.FileSystem.Entries)
                {
                    this.Output.WriteLine("  " + entry.Path + ": " + entry.Presence + " tag=" + entry.ReparseTag);
                    if (entry.ProjFsReparseData != null)
                    {
                        this.Output.WriteLine("    Reparse decode: " + entry.ProjFsReparseData.Status +
                            "; content ID: " + entry.ProjFsReparseData.ContentIdKind +
                            "; SHA: " + entry.ProjFsReparseData.ContentIdSha);
                    }

                    foreach (FileSystemNativeError error in entry.Errors)
                    {
                        this.Output.WriteLine("    " + error.Api + ": " + error.HResult + ": " + error.Message);
                    }
                }

                this.PrintSource("Git index", report.Index);
                this.PrintSource("Projection", report.Mount.Projection);
                if (report.Mount.Error != null)
                {
                    this.Output.WriteLine("  Mount: " + report.Mount.Status + ": " + report.Mount.Error);
                }

                this.PrintSource("Placeholder DB", report.PlaceholderDatabase);
                this.PrintSource("ModifiedPaths", report.ModifiedPaths);
                this.Output.WriteLine("Snapshot: best effort, not atomic. Missing records do not alone establish corruption.");
                if (output != null)
                {
                    this.Output.WriteLine("Evidence: " + output);
                }
            }
        }

        private void PrintSource(string label, InspectionSource source)
        {
            this.Output.WriteLine(label + ": " + source.Status + (source.Error == null ? string.Empty : ": " + source.Error));
            if (source.Status == "Complete" && source.Entries.Count == 0)
            {
                this.Output.WriteLine("  No matching records at capture time.");
            }

            foreach (InspectionEntry entry in source.Entries)
            {
                this.Output.WriteLine("  " + entry.Path + " [" + entry.Kind + "]" +
                    (entry.Sha == null ? string.Empty : " SHA=" + entry.Sha) +
                    (entry.Stage.HasValue ? " stage=" + entry.Stage : string.Empty) +
                    (entry.SkipWorktree.HasValue ? " skip-worktree=" + entry.SkipWorktree : string.Empty));
            }
        }

        private void SaveReport(PathInspection report, string directory)
        {
            if (directory != null)
            {
                string destination = System.IO.Path.Combine(directory, "report.json");
                string temporary = destination + ".tmp";
                File.WriteAllText(temporary, GVFSJsonOptions.Serialize(report), new UTF8Encoding(false));
                File.Move(temporary, destination, overwrite: true);
                for (int i = 0; i < report.FileSystem.Entries.Count; i++)
                {
                    string data = report.FileSystem.Entries[i].ReparseDataBase64;
                    if (data != null)
                    {
                        File.WriteAllBytes(System.IO.Path.Combine(directory, i.ToString("D4") + ".reparse.bin"), Convert.FromBase64String(data));
                    }
                }
            }
        }
    }
}
