using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.IO;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class SparseIndexStateMonitorTests
    {
        private const string RecordPath = @"mock:\repo\.gvfs\SparseIndexState";

        private string stamp;
        private SparseIndexRequest request;
        private SparseIndexMode currentRecord;
        private int requestReads;
        private string[] mismatchFile;
        private int writes;
        private int deletes;
        private Exception stampError;
        private Exception writeError;
        private Exception deleteError;

        [SetUp]
        public void SetUp()
        {
            this.stamp = "1:100";
            this.request = new SparseIndexRequest(true, true, true, true);
            this.currentRecord = SparseIndexMode.On;
            this.requestReads = 0;
            this.mismatchFile = null;
            this.writes = 0;
            this.deletes = 0;
            this.stampError = null;
            this.writeError = null;
            this.deleteError = null;
        }

        [TestCase]
        public void TheSettingsAreReadOnlyWhenTheStampChanges()
        {
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);

            monitor.Check().ShouldBeTrue();
            monitor.Check().ShouldBeTrue();
            this.requestReads.ShouldEqual(1);

            this.stamp = "2:100";
            monitor.Check().ShouldBeTrue();
            monitor.Check().ShouldBeTrue();
            this.requestReads.ShouldEqual(2);
            this.writes.ShouldEqual(0);
        }

        [TestCase]
        public void TheFirstCheckDeletesAMismatchFileOfAnEarlierMonitor()
        {
            // The mount can restart its callbacks and create a new monitor while a file exists.
            this.mismatchFile = new[] { "old" };
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);

            monitor.Check().ShouldBeTrue();

            this.deletes.ShouldEqual(1);
            this.mismatchFile.ShouldBeNull();
            monitor.CurrentMismatch.ShouldBeNull();
        }

        [TestCase]
        public void AFlagThatWasRemovedWritesTheMismatchFileAndARestoredFlagDeletesIt()
        {
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            monitor.Check();

            this.stamp = "2:80";
            this.request = new SparseIndexRequest(false, true, true, true);
            monitor.Check().ShouldBeTrue();

            this.writes.ShouldEqual(1);
            this.mismatchFile[0].ShouldContain("gvfs.auto-sparse-index");
            monitor.CurrentMismatch.ShouldEqual(this.mismatchFile);

            // The same mismatch after another change of the file is not written again.
            this.stamp = "3:81";
            monitor.Check();
            this.writes.ShouldEqual(1);

            this.stamp = "4:100";
            this.request = new SparseIndexRequest(true, true, true, true);
            monitor.Check().ShouldBeTrue();

            this.mismatchFile.ShouldBeNull();
            monitor.CurrentMismatch.ShouldBeNull();
        }

        [TestCase]
        public void AnotherMismatchRewritesTheFile()
        {
            this.request = new SparseIndexRequest(false, true, true, true);
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            monitor.Check();

            this.stamp = "2:70";
            this.request = new SparseIndexRequest(false, false, true, true);
            monitor.Check();

            this.writes.ShouldEqual(2);
            this.mismatchFile[0].ShouldContain("gvfs.auto-sparse-index, core.sparsecheckout.");
        }

        [TestCase]
        public void AFlagThatWasSetByHandWithoutARecordWritesTheMismatchFile()
        {
            this.currentRecord = SparseIndexMode.Off;
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.Off);

            monitor.Check();

            this.mismatchFile[0].ShouldContain("gvfs.auto-sparse-index is true, but the sparse index is off");
        }

        [TestCase]
        public void ALinkedWorktreeMonitorWritesTheWorktreeMessage()
        {
            this.currentRecord = SparseIndexMode.Off;
            this.request = new SparseIndexRequest(false, true, true, true);
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.Off, linkedWorktree: true);

            monitor.Check().ShouldBeTrue();
            this.mismatchFile.ShouldBeNull();

            // A user removed the value of config.worktree, so the shared flag shows.
            this.stamp = "2:90";
            this.request = new SparseIndexRequest(true, true, true, true);
            monitor.Check().ShouldBeTrue();

            this.mismatchFile[0].ShouldContain("is true in this linked worktree");
        }

        [TestCase(SparseIndexMode.Off)]
        [TestCase(SparseIndexMode.Unreadable)]
        public void AStateFileThatChangedWhileMountedIsAMismatch(SparseIndexMode current)
        {
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            monitor.Check();

            this.stamp = "2:100";
            this.currentRecord = current;
            monitor.Check().ShouldBeTrue();

            this.mismatchFile[0].ShouldContain("changed while VFS for Git was mounted (it was on");
        }

        [TestCase]
        public void AStateFileThatCannotBeReadIsReadAgainAtTheNextCheck()
        {
            // A sharing violation can leave the stamp unchanged after the file can be read again.
            this.currentRecord = SparseIndexMode.Unreadable;
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            monitor.Check();
            this.mismatchFile.ShouldNotBeNull();

            this.currentRecord = SparseIndexMode.On;
            monitor.Check();

            this.mismatchFile.ShouldBeNull();
        }

        [TestCase]
        public void ASettingThatCannotBeReadIsReadAgainAtTheNextCheck()
        {
            // A setting that cannot be read can be a write that is not complete.
            this.request = new SparseIndexRequest(null, true, true, true);
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);

            monitor.Check();
            this.mismatchFile[0].ShouldContain("(cannot be read)");

            this.request = new SparseIndexRequest(true, true, true, true);
            monitor.Check();

            this.requestReads.ShouldEqual(2);
            this.mismatchFile.ShouldBeNull();
        }

        [TestCase]
        public void AStampThatCannotBeReadIsReadAgainAtTheNextCheck()
        {
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            this.stampError = new IOException("locked");

            monitor.Check().ShouldBeTrue();
            this.requestReads.ShouldEqual(0);

            this.stampError = null;
            monitor.Check();
            monitor.Check();
            this.requestReads.ShouldEqual(1);
        }

        [TestCase]
        public void AMismatchThatCannotBeWrittenFailsTheCheckUntilItIsWritten()
        {
            // The mount must not give the lock: the hook would not see the mismatch.
            this.request = new SparseIndexRequest(false, true, true, true);
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            this.writeError = new IOException("sharing violation");

            monitor.Check().ShouldBeFalse();
            monitor.Check().ShouldBeFalse();
            this.mismatchFile.ShouldBeNull();
            monitor.CurrentMismatch.ShouldNotBeNull();

            this.writeError = null;
            monitor.Check().ShouldBeTrue();
            this.mismatchFile.ShouldNotBeNull();
        }

        [TestCase]
        public void AMismatchFileThatCannotBeDeletedIsDeletedAtTheNextCheck()
        {
            this.request = new SparseIndexRequest(false, true, true, true);
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            monitor.Check();

            this.request = new SparseIndexRequest(true, true, true, true);
            this.stamp = "2:100";
            this.deleteError = new IOException("locked");
            monitor.Check().ShouldBeTrue("A file that stays stops more commands, not fewer");
            this.mismatchFile.ShouldNotBeNull();

            this.deleteError = null;
            monitor.Check();
            this.mismatchFile.ShouldBeNull();
        }

        [TestCase]
        public void AReadThatThrowsIsAMismatchThatCannotBeRead()
        {
            SparseIndexStateMonitor monitor = new SparseIndexStateMonitor(
                new MockTracer(),
                SparseIndexMode.On,
                RecordPath,
                () => this.stamp,
                () => throw new InvalidOperationException("broken"),
                () => SparseIndexMode.On,
                lines => this.mismatchFile = lines,
                () => this.mismatchFile = null);

            monitor.Check().ShouldBeTrue();

            this.mismatchFile.ShouldNotBeNull();
            string.Join("\n", this.mismatchFile).ShouldContain("cannot read the Git config: broken");
        }

        private SparseIndexStateMonitor CreateMonitor(SparseIndexMode record, bool linkedWorktree = false)
        {
            return new SparseIndexStateMonitor(
                new MockTracer(),
                record,
                RecordPath,
                () =>
                {
                    if (this.stampError != null)
                    {
                        throw this.stampError;
                    }

                    return this.stamp;
                },
                () =>
                {
                    this.requestReads++;
                    return this.request;
                },
                () => this.currentRecord,
                lines =>
                {
                    if (this.writeError != null)
                    {
                        throw this.writeError;
                    }

                    this.writes++;
                    this.mismatchFile = lines;
                },
                () =>
                {
                    if (this.deleteError != null)
                    {
                        throw this.deleteError;
                    }

                    this.deletes++;
                    this.mismatchFile = null;
                },
                linkedWorktree);
        }
    }
}
