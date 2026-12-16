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
        private const string RecordPath = @"C:\repo\.gvfs\SparseIndexState";

        private string stamp;
        private SparseIndexRequest request;
        private int requestReads;
        private string[] mismatchFile;
        private int writes;
        private int deletes;
        private Exception stampError;
        private Exception writeError;

        [SetUp]
        public void SetUp()
        {
            this.stamp = "1:100";
            this.request = new SparseIndexRequest(true, true, true, true);
            this.requestReads = 0;
            this.mismatchFile = null;
            this.writes = 0;
            this.deletes = 0;
            this.stampError = null;
            this.writeError = null;
        }

        [TestCase]
        public void TheConfigIsReadOnlyWhenItsStampChanges()
        {
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);

            monitor.Check();
            monitor.Check();
            this.requestReads.ShouldEqual(1);

            this.stamp = "2:100";
            monitor.Check();
            monitor.Check();
            this.requestReads.ShouldEqual(2);
            this.writes.ShouldEqual(0);
            this.deletes.ShouldEqual(0);
        }

        [TestCase]
        public void AFlagThatWasRemovedWritesTheMismatchFileAndARestoredFlagDeletesIt()
        {
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            monitor.Check();

            this.stamp = "2:80";
            this.request = new SparseIndexRequest(false, true, true, true);
            monitor.Check();

            this.writes.ShouldEqual(1);
            this.mismatchFile[0].ShouldContain("gvfs.auto-sparse-index");
            monitor.CurrentMismatch.ShouldEqual(this.mismatchFile);

            // The same mismatch after another change of the file is not written again.
            this.stamp = "3:81";
            monitor.Check();
            this.writes.ShouldEqual(1);

            this.stamp = "4:100";
            this.request = new SparseIndexRequest(true, true, true, true);
            monitor.Check();

            this.deletes.ShouldEqual(1);
            this.mismatchFile.ShouldBeNull();
            monitor.CurrentMismatch.ShouldBeNull();
        }

        [TestCase]
        public void AFlagThatWasSetByHandWithoutARecordWritesTheMismatchFile()
        {
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.Off);

            monitor.Check();

            this.mismatchFile[0].ShouldContain("gvfs.auto-sparse-index is true, but the sparse index is off");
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

            monitor.Check();
            this.requestReads.ShouldEqual(0);

            this.stampError = null;
            monitor.Check();
            monitor.Check();
            this.requestReads.ShouldEqual(1);
        }

        [TestCase]
        public void AMismatchFileThatCannotBeWrittenIsWrittenAtTheNextCheck()
        {
            this.request = new SparseIndexRequest(false, true, true, true);
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.On);
            this.writeError = new IOException("disk full");

            monitor.Check();
            this.mismatchFile.ShouldBeNull();
            monitor.CurrentMismatch.ShouldBeNull();

            this.writeError = null;
            monitor.Check();
            this.mismatchFile.ShouldNotBeNull();
        }

        [TestCase]
        public void AMissingConfigFileIsAStamp()
        {
            this.stamp = null;
            SparseIndexStateMonitor monitor = this.CreateMonitor(SparseIndexMode.Off);

            monitor.Check();
            monitor.Check();

            this.requestReads.ShouldEqual(1);
        }

        private SparseIndexStateMonitor CreateMonitor(SparseIndexMode record)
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
                    this.deletes++;
                    this.mismatchFile = null;
                });
        }
    }
}
