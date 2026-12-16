using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class SparseIndexStateTests
    {
        private const string RecordPath = @"mock:\repo\.gvfs\SparseIndexState";

        private static readonly SparseIndexRequest AllOn = new SparseIndexRequest(true, true, true, true);
        private static readonly SparseIndexRequest AllOff = new SparseIndexRequest(false, false, false, false);

        [TestCase(null, SparseIndexMode.Off)]
        [TestCase("on", SparseIndexMode.On)]
        [TestCase("on\r\n", SparseIndexMode.On)]
        [TestCase(" on \n", SparseIndexMode.On)]
        [TestCase("\uFEFFon\r\n", SparseIndexMode.On)]
        [TestCase("", SparseIndexMode.Unreadable)]
        [TestCase("off", SparseIndexMode.Unreadable)]
        [TestCase("On", SparseIndexMode.Unreadable)]
        [TestCase("on\non", SparseIndexMode.Unreadable)]
        public void TheRecordIsOnOnlyForItsExactContent(string content, SparseIndexMode expected)
        {
            SparseIndexState.ParseRecord(content).ShouldEqual(expected);
        }

        [TestCase]
        public void AMissingRecordIsOffAndAReadErrorIsUnreadable()
        {
            SparseIndexState.ReadRecord(RecordPath, path => throw new FileNotFoundException()).ShouldEqual(SparseIndexMode.Off);
            SparseIndexState.ReadRecord(RecordPath, path => throw new DirectoryNotFoundException()).ShouldEqual(SparseIndexMode.Off);
            SparseIndexState.ReadRecord(RecordPath, path => throw new IOException("locked")).ShouldEqual(SparseIndexMode.Unreadable);
            SparseIndexState.ReadRecord(RecordPath, path => throw new UnauthorizedAccessException()).ShouldEqual(SparseIndexMode.Unreadable);
            SparseIndexState.ReadRecord(RecordPath, path => path == RecordPath ? "on" : null).ShouldEqual(SparseIndexMode.On);
        }

        [TestCase]
        public void AnEnlistmentWithoutARecordAndWithoutTheFlagAgrees()
        {
            // The default of every enlistment: it behaves as before.
            SparseIndexState.GetMismatch(SparseIndexMode.Off, AllOff, RecordPath).ShouldBeNull();
        }

        [TestCase]
        public void WithoutARecordOnlyTheFlagMatters()
        {
            // Versions of VFS for Git before 2018 set core.sparseCheckout, and a stray
            // index.sparse does nothing without a cone-mode file.
            SparseIndexState.GetMismatch(SparseIndexMode.Off, new SparseIndexRequest(false, true, true, true), RecordPath).ShouldBeNull();
            SparseIndexState.GetMismatch(SparseIndexMode.Off, new SparseIndexRequest(false, null, null, null), RecordPath).ShouldBeNull();
        }

        [TestCase]
        public void AFlagThatWasSetByHandDoesNotAgree()
        {
            string message = string.Join("\n", SparseIndexState.GetMismatch(SparseIndexMode.Off, AllOn, RecordPath));

            message.ShouldContain(
                "gvfs.auto-sparse-index is true, but the sparse index is off for this enlistment.",
                "run 'gvfs sparse-index --enable'",
                "run 'git config --unset gvfs.auto-sparse-index' or 'gvfs sparse-index --disable'");
        }

        [TestCase]
        public void AFlagThatCannotBeReadAgreesWithoutARecord()
        {
            // An enlistment that never turned the sparse index on must not stop because the config
            // cannot be read for a moment. Before the state file, such a flag counted as false.
            SparseIndexState.GetMismatch(SparseIndexMode.Off, SparseIndexRequest.Unreadable("locked"), RecordPath).ShouldBeNull();
        }

        [TestCase]
        public void ALinkedWorktreeIsOffWithoutAReadOfThePrimaryRecord()
        {
            SparseIndexState.GetEnlistmentMode(isLinkedWorktree: true, () => throw new InvalidOperationException("The primary record was read."))
                .ShouldEqual(SparseIndexMode.Off);
            SparseIndexState.GetEnlistmentMode(isLinkedWorktree: false, () => SparseIndexMode.On).ShouldEqual(SparseIndexMode.On);
            SparseIndexState.GetEnlistmentMode(isLinkedWorktree: false, () => SparseIndexMode.Unreadable).ShouldEqual(SparseIndexMode.Unreadable);
        }

        [TestCase]
        public void ALinkedWorktreeAgreesWhenOnlyTheSharedGitSettingsAreOn()
        {
            // Its config.worktree turns the flag off. A Git setting that a stray command turned on
            // does not make Git write a sparse index without a cone-mode file.
            SparseIndexState.GetMismatch(SparseIndexMode.Off, new SparseIndexRequest(false, true, true, true), RecordPath, linkedWorktree: true).ShouldBeNull();
            SparseIndexState.GetMismatch(SparseIndexMode.Off, SparseIndexRequest.Unreadable("locked"), RecordPath, linkedWorktree: true).ShouldBeNull();
        }

        [TestCase]
        public void ALinkedWorktreeWithTheFlagNamesARemountAndNotTheVerb()
        {
            // The verb does not run in a linked worktree, and the worktree mount writes the flag
            // to false in config.worktree when it starts.
            string message = string.Join("\n", SparseIndexState.GetMismatch(SparseIndexMode.Off, AllOn, RecordPath, linkedWorktree: true));

            message.ShouldContain(
                "gvfs.auto-sparse-index is true in this linked worktree, but a linked worktree does not use the sparse index.",
                "run 'gvfs unmount' and 'gvfs mount' in this worktree");
            message.ShouldNotContain(ignoreCase: false, "gvfs sparse-index");
        }

        [TestCase]
        public void ARecordWithAConfigThatCannotBeReadNamesTheError()
        {
            string[] mismatch = SparseIndexState.GetMismatch(SparseIndexMode.On, SparseIndexRequest.Unreadable("Couldn't open repo"), RecordPath);

            mismatch.ShouldNotBeNull();
            mismatch[0].ShouldContain("gvfs.auto-sparse-index (cannot be read)");
            mismatch[1].ShouldEqual("VFS for Git cannot read the Git config: Couldn't open repo");
        }

        [TestCase]
        public void ARecordThatChangedNamesBothModesAndTheVerb()
        {
            string message = string.Join("\n", SparseIndexState.GetRecordChangedLines(SparseIndexMode.On, SparseIndexMode.Off, RecordPath));

            message.ShouldContain(
                $"The sparse-index state file '{RecordPath}' changed while VFS for Git was mounted (it was on, and now it is off).",
                "'gvfs sparse-index --enable'",
                "'gvfs sparse-index --disable'");
        }

        [TestCase]
        public void TheLinesOfTheMismatchFileAreTheMessageWithoutControlCharacters()
        {
            byte[] content = Encoding.UTF8.GetBytes("first line\r\n\r\n\u001b[31mred\u202E text\r\nlast\n");

            SparseIndexState.ReadMismatchLines("m", path => content).ShouldMatchInOrder("first line", "?[31mred? text", "last");
        }

        [TestCase]
        public void AMissingMismatchFileIsNoMismatch()
        {
            SparseIndexState.ReadMismatchLines("m", path => null).ShouldBeNull();
            SparseIndexState.ReadMismatchLines("m", path => throw new FileNotFoundException()).ShouldBeNull();
            SparseIndexState.ReadMismatchLines("m", path => throw new DirectoryNotFoundException()).ShouldBeNull();
        }

        [TestCase]
        public void AMismatchFileThatCannotBeReadOrIsEmptyIsStillAMismatch()
        {
            // A caller stops index writers on a mismatch, so "cannot tell" must stop them too.
            foreach (Func<string, byte[]> read in new Func<string, byte[]>[]
            {
                path => throw new IOException("locked"),
                path => throw new UnauthorizedAccessException(),
                path => new byte[0],
                path => Encoding.UTF8.GetBytes(" \r\n "),
            })
            {
                string[] lines = SparseIndexState.ReadMismatchLines("m", read);
                lines.ShouldNotBeNull();
                string.Join("\n", lines).ShouldContain("do not agree", "'gvfs sparse-index --status'");
            }
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ASmallFileReadRefusesAFileThatIsTooLargeOrNotARegularFile()
        {
            string root = Path.Combine(Path.GetTempPath(), "SparseIndexStateTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string file = Path.Combine(root, "file");
                File.WriteAllText(file, "12345");

                SparseIndexState.ReadSmallFile(file, 5).ShouldMatchInOrder(Encoding.ASCII.GetBytes("12345"));
                Assert.Throws<IOException>(() => SparseIndexState.ReadSmallFile(file, 4));
                Assert.Throws<IOException>(() => SparseIndexState.ReadSmallFile(root, 4));
                SparseIndexState.ReadSmallFile(Path.Combine(root, "missing"), 4).ShouldBeNull();
                SparseIndexState.ReadSmallFile(Path.Combine(root, "missing", "file"), 4).ShouldBeNull();
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [TestCase]
        public void ARecordWithEverySettingAgrees()
        {
            SparseIndexState.GetMismatch(SparseIndexMode.On, AllOn, RecordPath).ShouldBeNull();
        }

        [TestCase(false, true, true, true, "gvfs.auto-sparse-index")]
        [TestCase(true, false, true, true, "core.sparsecheckout")]
        [TestCase(true, true, false, true, "core.sparsecheckoutcone")]
        [TestCase(true, true, true, false, "index.sparse")]
        public void ARecordWithASettingThatWasRemovedByHandDoesNotAgree(bool flag, bool sparseCheckout, bool cone, bool indexSparse, string setting)
        {
            string[] mismatch = SparseIndexState.GetMismatch(SparseIndexMode.On, new SparseIndexRequest(flag, sparseCheckout, cone, indexSparse), RecordPath);

            mismatch.ShouldNotBeNull();
            mismatch[0].ShouldContain("The sparse index is on for this enlistment, but these Git settings are not true: " + setting + ".");
            mismatch[1].ShouldEqual("To keep the sparse index on, run 'gvfs sparse-index --enable'. To turn it off, run 'gvfs sparse-index --disable'.");
        }

        [TestCase]
        public void ARecordListsEverySettingThatIsNotTrueOrCannotBeRead()
        {
            SparseIndexState.GetMismatch(SparseIndexMode.On, new SparseIndexRequest(false, null, true, false), RecordPath)[0]
                .ShouldContain("gvfs.auto-sparse-index, core.sparsecheckout (cannot be read), index.sparse.");
        }

        [TestCase]
        public void ARecordThatCannotBeReadNeverAgrees()
        {
            foreach (SparseIndexRequest request in new[] { AllOn, AllOff })
            {
                string message = string.Join("\n", SparseIndexState.GetMismatch(SparseIndexMode.Unreadable, request, RecordPath));
                message.ShouldContain($"cannot read the sparse-index state file '{RecordPath}'", "'gvfs sparse-index --disable'", "'gvfs sparse-index --enable'");
            }
        }

        [TestCase]
        public void TheRequestReadsEveryKeyAndAnUnsetKeyIsFalse()
        {
            List<string> keys = new List<string>();
            SparseIndexRequest request = SparseIndexRequest.Read(key =>
            {
                keys.Add(key);
                switch (key)
                {
                    case "gvfs.auto-sparse-index":
                        return true;
                    case "core.sparsecheckout":
                        return null;
                    case "core.sparsecheckoutcone":
                        throw new InvalidDataException("not a boolean");
                    default:
                        return false;
                }
            });

            keys.ShouldMatchInOrder("gvfs.auto-sparse-index", "core.sparsecheckout", "core.sparsecheckoutcone", "index.sparse");
            request.AutoSparseIndex.ShouldEqual(true);
            request.CoreSparseCheckout.ShouldEqual(false);
            request.CoreSparseCheckoutCone.HasValue.ShouldBeFalse();
            request.IndexSparse.ShouldEqual(false);
            request.HasUnreadableSetting.ShouldBeTrue();
            AllOn.HasUnreadableSetting.ShouldBeFalse();
        }
    }
}
