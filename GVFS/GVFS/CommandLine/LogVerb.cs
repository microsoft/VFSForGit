using GVFS.Common;
using GVFS.Common.Tracing;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace GVFS.CommandLine
{
    public class LogVerb : GVFSVerb
    {
        private const string LogVerbName = "log";
        private static readonly int LogNameConsoleOutputFormatWidth = GetMaxLogNameLength();

        public override string EnlistmentRootPathParameter { get; set; }

        public string LogType { get; set; }

        public static System.CommandLine.Command CreateCommand()
        {
            System.CommandLine.Command cmd = new System.CommandLine.Command("log", "Show the most recent GVFS log files");

            System.CommandLine.Argument<string> enlistmentArg = GVFSVerb.CreateEnlistmentPathArgument();
            cmd.Add(enlistmentArg);

            System.CommandLine.Option<string> logTypeOption = new System.CommandLine.Option<string>("--type") { Description = "The type of log file to display on the console" };
            cmd.Add(logTypeOption);

            System.CommandLine.Option<string> internalOption = GVFSVerb.CreateInternalParametersOption();
            cmd.Add(internalOption);

            GVFSVerb.SetActionForVerbWithEnlistment<LogVerb>(cmd, enlistmentArg, internalOption, defaultEnlistmentPathToCwd: true,
                (verb, result) =>
                {
                    verb.LogType = result.GetValue(logTypeOption);
                });

            return cmd;
        }

        protected override string VerbName
        {
            get { return LogVerbName; }
        }

        public override void Execute()
        {
            this.ValidatePathParameter(this.EnlistmentRootPathParameter);

            this.Output.WriteLine("Most recent log files:");

            string errorMessage;
            string enlistmentRoot;
            if (!GVFSPlatform.Instance.TryGetGVFSEnlistmentRoot(this.EnlistmentRootPathParameter, out enlistmentRoot, out errorMessage))
            {
                this.ReportErrorAndExit(
                    "Error: '{0}' is not a valid GVFS enlistment",
                    this.EnlistmentRootPathParameter);
            }

            string gvfsLogsRoot = Path.Combine(
                enlistmentRoot,
                GVFSPlatform.Instance.Constants.DotGVFSRoot,
                GVFSConstants.DotGVFS.LogName);

            if (this.LogType == null)
            {
                this.DisplayMostRecent(gvfsLogsRoot, GVFSConstants.LogFileTypes.Clone);

                // By using MountPrefix ("mount") DisplayMostRecent will display either mount_verb, mount_upgrade, or mount_process, whichever is more recent
                this.DisplayMostRecent(gvfsLogsRoot, GVFSConstants.LogFileTypes.MountPrefix);
                this.DisplayMostRecent(gvfsLogsRoot, GVFSConstants.LogFileTypes.Prefetch);
                this.DisplayMostRecent(gvfsLogsRoot, GVFSConstants.LogFileTypes.Dehydrate);
                this.DisplayMostRecent(gvfsLogsRoot, GVFSConstants.LogFileTypes.Repair);
                this.DisplayMostRecent(gvfsLogsRoot, GVFSConstants.LogFileTypes.Sparse);

                string serviceLogsRoot = GVFSPlatform.Instance.GetLogsDirectoryForGVFSComponent(GVFSConstants.Service.ServiceName);
                this.DisplayMostRecent(serviceLogsRoot, GVFSConstants.LogFileTypes.Service);
            }
            else
            {
                string logFile = this.FindNewestFileInFolder(gvfsLogsRoot, this.LogType);
                if (logFile == null)
                {
                    this.ReportErrorAndExit("No log file found");
                }
                else
                {
                    foreach (string line in File.ReadAllLines(logFile))
                    {
                        this.Output.WriteLine(line);
                    }
                }
            }
        }

        private string FindNewestFileInFolder(string folderName, string logFileType)
        {
            string logFilePattern = GetLogFilePatternForType(logFileType);

            DirectoryInfo logDirectory = new DirectoryInfo(folderName);
            if (!logDirectory.Exists)
            {
                return null;
            }

            FileInfo[] files = logDirectory.GetFiles(logFilePattern ?? "*");
            if (files.Length == 0)
            {
                return null;
            }

            List<(string Path, DateTime CreationTimeUtc)> readyFiles = new List<(string, DateTime)>();
            foreach (FileInfo file in files)
            {
                if (TryGetPart(file.Name, out _, out _))
                {
                    if (!LogFileDiscovery.TryIsCompleteSegment(file.FullName, out bool complete, out string error))
                    {
                        this.Output.WriteLine("Warning: Cannot inspect log segment '{0}': {1}", file.Name, error);
                        continue;
                    }

                    if (!complete)
                    {
                        continue;
                    }
                }

                readyFiles.Add((file.FullName, file.CreationTimeUtc));
            }

            return FindNewestFile(readyFiles);
        }

        internal static string FindNewestFile(IEnumerable<(string Path, DateTime CreationTimeUtc)> files)
        {
            return files
                .Select(file =>
                {
                    bool isSegment = TryGetPart(file.Path, out string name, out long part);
                    return new
                    {
                        file.Path,
                        file.CreationTimeUtc,
                        Invocation = name,
                        Part = isSegment ? part : 0,
                    };
                })
                .GroupBy(file => file.Invocation, StringComparer.Ordinal)
                .OrderByDescending(invocation => invocation.Max(file => file.CreationTimeUtc))
                .ThenByDescending(invocation => invocation.Key, StringComparer.Ordinal)
                .SelectMany(invocation => invocation
                    .OrderByDescending(file => file.Part)
                    .ThenByDescending(file => file.CreationTimeUtc)
                    .ThenByDescending(file => file.Path, StringComparer.Ordinal))
                .FirstOrDefault()?.Path;
        }

        private static bool TryGetPart(string path, out string invocation, out long part)
        {
            invocation = Path.GetFileNameWithoutExtension(path);
            int partIndex = invocation.LastIndexOf("_part", StringComparison.Ordinal);
            part = 0;
            if (partIndex >= 0 &&
                invocation.Length - partIndex - 5 >= 6 &&
                long.TryParse(invocation.Substring(partIndex + 5), NumberStyles.None, CultureInfo.InvariantCulture, out part))
            {
                invocation = invocation.Substring(0, partIndex);
                return true;
            }

            return false;
        }

        private static string GetLogFilePatternForType(string logFileType)
        {
            return "gvfs_" + logFileType + "_*.log";
        }

        private static int GetMaxLogNameLength()
        {
            List<string> lognames = new List<string>
            {
                GVFSConstants.LogFileTypes.Clone,
                GVFSConstants.LogFileTypes.MountPrefix,
                GVFSConstants.LogFileTypes.Prefetch,
                GVFSConstants.LogFileTypes.Dehydrate,
                GVFSConstants.LogFileTypes.Repair,
                GVFSConstants.LogFileTypes.Sparse,
                GVFSConstants.LogFileTypes.Service,
                GVFSConstants.LogFileTypes.UpgradePrefix,
            };

            return lognames.Max(s => s.Length) + 1;
        }

        private void DisplayMostRecent(string logFolder, string logFileType)
        {
            string logFile = this.FindNewestFileInFolder(logFolder, logFileType);
            this.Output.WriteLine(
                $"  {{0, -{LogNameConsoleOutputFormatWidth}}}: {{1}}",
                logFileType,
                logFile == null ? "None" : logFile);
        }
    }
}
