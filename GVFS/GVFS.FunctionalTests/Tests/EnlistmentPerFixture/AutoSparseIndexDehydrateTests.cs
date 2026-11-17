using GVFS.FunctionalTests.FileSystemRunners;
using GVFS.FunctionalTests.Should;
using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    /// <summary>
    /// Functional tests for modified files outside the sparse-index cone that have the content of
    /// HEAD again: the mount returns them to placeholders, so that Git can collapse their
    /// directories, and a later write is still visible to Git.
    /// </summary>
    [TestFixture]
    public class AutoSparseIndexDehydrateTests : AutoSparseIndexTestsBase
    {
        private const string Edit = "edited after the dehydrate";

        // The status cache of the mount can take the apply of an attempt of the test of a
        // projection build during a command.
        private const int RewriteAttempts = 3;

        private static readonly TimeSpan WaitTime = TimeSpan.FromSeconds(30);

        private readonly FileSystemRunner fileSystem = new SystemIORunner();

        [Flags]
        private enum PrjFileState : uint
        {
            Placeholder = 0x1,
            HydratedPlaceholder = 0x2,
            DirtyPlaceholder = 0x4,
            Full = 0x8,
            Tombstone = 0x10,
        }

        // Files of HEAD, each in a different two-level directory outside the root-only cone
        private Queue<string> unusedFiles;

        [OneTimeSetUp]
        public void SelectFiles()
        {
            // One file in each directory, so that the tests do not share a cone line.
            this.unusedFiles = new Queue<string>(this.DeepHeadFiles
                .GroupBy(ParentDirectory, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First()));
            this.unusedFiles.Count.ShouldBeAtLeast(24, "HEAD has too few directories that are two or more levels deep");
        }

        [TestCase]
        public void DehydrateCollapsesTheDirectoryAndTheFileHasTheContentOfHead()
        {
            // In a directory with one file, the collapse does not change the entry count.
            string file = this.TakeFileWhere(candidate => this.DeepHeadFiles.Count(other => ParentDirectory(other).Equals(ParentDirectory(candidate), StringComparison.OrdinalIgnoreCase)) > 1);
            byte[] headContent = this.MakeFileModifiedThenClean(file);

            // While the file is a modified path, the hook clears its skip-worktree bit, so Git
            // keeps its own index entry, also in the index file on disk.
            this.SparseIndexEntries().ShouldContain(entry => entry.Equals(file, StringComparison.OrdinalIgnoreCase));
            int expandedCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);

            this.RunGitAndWaitForTheDehydrate(file);

            int collapsedCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);
            (collapsedCount < expandedCount).ShouldBeTrue($"The index on disk did not shrink: {collapsedCount} of {expandedCount} entries");
            List<string> entries = this.SparseIndexEntries();
            entries.ShouldNotContain(entry => entry.Equals(file, StringComparison.OrdinalIgnoreCase));
            entries.ShouldContain(entry => entry.EndsWith("/") && file.StartsWith(entry, StringComparison.OrdinalIgnoreCase));
            this.GitShouldSucceed("status --porcelain").ShouldNotContain(ignoreCase: true, file);
            File.ReadAllBytes(this.Enlistment.GetVirtualPathTo(file)).ShouldMatchInOrder(headContent);
            GVFSHelpers.ModifiedPathsShouldNotContain(this.Enlistment, this.fileSystem, file);
        }

        [TestCase]
        public void InPlaceWriteAfterTheDehydrateIsVisibleToGit()
        {
            string file = this.TakeDehydratedFile();

            using (FileStream stream = new FileStream(this.Enlistment.GetVirtualPathTo(file), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                stream.Seek(0, SeekOrigin.End);
                byte[] edit = Encoding.UTF8.GetBytes(Environment.NewLine + Edit + Environment.NewLine);
                stream.Write(edit, 0, edit.Length);
            }

            this.GitShouldSeeTheEdit(file, Edit);
        }

        [TestCase]
        public void InPlaceWriteAfterAReadOfTheDehydratedFileIsVisibleToGit()
        {
            string file = this.TakeDehydratedFile();
            string path = this.Enlistment.GetVirtualPathTo(file);

            // A read can hydrate the placeholder, which clears its recall attribute. The file is
            // still a placeholder and not a modified path.
            File.ReadAllBytes(path);
            this.IsPlaceholder(file).ShouldBeTrue();
            GVFSHelpers.ModifiedPathsShouldNotContain(this.Enlistment, this.fileSystem, file);

            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                stream.Seek(0, SeekOrigin.End);
                byte[] edit = Encoding.UTF8.GetBytes(Environment.NewLine + Edit + Environment.NewLine);
                stream.Write(edit, 0, edit.Length);
            }

            this.GitShouldSeeTheEdit(file, Edit);
        }

        [TestCase]
        public void MemoryMappedWriteAfterTheDehydrateIsVisibleToGit()
        {
            string file = this.TakeDehydratedFile();
            string path = this.Enlistment.GetVirtualPathTo(file);

            byte replaced;
            using (MemoryMappedFile mapping = MemoryMappedFile.CreateFromFile(path, FileMode.Open, mapName: null, capacity: 0, MemoryMappedFileAccess.ReadWrite))
            using (MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite))
            {
                byte first = view.ReadByte(0);
                replaced = first == (byte)'#' ? (byte)'$' : (byte)'#';
                view.Write(0, replaced);
                view.Flush();
            }

            this.GitShouldSeeTheEdit(file, ((char)replaced).ToString());
        }

        [TestCase]
        public void TruncatingOverwriteAfterTheDehydrateIsVisibleToGit()
        {
            string file = this.TakeDehydratedFile();

            File.WriteAllText(this.Enlistment.GetVirtualPathTo(file), Edit + Environment.NewLine);

            this.GitShouldSeeTheEdit(file, Edit);
        }

        [TestCase]
        public void RenameOverSaveAfterTheDehydrateIsVisibleToGit()
        {
            string file = this.TakeDehydratedFile();
            string path = this.Enlistment.GetVirtualPathTo(file);
            string temporaryPath = path + ".save-tmp";

            File.WriteAllText(temporaryPath, Edit + Environment.NewLine);
            File.Move(temporaryPath, path, overwrite: true);

            this.GitShouldSeeTheEdit(file, Edit);
        }

        [TestCase]
        public void FileWithOtherBytesButTheSameSizeAndTimeIsNotDehydrated()
        {
            string file = this.TakeFile();
            string directory = ParentDirectory(file);
            string path = this.Enlistment.GetVirtualPathTo(file);
            byte[] headContent = File.ReadAllBytes(path);
            this.AppendTo(file);
            this.GitShouldSucceed("status --porcelain").ShouldContain(file);

            // Make the stat data of the index entry match the file, then change the bytes and
            // keep the size and the time. While the file has the content of HEAD, the test keeps
            // it open for writing: a check can find it clean then, and an apply would return it
            // to a placeholder before the bytes change.
            DateTimeOffset written = DateTimeOffset.Now;
            byte[] otherContent = (byte[])headContent.Clone();
            otherContent[0] = otherContent[0] == (byte)'#' ? (byte)'$' : (byte)'#';
            DateTime indexedWriteTime;
            using (FileStream writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                writer.SetLength(0);
                writer.Write(headContent, 0, headContent.Length);
                writer.Flush(flushToDisk: true);

                // Git on Windows compares file times in whole seconds. If the index is written in
                // the second of the file time, the entry is racily clean: Git compares the
                // content, and the next write of the index marks the entry modified for good.
                WaitUntilAfterTheSecondOf(File.GetLastWriteTimeUtc(path));

                // Other modified files can need an update, which makes the exit code 1.
                GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "update-index -q --refresh");
                indexedWriteTime = this.IndexedWriteTimeOf(file, headContent.Length);

                writer.Position = 0;
                writer.Write(otherContent, 0, otherContent.Length);
                writer.Flush(flushToDisk: true);
            }

            File.SetLastWriteTimeUtc(path, indexedWriteTime);

            // Git compares only the stat data, so the check of the mount finds the file clean.
            this.WaitForTheCheckToFindTheFileClean(directory, written);

            DateTimeOffset applied = DateTimeOffset.Now;
            this.GitShouldSucceed("status --porcelain");
            this.WaitForAnApplyThatSkipped(applied, "ContentDiffers=1");

            File.ReadAllBytes(path).ShouldMatchInOrder(otherContent);
            this.IsPlaceholder(file).ShouldBeFalse();
            GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, file);
            File.WriteAllBytes(path, headContent);
        }

        [TestCase(FileAccess.Read, FileShare.Read)]
        [TestCase(FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)]
        public void FileThatIsOpenIsNotDehydrated(FileAccess access, FileShare share)
        {
            string file = this.TakeFile();
            FileStream handle = null;
            try
            {
                // Open the file before the mount can check it.
                this.MakeFileModifiedThenClean(file, () => handle = new FileStream(this.Enlistment.GetVirtualPathTo(file), FileMode.Open, access, share));
                DateTimeOffset applied = DateTimeOffset.Now;
                this.GitShouldSucceed("status --porcelain");
                this.WaitForAnApplyThatSkipped(applied, "DehydrateSkipped");

                this.IsPlaceholder(file).ShouldBeFalse();
                GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, file);
            }
            finally
            {
                handle?.Dispose();
            }
        }

        [TestCase]
        public void NoDehydrateDuringAMergeConflict()
        {
            string head = this.GitShouldSucceed("rev-parse HEAD").Trim();
            string ours = this.CommitWithoutTheWorkingTree(head, "ours");
            string theirs = this.CommitWithoutTheWorkingTree(head, "theirs");
            this.GitShouldSucceed("merge --ff-only " + ours);
            GitProcess.InvokeProcess(this.Enlistment.RepoRoot, "merge --no-edit " + theirs).ExitCode.ShouldNotEqual(0, "The merge must stop with a conflict");
            File.Exists(this.Enlistment.GetDotGitPath("MERGE_HEAD")).ShouldBeTrue();

            string file = this.TakeFile();
            try
            {
                DateTimeOffset start = DateTimeOffset.Now;
                this.MakeFileModifiedThenClean(file);
                this.WaitForTheCheckToFindTheFileClean(ParentDirectory(file), start, requiredMetadata: "\"DehydrateBlocker\":\"MERGE_HEAD\"");
                this.GitShouldSucceed("status --porcelain");

                this.IsPlaceholder(file).ShouldBeFalse();
                GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, file);
            }
            finally
            {
                this.GitShouldSucceed("merge --abort");
                this.GitShouldSucceed("reset --hard " + head);
            }

            // The commands above change the index and HEAD, so the mount checks again, and the
            // next command dehydrates the file.
            this.RunGitAndWaitForTheDehydrate(file);
        }

        [TestCase("reset --hard", "append")]
        [TestCase("reset --hard", "replace")]
        [TestCase("reset --hard", "deletecreate")]
        [TestCase("checkout -f", "append")]
        [TestCase("restore --staged --worktree -- {0}", "append")]
        public void FileThatADiscardRestoredIsDehydratedAndItsDirectoryCollapses(string discardCommand, string editStyle)
        {
            string file = this.TakeFile();
            string directory = ParentDirectory(file);
            string path = this.Enlistment.GetVirtualPathTo(file);
            byte[] headContent = File.ReadAllBytes(path);
            switch (editStyle)
            {
                case "append":
                    this.AppendTo(file);
                    break;

                case "replace":
                    // The save pattern of many editors: write a new file, then rename it over the old one.
                    File.WriteAllText(path + ".save-tmp", "replaced" + Environment.NewLine);
                    File.Move(path + ".save-tmp", path, overwrite: true);
                    break;

                default:
                    File.Delete(path);
                    File.WriteAllText(path, "created again" + Environment.NewLine);
                    break;
            }

            this.GitShouldSucceed("add -- " + file);

            // The discard writes the content of HEAD and can rebuild the projection. The file
            // stays a modified path, and the check must still find it clean.
            DateTimeOffset discarded = DateTimeOffset.Now;
            this.GitShouldSucceed(string.Format(discardCommand, file));
            File.ReadAllBytes(path).ShouldMatchInOrder(headContent);
            this.WaitForTheCheckToFindTheFileClean(directory, discarded);
            int expandedCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);

            this.RunGitAndWaitForTheDehydrate(file);

            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldBeAtMost(expandedCount, "The index on disk grew");
            this.SparseIndexEntries().ShouldContain(entry => entry.EndsWith("/") && file.StartsWith(entry, StringComparison.OrdinalIgnoreCase));
            this.GitShouldSucceed("status --porcelain").ShouldNotContain(ignoreCase: true, file);
            File.ReadAllBytes(path).ShouldMatchInOrder(headContent);

            // A folder dehydrate afterwards keeps the content of HEAD and a clean status.
            ProcessResult dehydrate = this.RunGVFS($"dehydrate --confirm --no-status --folders {directory}");
            dehydrate.ExitCode.ShouldEqual(0, dehydrate.Output + dehydrate.Errors);
            File.ReadAllBytes(path).ShouldMatchInOrder(headContent);
            this.GitShouldSucceed("status --porcelain").ShouldNotContain(ignoreCase: true, file);
            GVFSHelpers.ModifiedPathsShouldNotContain(this.Enlistment, this.fileSystem, file);
        }

        // "checkout -- <path>" sends a widen, which does not dehydrate files.
        [TestCase("reset --hard")]
        [TestCase("checkout -f")]
        public void FolderWhoseOnlyFileIsDeletedDuringTheApplyStaysUntilTheCommandWritesTheFile(string command)
        {
            for (int attempt = 1; ; attempt++)
            {
                // The discard rebuilds the projection while the file is a modified path, so the
                // projection does not have the file, and its dehydrate needs a rebuild.
                string clean = this.TakeFile();
                this.AppendTo(clean);
                this.GitShouldSucceed("add -- " + clean);
                this.GitShouldSucceed("reset --hard");
                this.WaitForAPendingDehydrate(DateTimeOffset.Now);

                // A folder whose only file is a modified path has no projected entry.
                string file = this.TakeFileWhere(this.IsTheOnlyFileOfItsFolder);
                string path = this.Enlistment.GetVirtualPathTo(file);
                string folder = Path.GetDirectoryName(path);
                byte[] headContent = File.ReadAllBytes(path);
                this.AppendTo(file);

                // Git deletes a file that it writes again. The test deletes the file when the
                // apply of the command converts the clean file, so the folder is empty while
                // the command holds the GVFS lock. A projection build during the command can
                // delete the empty folder, and then Git cannot create the file in it.
                DateTimeOffset applied = DateTimeOffset.Now;
                Task<ProcessResult> git = Task.Run(() => GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command));
                SpinWait.SpinUntil(() => git.IsCompleted || this.IsPlaceholder(clean), WaitTime).ShouldBeTrue("The clean file was not dehydrated");
                File.Delete(path);
                bool folderWasDeleted = false;
                while (!git.IsCompleted)
                {
                    folderWasDeleted |= !Directory.Exists(folder);
                    Thread.Sleep(1);
                }

                ProcessResult result = git.Result;
                result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}\nLast cone events:\n{this.LastConeEvents()}");
                File.ReadAllBytes(path).ShouldMatchInOrder(headContent);

                // A Git command of the mount (for example the status cache) can send the apply
                // first. Then the attempt does not test the command.
                if (this.ApplyOfTheCommandDehydratedAFileThatNeedsARebuild(command, applied))
                {
                    folderWasDeleted.ShouldBeFalse($"The mount deleted {folder} while git {command} held the GVFS lock");
                    return;
                }

                attempt.ShouldBeAtMost(RewriteAttempts - 1, "No apply of the command dehydrated a file that needs a projection rebuild");
            }
        }

        [TestCase]
        public void FolderDehydrateLeavesASparseIndexAndAConeWithTheOtherModifiedPaths()
        {
            // The folder dehydrate moves every file of the folder and its subfolders to its
            // backup, so the dirty file must be outside them.
            string cleanFile = this.TakeFile();
            string folder = ParentDirectory(cleanFile);
            string dirtyFile = this.TakeFileOutside(folder);
            this.AppendTo(dirtyFile);
            this.GitShouldSucceed("status --porcelain").ShouldContain(dirtyFile);

            byte[] headContent = this.MakeFileModifiedThenClean(cleanFile);
            int expandedCount = GVFSHelpers.IndexHeaderEntryCount(this.Enlistment);

            ProcessResult dehydrate = this.RunGVFS($"dehydrate --confirm --no-status --folders {folder}");
            dehydrate.ExitCode.ShouldEqual(0, dehydrate.Output + dehydrate.Errors);

            this.IsPlaceholder(cleanFile).ShouldBeTrue();
            GVFSHelpers.ModifiedPathsShouldNotContain(this.Enlistment, this.fileSystem, cleanFile);
            GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, dirtyFile);
            this.GitShouldSucceed("status --porcelain").ShouldContain(" M " + dirtyFile);
            ConeLines(this.ReadConeFile()).ShouldContain(line => IsConeLineFor(line, ParentDirectory(dirtyFile)));
            GVFSHelpers.IndexHeaderEntryCount(this.Enlistment).ShouldBeAtMost(expandedCount, "The folder dehydrate left more entries in the index on disk");
            List<string> entries = this.SparseIndexEntries();
            entries.ShouldContain(entry => entry.EndsWith("/") && cleanFile.StartsWith(entry, StringComparison.OrdinalIgnoreCase));
            File.ReadAllBytes(this.Enlistment.GetVirtualPathTo(cleanFile)).ShouldMatchInOrder(headContent);

            this.GitShouldSucceed("checkout -- " + dirtyFile);
        }

        [TestCase]
        public void FileWithAMappedViewIsNotDehydratedAndAWriteThroughTheViewStaysOnDisk()
        {
            string file = this.TakeFile();
            string path = this.Enlistment.GetVirtualPathTo(file);

            // Map the file before the mount can check it. After the handle closes, only the
            // mapped view refers to the file, so the share mode of the check does not see it.
            MemoryMappedFile mapping = null;
            byte[] headContent = this.MakeFileModifiedThenClean(file, () =>
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                {
                    mapping = MemoryMappedFile.CreateFromFile(stream, mapName: null, capacity: 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
                }
            });

            byte replaced;
            using (mapping)
            using (MemoryMappedViewAccessor view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite))
            {
                this.GitShouldSucceed("status --porcelain");

                this.IsPlaceholder(file).ShouldBeFalse();
                GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, file);

                byte first = view.ReadByte(0);
                replaced = first == (byte)'#' ? (byte)'$' : (byte)'#';
                view.Write(0, replaced);
                view.Flush();
            }

            // A write through a view whose handle is closed does not change the time of the file,
            // so Git's stat check can miss it. The write is on disk, and the file is still a
            // modified path, so Git sees it once the stat data changes.
            File.ReadAllBytes(path)[0].ShouldEqual(replaced);
            this.IsPlaceholder(file).ShouldBeFalse();
            GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, file);
            File.WriteAllBytes(path, headContent);
        }

        private string TakeFile()
        {
            while (true)
            {
                // The length of a placeholder does not hydrate it.
                string file = this.unusedFiles.Dequeue();
                if (new FileInfo(this.Enlistment.GetVirtualPathTo(file)).Length > 0)
                {
                    return file;
                }
            }
        }

        private bool IsTheOnlyFileOfItsFolder(string file)
        {
            string folder = ParentDirectory(file) + "/";
            return this.DeepHeadFiles.Count(other => other.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) == 1;
        }

        private string TakeFileOutside(string directory)
        {
            return this.TakeFileWhere(file => !file.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase));
        }

        private string TakeFileWhere(Func<string, bool> predicate)
        {
            List<string> skipped = new List<string>();
            try
            {
                while (true)
                {
                    string file = this.TakeFile();
                    if (predicate(file))
                    {
                        return file;
                    }

                    skipped.Add(file);
                }
            }
            finally
            {
                foreach (string file in skipped)
                {
                    this.unusedFiles.Enqueue(file);
                }
            }
        }

        private ProcessResult RunGVFS(string arguments)
        {
            ProcessStartInfo processInfo = new ProcessStartInfo(GVFSTestConfig.PathToGVFS);
            processInfo.Arguments = arguments + " " + TestConstants.InternalUseOnlyFlag + " " + GVFSHelpers.GetInternalParameter();
            processInfo.WindowStyle = ProcessWindowStyle.Hidden;
            processInfo.WorkingDirectory = this.Enlistment.EnlistmentRoot;
            processInfo.UseShellExecute = false;
            processInfo.RedirectStandardOutput = true;
            processInfo.RedirectStandardError = true;
            return ProcessHelper.Run(processInfo);
        }

        private string TakeDehydratedFile()
        {
            string file = this.TakeFile();
            this.MakeFileModifiedThenClean(file);
            this.RunGitAndWaitForTheDehydrate(file);
            return file;
        }

        /// <summary>
        /// Edit a file outside the cone, let Git see the edit, and write the content of HEAD back.
        /// Return when the check of the mount found the file clean. Before the check,
        /// <paramref name="afterHeadContentIsWritten"/> runs.
        /// </summary>
        private byte[] MakeFileModifiedThenClean(string file, Action afterHeadContentIsWritten = null)
        {
            string directory = ParentDirectory(file);
            string path = this.Enlistment.GetVirtualPathTo(file);
            byte[] headContent = File.ReadAllBytes(path);
            headContent.Length.ShouldBeAtLeast(1, file + " is empty");

            this.AppendTo(file);
            this.GitShouldSucceed("status --porcelain").ShouldContain(file);
            ConeLines(this.ReadConeFile()).ShouldContain(line => IsConeLineFor(line, directory));

            DateTimeOffset written = DateTimeOffset.Now;
            File.WriteAllBytes(path, headContent);
            afterHeadContentIsWritten?.Invoke();
            this.WaitForTheCheckToFindTheFileClean(directory, written);

            // A Git command that runs in the background (for example the status cache of the
            // mount) can dehydrate the file from here on.
            return headContent;
        }

        /// <summary>
        /// The check made an apply pending. Run a Git command, which sends the apply, and wait
        /// until the file is a placeholder and not a modified path.
        /// </summary>
        private void RunGitAndWaitForTheDehydrate(string file)
        {
            this.GitShouldSucceed("status --porcelain");

            DateTime end = DateTime.UtcNow + WaitTime;
            while (true)
            {
                bool isModifiedPath = GVFSHelpers.GetCurrentModifiedPaths(this.Enlistment, this.fileSystem)
                    .Contains(file);
                bool isPlaceholder = this.IsPlaceholder(file);
                if (!isModifiedPath && isPlaceholder)
                {
                    return;
                }

                if (DateTime.UtcNow > end)
                {
                    Assert.Fail($"{file} was not dehydrated: modified path {isModifiedPath}, placeholder {isPlaceholder}. Last cone events:\n{this.LastConeEvents()}");
                }

                Thread.Sleep(250);
                this.GitShouldSucceed("status --porcelain");
            }
        }

        /// <summary>
        /// Wait until the cone no longer includes <paramref name="directory"/>, or until the
        /// mount log has a check after <paramref name="since"/> that found a clean file. A
        /// narrow can fail while another Git process reads the cone file; the next apply then
        /// writes it.
        /// </summary>
        private void WaitForTheCheckToFindTheFileClean(string directory, DateTimeOffset since, string requiredMetadata = null)
        {
            DateTime end = DateTime.UtcNow + WaitTime;
            while (DateTime.UtcNow < end)
            {
                bool narrowed = requiredMetadata == null && !ConeLines(this.ReadConeFile()).Any(line => IsConeLineFor(line, directory));
                if (narrowed || this.ConeEvents(since).Any(line => line.Contains("] ConeReconcile ") && !line.Contains("\"NewlyCleanCount\":0") && line.Contains("NewlyCleanCount") && (requiredMetadata == null || line.Contains(requiredMetadata))))
                {
                    return;
                }

                Thread.Sleep(100);
            }

            Assert.Fail($"The mount did not find the file in {directory} clean. Last cone events:\n{this.LastConeEvents()}");
        }

        private static void WaitUntilAfterTheSecondOf(DateTime utcTime)
        {
            DateTime nextSecond = new DateTime(utcTime.Ticks - (utcTime.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc).AddSeconds(1);
            while (DateTime.UtcNow < nextSecond.AddMilliseconds(100))
            {
                Thread.Sleep(20);
            }
        }

        /// <summary>
        /// Return the file time that the index entry of <paramref name="file"/> records. The
        /// entry must record <paramref name="size"/>, and the index must be from a later second
        /// than the entry, so that Git compares only the stat data.
        /// </summary>
        private DateTime IndexedWriteTimeOf(string file, int size)
        {
            // "  mtime: 1765843345:123456700" and "  size: 200\tflags: 0"
            string entry = this.GitShouldSucceed($"ls-files --debug -- \"{file}\"");
            Match mtime = Regex.Match(entry, @"mtime: (\d+):(\d+)");
            Match recordedSize = Regex.Match(entry, @"size: (\d+)");
            (mtime.Success && recordedSize.Success).ShouldBeTrue(entry);
            long.Parse(recordedSize.Groups[1].Value).ShouldEqual(size, entry);

            long seconds = long.Parse(mtime.Groups[1].Value);
            long indexSeconds = new DateTimeOffset(File.GetLastWriteTimeUtc(this.Enlistment.GetVirtualPathTo(".git", "index"))).ToUnixTimeSeconds();
            (indexSeconds > seconds).ShouldBeTrue($"The index is from the second of the entry, so the entry is racily clean:\n{entry}");
            return DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(long.Parse(mtime.Groups[2].Value) / 100);
        }

        /// <summary>
        /// Wait until the mount log has a check after <paramref name="since"/> that read the
        /// blobs of clean files, so that the next apply dehydrates them.
        /// </summary>
        private void WaitForAPendingDehydrate(DateTimeOffset since)
        {
            DateTime end = DateTime.UtcNow + WaitTime;
            while (DateTime.UtcNow < end)
            {
                if (this.ConeEvents(since).Any(line => line.Contains("] ConeReconcile ") && line.Contains("\"DehydratePending\":true")))
                {
                    return;
                }

                Thread.Sleep(100);
            }

            Assert.Fail($"No check made a dehydrate pending. Last cone events:\n{this.LastConeEvents()}");
        }

        /// <summary>
        /// Wait until the mount log has an apply after <paramref name="since"/> that skipped a
        /// clean file, and whose skip reasons contain <paramref name="reason"/>. The check that
        /// makes the apply pending can come after a Git command, so run Git until it comes.
        /// </summary>
        private void WaitForAnApplyThatSkipped(DateTimeOffset since, string reason)
        {
            DateTime end = DateTime.UtcNow + WaitTime;
            while (DateTime.UtcNow < end)
            {
                if (this.ConeEvents(since).Any(line => line.Contains("] ConeApply ") && line.Contains("\"DehydrateSkipped\":\"") && line.Contains(reason)))
                {
                    return;
                }

                Thread.Sleep(250);
                this.GitShouldSucceed("status --porcelain");
            }

            Assert.Fail($"No apply skipped a clean file for '{reason}'. Last cone events:\n{this.LastConeEvents()}");
        }

        private List<string> ConeEvents(DateTimeOffset since)
        {
            return this.ConeEventLines().Where(line => EventTime(line) >= since).ToList();
        }

        private static DateTimeOffset EventTime(string line)
        {
            // "[2026-11-17 14:25:56.6848 -08:00] ConeReconcile {...}"
            int close = line.IndexOf(']');
            return line.StartsWith("[") && close > 0 &&
                DateTimeOffset.TryParse(line.Substring(1, close - 1), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTimeOffset time)
                ? time
                : DateTimeOffset.MinValue;
        }

        private string LastConeEvents()
        {
            List<string> lines = this.ConeEventLines();
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Count - 12)));
        }

        private bool ApplyOfTheCommandDehydratedAFileThatNeedsARebuild(string command, DateTimeOffset since)
        {
            // "[...] TryAcquireLockExternal {"LockRequest":"git reset --hard (1234)",...}"
            string request = $"\"LockRequest\":\"git {command} (";
            List<string> commandIds = this.MountLogLines(line => line.Contains("] TryAcquireLockExternal ") && line.Contains(request))
                .Where(line => EventTime(line) >= since)
                .Select(line => line.Substring(line.IndexOf(request) + request.Length).Split(')')[0])
                .ToList();
            return this.ConeEvents(since).Any(line =>
                line.Contains("] ConeApply ") &&
                line.Contains("\"ProjectionInvalidatedAtRelease\":true") &&
                commandIds.Any(id => line.Contains($"\"CommandId\":\"{id}\"")));
        }

        private List<string> ConeEventLines()
        {
            return this.MountLogLines(line => line.Contains("] Cone") || line.Contains("TryDehydrateCleanFile"));
        }

        private List<string> MountLogLines(Func<string, bool> keep)
        {
            string logs = Path.Combine(this.Enlistment.DotGVFSRoot, "logs");
            string log = Directory.Exists(logs)
                ? Directory.GetFiles(logs, "*mount_process*").OrderBy(File.GetLastWriteTimeUtc).LastOrDefault()
                : null;
            List<string> lines = new List<string>();
            if (log == null)
            {
                return lines;
            }

            using (StreamReader reader = new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (keep(line))
                    {
                        lines.Add(line);
                    }
                }

                return lines;
            }
        }

        private void GitShouldSeeTheEdit(string file, string editText)
        {
            this.GitShouldSucceed("status --porcelain").ShouldContain(" M " + file);
            this.GitShouldSucceed("diff -- " + file).ShouldContain(editText);
            GVFSHelpers.ModifiedPathsShouldContain(this.Enlistment, this.fileSystem, file);
            this.GitShouldSucceed("checkout -- " + file);
        }

        /// <summary>
        /// Return true when the file is a ProjFS placeholder, also after a read hydrated it. A
        /// read clears the recall attribute, so the attributes do not show a hydrated placeholder.
        /// </summary>
        private bool IsPlaceholder(string file)
        {
            int result = PrjGetOnDiskFileState(this.Enlistment.GetVirtualPathTo(file), out PrjFileState state);
            result.ShouldEqual(0, $"PrjGetOnDiskFileState failed for {file}");
            return (state & (PrjFileState.Placeholder | PrjFileState.HydratedPlaceholder | PrjFileState.DirtyPlaceholder)) != 0 &&
                (state & PrjFileState.Full) == 0;
        }

        [DllImport("ProjectedFSLib.dll", CharSet = CharSet.Unicode)]
        private static extern int PrjGetOnDiskFileState(string destinationFileName, out PrjFileState fileState);

        private void AppendTo(string file)
        {
            File.AppendAllText(this.Enlistment.GetVirtualPathTo(file), Environment.NewLine + "edited outside the cone" + Environment.NewLine);
        }

        /// <summary>
        /// Commit a new root file with <paramref name="content"/> on top of
        /// <paramref name="parent"/> with a separate index and without the virtual file system,
        /// so that the working tree, the index, and the cone do not change.
        /// </summary>
        private string CommitWithoutTheWorkingTree(string parent, string content)
        {
            string indexFile = Path.Combine(this.Enlistment.EnlistmentRoot, "commit-" + Guid.NewGuid().ToString("N") + ".index");
            string plainGit = BypassGVFS + " -c core.sparseCheckout=false -c index.sparse=false";
            Dictionary<string, string> environment = new Dictionary<string, string> { { "GIT_INDEX_FILE", indexFile } };
            try
            {
                this.PlainGitShouldSucceed($"{plainGit} read-tree {parent}", environment);
                string blob;
                using (MemoryStream input = new MemoryStream(Encoding.UTF8.GetBytes(content + "\n")))
                {
                    blob = this.PlainGitShouldSucceed("hash-object -w --no-filters --stdin", environment, input).Trim();
                }

                this.PlainGitShouldSucceed($"{plainGit} update-index --add --cacheinfo 100644,{blob},dehydrate-merge-conflict.txt", environment);
                string tree = this.PlainGitShouldSucceed($"{plainGit} write-tree", environment).Trim();
                return this.PlainGitShouldSucceed($"{plainGit} commit-tree {tree} -p {parent} -m \"Commit beside the working tree\"", environment).Trim();
            }
            finally
            {
                File.Delete(indexFile);
            }
        }

        private string PlainGitShouldSucceed(string command, Dictionary<string, string> environment, Stream input = null)
        {
            ProcessResult result = GitProcess.InvokeProcess(this.Enlistment.RepoRoot, command, environment, input);
            result.ExitCode.ShouldEqual(0, $"git {command} failed: {result.Errors}");
            return result.Output;
        }
    }
}
