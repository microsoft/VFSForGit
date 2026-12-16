using GVFS.Common.Sparse;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.UnitTests.Common.Sparse
{
    [TestFixture]
    public class SparseIndexStateTests
    {
        private const string RecordPath = @"C:\repo\.gvfs\SparseIndexState";

        private static readonly SparseIndexRequest AllOn = new SparseIndexRequest(true, true, true, true);
        private static readonly SparseIndexRequest AllOff = new SparseIndexRequest(false, false, false, false);

        [TestCase(null, SparseIndexMode.Off)]
        [TestCase("on", SparseIndexMode.On)]
        [TestCase("on\r\n", SparseIndexMode.On)]
        [TestCase(" on \n", SparseIndexMode.On)]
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
        public void AFlagThatCannotBeReadDoesNotAgreeWithoutARecord()
        {
            SparseIndexState.GetMismatch(SparseIndexMode.Off, new SparseIndexRequest(null, false, false, false), RecordPath)[0]
                .ShouldContain("cannot read gvfs.auto-sparse-index");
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
