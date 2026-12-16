using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.Common.Sparse;
using System;
using System.IO;

namespace GVFS.CommandLine
{
    public class StatusVerb : GVFSVerb.ForExistingEnlistment
    {
        public static System.CommandLine.Command CreateCommand()
        {
            System.CommandLine.Command cmd = new System.CommandLine.Command("status", "Get the status of the GVFS virtual repo");

            System.CommandLine.Argument<string> enlistmentArg = GVFSVerb.CreateEnlistmentPathArgument();
            cmd.Add(enlistmentArg);

            System.CommandLine.Option<string> internalOption = GVFSVerb.CreateInternalParametersOption();
            cmd.Add(internalOption);

            GVFSVerb.SetActionForVerbWithEnlistment<StatusVerb>(cmd, enlistmentArg, internalOption, defaultEnlistmentPathToCwd: true);

            return cmd;
        }

        private const string StatusVerbName = "status";

        // Prefix used when writing the mount status line to output. ServiceVerb parses
        // this to recover a repo's MountState without re-implementing the pipe protocol.
        public const string MountStatusOutputPrefix = "Mount status: ";

        protected override string VerbName
        {
            get { return StatusVerbName; }
        }

        protected override void Execute(GVFSEnlistment enlistment)
        {
            using (NamedPipeClient pipeClient = new NamedPipeClient(enlistment.NamedPipeName))
            {
                if (!pipeClient.Connect())
                {
                    this.ReportErrorAndExit("Unable to connect to GVFS.  Try running 'gvfs mount'");
                }

                try
                {
                    pipeClient.SendRequest(NamedPipeMessages.GetStatus.Request);
                    NamedPipeMessages.GetStatus.Response getStatusResponse =
                        NamedPipeMessages.GetStatus.Response.FromJson(pipeClient.ReadRawResponse());

                    this.Output.WriteLine("Enlistment root: " + getStatusResponse.EnlistmentRoot);
                    this.Output.WriteLine("Repo URL: " + getStatusResponse.RepoUrl);
                    this.Output.WriteLine("Cache Server: " + getStatusResponse.CacheServer);
                    this.Output.WriteLine("Local Cache: " + getStatusResponse.LocalCacheRoot);
                    this.Output.WriteLine(MountStatusOutputPrefix + getStatusResponse.MountStatus);
                    this.Output.WriteLine("GVFS Lock: " + getStatusResponse.LockStatus);
                    this.Output.WriteLine("Background operations: " + getStatusResponse.BackgroundOperationCount);
                    this.Output.WriteLine("Disk layout version: " + getStatusResponse.DiskLayoutVersion);
                    this.WriteSparseIndexStatus(enlistment);
                }
                catch (BrokenPipeException e)
                {
                    this.ReportErrorAndExit("Unable to communicate with GVFS: " + e.ToString());
                }
            }
        }

        /// <summary>
        /// Show the sparse-index state, and the mount's mismatch report, when the sparse index is
        /// on or the mount reports a mismatch. Otherwise show nothing, as before.
        /// </summary>
        private void WriteSparseIndexStatus(GVFSEnlistment enlistment)
        {
            SparseIndexMode record = SparseIndexState.ReadRecord(SparseIndexState.GetRecordPath(enlistment.PrimaryDotGVFSRoot), File.ReadAllText);
            string mismatch;
            try
            {
                mismatch = File.ReadAllText(SparseIndexState.GetMismatchPath(enlistment.DotGVFSRoot)).Replace("\r", string.Empty).Replace('\n', ' ').Trim();
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                mismatch = null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                mismatch = "The mismatch report of the mount cannot be read: " + e.Message;
            }

            if (record == SparseIndexMode.Off && mismatch == null)
            {
                return;
            }

            this.Output.WriteLine("Sparse index: " + (record == SparseIndexMode.On ? "on" : record == SparseIndexMode.Off ? "off" : "the state file cannot be read"));
            if (mismatch != null)
            {
                this.Output.WriteLine("Sparse-index settings: do not agree. " + mismatch);
            }
        }
    }
}
