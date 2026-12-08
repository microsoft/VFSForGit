using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class LogRetentionTests
    {
        private static readonly DateTime Now = new DateTime(2026, 10, 21, 12, 0, 0, DateTimeKind.Utc);

        [TestCase("mount_process")]
        [TestCase("mount_verb")]
        [TestCase("mount_repoupgrade")]
        [TestCase("clone")]
        [TestCase("prefetch")]
        [TestCase("repair")]
        [TestCase("dehydrate")]
        [TestCase("health")]
        [TestCase("sparse")]
        [TestCase("productupgrade_verb")]
        [TestCase("productupgrade_process")]
        [TestCase("productupgrade_system_installer")]
        public void OriginalAndSegmentedNamesIdentifyTheSameInvocation(string type)
        {
            string invocation = "gvfs_" + type + "_20261021_120000_0123456789abcdef0123456789abcdef";
            LogRetentionFile.TryParse(invocation + ".log", out LogRetentionFile original).ShouldEqual(true);
            LogRetentionFile.TryParse(invocation + "_part000001.log", out LogRetentionFile part).ShouldEqual(true);
            part.Invocation.ShouldEqual(original.Invocation);
            part.LogType.ShouldEqual(type);
            part.Part.ShouldEqual(1L);
        }

        [TestCase("gvfs_unknown_20261021_120000.log")]
        [TestCase("gvfs_service_20261021_120000.log")]
        [TestCase("gvfs_mount_20261021_120000.log")]
        [TestCase("gvfs_mount_process_20261321_120000.log")]
        [TestCase("gvfs_mount_process_20261021_120000_part000000.log")]
        [TestCase("gvfs_mount_process_20261021_120000_part1.log")]
        [TestCase("gvfs_mount_process_20261021_120000_part999999999999999999999.log")]
        [TestCase("gvfs_mount_process_20261021_120000_other.log")]
        [TestCase("gvfs_mount_process_20261021_120000.log\n")]
        [TestCase("gvfs_mount_process_20261021_120000.etl")]
        [TestCase("mock:\\logs\\gvfs_mount_process_20261021_120000.log")]
        public void UnknownNamesAreNotManaged(string name)
        {
            LogRetentionFile.TryParse(name, out LogRetentionFile _).ShouldEqual(false);
        }

        [TestCase]
        public void AgeAndFileCountDoNotDeleteHistoryWithinTheQuota()
        {
            MemoryDirectory directory = new MemoryDirectory();
            for (int i = 1; i <= 201; i++)
            {
                directory.Add("clone", i, Now - TimeSpan.FromDays(365));
            }

            new LogRetentionPolicy(2010).Clean(directory);
            directory.Count.ShouldEqual(201);
        }

        [TestCase(-1, 2)]
        [TestCase(0, 2)]
        [TestCase(1, 1)]
        public void BytesUseTheExactBoundary(long difference, int remaining)
        {
            MemoryDirectory directory = new MemoryDirectory();
            const long Quota = 1073741824;
            directory.Add("clone", 1, Now, length: Quota - 1 + difference);
            directory.Add("clone", 2, Now, length: 1);
            new LogRetentionPolicy(Quota).Clean(directory);
            directory.Count.ShouldEqual(remaining);
        }

        [TestCase]
        public void ByteBudgetCountsEncodedBytesRatherThanCharacters()
        {
            MemoryDirectory directory = new MemoryDirectory();
            string record = "\u00e9" + Environment.NewLine;
            long encodedBytes = Encoding.UTF8.GetByteCount(record);
            directory.Add("clone", 1, Now, length: encodedBytes);
            directory.Add("clone", 2, Now, length: encodedBytes);
            new LogRetentionPolicy(record.Length * 2).Clean(directory);
            directory.Count.ShouldEqual(1);
        }

        [TestCase]
        public void NewestSegmentOfEveryTypeSurvivesTheQuota()
        {
            string[] types =
            {
                "clone", "mount_process", "mount_verb", "mount_repoupgrade", "prefetch", "repair", "dehydrate",
                "health", "sparse", "productupgrade_verb", "productupgrade_process", "productupgrade_system_installer",
            };
            MemoryDirectory directory = new MemoryDirectory();
            foreach (string type in types)
            {
                directory.Add(type, 1, Now - TimeSpan.FromDays(90));
                directory.Add(type, 2, Now - TimeSpan.FromDays(90));
            }

            EventMetadata summary = new LogRetentionPolicy(1).Clean(directory);
            directory.Count.ShouldEqual(types.Length);
            directory.Names.All(name => name.EndsWith("_part000002.log", StringComparison.Ordinal)).ShouldEqual(true);
            Convert.ToInt64(summary["ProtectedBytes"]).ShouldEqual(types.Length * 10L);
            Convert.ToInt64(summary["RetainedBytes"]).ShouldEqual(types.Length * 10L);
            Convert.ToInt64(summary["ExcessBytes"]).ShouldEqual((types.Length * 10L) - 1);
        }

        [TestCase(40, false, true)]
        [TestCase(30, false, false)]
        public void OlderSessionsPrecedeClosedCurrentMountSegments(long limit, bool oldRemains, bool currentRemains)
        {
            MemoryDirectory directory = new MemoryDirectory();
            LogRetentionFile current = directory.Add("mount_process", 1, Now - TimeSpan.FromDays(20));
            directory.Add("mount_process", 2, Now, inUse: true);
            LogRetentionFile old = directory.Add("mount_process", 1, Now - TimeSpan.FromDays(1), previousSession: true);
            directory.Add("clone", 1, Now);
            directory.Add("mount_verb", 1, Now);
            new LogRetentionPolicy(limit).Clean(directory);
            directory.Names.Contains(old.Name).ShouldEqual(oldRemains);
            directory.Names.Contains(current.Name).ShouldEqual(currentRemains);
        }

        [TestCase]
        public void ClosedCurrentMountSegmentsCanBeDeletedToMeetTheQuota()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("mount_process", 1, Now - TimeSpan.FromDays(31));
            directory.Add("mount_process", 2, Now - TimeSpan.FromDays(31), inUse: true);
            new LogRetentionPolicy(10).Clean(directory);
            directory.Count.ShouldEqual(1);
        }

        [TestCase]
        public void CollisionGuidsDoNotReplaceCreationOrderAndPartsUseNumericOrder()
        {
            MemoryDirectory directory = new MemoryDirectory();
            LogRetentionFile.TryParse("gvfs_clone_20261021_120000_ffffffffffffffffffffffffffffffff.log", out LogRetentionFile older);
            older.CreationTimeUtc = Now.AddSeconds(-1);
            older.Length = 10;
            LogRetentionFile.TryParse("gvfs_clone_20261021_120000_00000000000000000000000000000000_part999999.log", out LogRetentionFile lowerPart);
            lowerPart.CreationTimeUtc = Now.AddSeconds(1);
            lowerPart.Length = 10;
            LogRetentionFile.TryParse("gvfs_clone_20261021_120000_00000000000000000000000000000000_part1000000.log", out LogRetentionFile newest);
            newest.CreationTimeUtc = Now;
            newest.Length = 10;
            directory.AddFile(older);
            directory.AddFile(lowerPart);
            directory.AddFile(newest);
            new LogRetentionPolicy(10).Clean(directory);
            directory.Names.Single().ShouldEqual(newest.Name);
        }

        [TestCase]
        public void ReparsePointsCannotTakeProtectionFromTheNewestRegularSegment()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            LogRetentionFile reparse = directory.Add("clone", 2, Now);
            reparse.IsUnsafe = true;
            reparse.IsReparsePoint = true;
            new LogRetentionPolicy(10).Clean(directory);
            directory.Count.ShouldEqual(2);
        }

        [TestCase]
        public void IncompleteClosedPartsCannotTakeProtectionFromUsableSegments()
        {
            MemoryDirectory directory = new MemoryDirectory();
            LogRetentionFile usable = directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now).IsCompleteSegment = false;
            new LogRetentionPolicy(10).Clean(directory);
            directory.Names.Single().ShouldEqual(usable.Name);
        }

        [TestCase]
        public void ActiveIncompletePartsPreserveThePreviousUsableSegment()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            LogRetentionFile active = directory.Add("clone", 2, Now, inUse: true);
            active.IsCompleteSegment = false;
            EventMetadata summary = new LogRetentionPolicy(10).Clean(directory);
            directory.Count.ShouldEqual(2);
            Convert.ToInt32(summary["IncompleteSegmentCount"]).ShouldEqual(1);
            active.IsCompleteSegment = true;
            active.IsInUse = false;
            new LogRetentionPolicy(10).Clean(directory);
            directory.Names.Single().ShouldEqual(active.Name);
        }

        [TestCase]
        public void ActiveLockedUnsafeAndInaccessibleFilesRemainAndReportExceptions()
        {
            MemoryDirectory directory = new MemoryDirectory { InaccessibleFiles = 1 };
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90), inUse: true);
            LogRetentionFile locked = directory.Add("clone", 2, Now - TimeSpan.FromDays(90));
            LogRetentionFile denied = directory.Add("clone", 3, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 4, Now - TimeSpan.FromDays(90)).IsUnsafe = true;
            directory.Add("clone", 5, Now - TimeSpan.FromDays(90));
            directory.Failures[locked.Name] = 32;
            directory.Failures[denied.Name] = 5;
            EventMetadata summary = new LogRetentionPolicy(1).Clean(directory);
            directory.Count.ShouldEqual(5);
            Convert.ToInt32(summary["DeletionFailureCount"]).ShouldEqual(2);
            Convert.ToInt32(summary["InaccessibleFileCount"]).ShouldEqual(2);
            Convert.ToInt64(summary["InaccessibleBytes"]).ShouldEqual(10L);
            ((bool)summary["RetainedSizeSummaryComplete"]).ShouldEqual(false);
            Convert.ToInt64(summary["RetainedBytes"]).ShouldEqual(50L);
            Convert.ToInt64(summary["ActiveOrLockedBytes"]).ShouldEqual(10L);
            Convert.ToInt64(summary["UnsafeBytes"]).ShouldEqual(10L);
            Convert.ToInt32(summary["RetainedFileCount"]).ShouldEqual(6);
            Convert.ToInt64(summary["ExcessBytes"]).ShouldEqual(49L);
        }

        [TestCase]
        public void InaccessibleMetadataReportsIncompleteTotalsWithoutInventingBytes()
        {
            MemoryDirectory directory = new MemoryDirectory { InaccessibleFiles = 1 };
            directory.Add("clone", 1, Now);
            directory.Add("clone", 2, Now);
            EventMetadata summary = new LogRetentionPolicy(20).Clean(directory);
            directory.Count.ShouldEqual(2);
            Convert.ToInt32(summary["PreCleanupFileCount"]).ShouldEqual(3);
            Convert.ToInt32(summary["RetainedFileCount"]).ShouldEqual(3);
            Convert.ToInt64(summary["ExcessBytes"]).ShouldEqual(0L);
            ((bool)summary["PreCleanupSizeSummaryComplete"]).ShouldEqual(false);
            ((bool)summary["RetainedSizeSummaryComplete"]).ShouldEqual(false);
        }

        [TestCase]
        public void ConcurrentCleanupSkipsWithoutReadingOrDeletingHistory()
        {
            MemoryDirectory directory = new MemoryDirectory { AcquireCleanupLock = false };
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now);
            EventMetadata summary = new LogRetentionPolicy(10).Clean(directory);
            ((bool)summary["SkippedConcurrentCleanup"]).ShouldEqual(true);
            directory.ReadCount.ShouldEqual(0);
            directory.Count.ShouldEqual(2);
        }

        [TestCase]
        public void AnIndividualFailureDoesNotStopOtherCandidatesAndRetriesLater()
        {
            MemoryDirectory directory = new MemoryDirectory();
            LogRetentionFile denied = directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 3, Now);
            directory.Failures[denied.Name] = 5;
            new LogRetentionPolicy(10).Clean(directory);
            directory.Count.ShouldEqual(2);
            directory.Failures.Clear();
            new LogRetentionPolicy(10).Clean(directory);
            directory.Count.ShouldEqual(1);
        }

        [TestCase]
        public void SummaryUsesRetainedStateAfterConcurrentCreation()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now);
            directory.OnDelete = () => directory.Add("repair", 1, Now, length: 500, inUse: true);
            EventMetadata summary = new LogRetentionPolicy(10).Clean(directory);
            Convert.ToInt64(summary["PreCleanupBytes"]).ShouldEqual(20L);
            Convert.ToInt64(summary["LargestFileBytes"]).ShouldEqual(10L);
            Convert.ToInt64(summary["DeletedBytes"]).ShouldEqual(10L);
            Convert.ToInt64(summary["RetainedBytes"]).ShouldEqual(510L);
            Convert.ToInt64(summary["ExcessBytes"]).ShouldEqual(500L);
        }

        [TestCase]
        public void DisabledModeDoesNotResolvePathsOpenDirectoriesOrEmitEvents()
        {
            MockTracer tracer = new MockTracer();
            IDisposable worker = LogRetentionMaintenance.Start(
                null, tracer, maximumBytes: 0,
                openDirectory: () => throw new AssertionException("Disabled retention opened a directory."));
            worker.ShouldEqual(null);
            tracer.RelatedEventNames.Count.ShouldEqual(0);
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
            GVFSConstants.GitConfig.LogMaxBytesDefault.ShouldEqual(0L);
        }

        [TestCase]
        public void PeriodicCleanupRunsWithoutANewLogAndStopsOnDisposal()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 2, Now);
            MockTracer tracer = new MockTracer();
            using (IDisposable worker = LogRetentionMaintenance.Start(
                "mock:\\retention-periodic", tracer, maximumBytes: 10, openDirectory: () => directory,
                interval: TimeSpan.FromMilliseconds(10)))
            {
                directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
                SpinWait.SpinUntil(() => directory.Count == 1, TimeSpan.FromSeconds(5)).ShouldEqual(true);
            }

            int reads = directory.ReadCount;
            Thread.Sleep(40);
            directory.ReadCount.ShouldEqual(reads);
            tracer.RelatedEventNames.Count.ShouldBeAtLeast(2);
        }

        [TestCase]
        public void DirectoryRegistrationsShareOneWorkerAndOutliveTheFirstTracer()
        {
            MemoryDirectory directory = new MemoryDirectory();
            MockTracer first = new MockTracer();
            MockTracer second = new MockTracer();
            IDisposable firstRegistration = LogRetentionMaintenance.Start(
                "mock:\\retention-shared", first, 10, () => directory, interval: TimeSpan.FromMilliseconds(10));
            using (IDisposable secondRegistration = LogRetentionMaintenance.Start(
                "mock:\\retention-shared", second, 10,
                () => throw new AssertionException("Duplicate worker."), interval: TimeSpan.FromMilliseconds(10)))
            {
                firstRegistration.Dispose();
                directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
                directory.Add("clone", 2, Now);
                SpinWait.SpinUntil(() => directory.Count == 1, TimeSpan.FromSeconds(5)).ShouldEqual(true);
            }

            firstRegistration.Dispose();
            second.RelatedEventNames.Count.ShouldBeAtLeast(2);
        }

        [TestCase]
        public void SharedDirectoryUsesTheSmallestRegisteredQuotaAndReleasesItWithItsOwner()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now);
            directory.Add("clone", 2, Now);
            MockTracer remaining = new MockTracer();
            using IDisposable first = LogRetentionMaintenance.Start(
                "mock:\\retention-shared-quota", remaining, 30, () => directory, interval: TimeSpan.FromMilliseconds(10));
            using (IDisposable stricter = LogRetentionMaintenance.Start(
                "mock:\\retention-shared-quota", new MockTracer(), 10, () => directory))
            {
                directory.Count.ShouldEqual(1);
            }

            directory.Add("clone", 3, Now);
            int reads = directory.ReadCount;
            SpinWait.SpinUntil(() => directory.ReadCount > reads + 2, TimeSpan.FromSeconds(5)).ShouldEqual(true);
            directory.Count.ShouldEqual(2);
            Convert.ToInt64(remaining.SnapshotRelatedEvents().Last().Metadata["MaximumBytes"]).ShouldEqual(30L);
        }

        [TestCase]
        public void LiveEnableDisableAndReenableOwnOneDisposableWorker()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now);
            MockTracer tracer = new MockTracer();
            MutableRetentionOptions options = new MutableRetentionOptions();
            LogRetentionController controller = new LogRetentionController(
                "mock:\\retention-live", tracer, options, () => directory);
            try
            {
                directory.ReadCount.ShouldEqual(0);
                tracer.RelatedEventNames.Count.ShouldEqual(0);
                options.Set(10);
                directory.Count.ShouldEqual(1);
                int reads = directory.ReadCount;
                options.Set(10);
                directory.ReadCount.ShouldEqual(reads);
                options.Set(0);
                directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
                directory.ReadCount.ShouldEqual(reads);
                options.Set(10);
                directory.Count.ShouldEqual(1);
                directory.ReadCount.ShouldEqual(reads + 2);
            }
            finally
            {
                controller.Dispose();
            }

            int finalReads = directory.ReadCount;
            options.Set(0);
            options.Set(10);
            directory.ReadCount.ShouldEqual(finalReads);
        }

        [TestCase]
        public void LiveDisableStopsPeriodicCleanupWithoutANewLogOrTracerDisposal()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 2, Now);
            MutableRetentionOptions options = new MutableRetentionOptions();
            using LogRetentionController controller = new LogRetentionController(
                "mock:\\retention-live-periodic", new MockTracer(), options, () => directory,
                interval: TimeSpan.FromMilliseconds(10));
            options.Set(10);
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            SpinWait.SpinUntil(() => directory.Count == 1, TimeSpan.FromSeconds(5)).ShouldEqual(true);
            options.Set(0);
            int reads = directory.ReadCount;
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            Thread.Sleep(40);
            directory.Count.ShouldEqual(2);
            directory.ReadCount.ShouldEqual(reads);
        }

        [TestCase]
        public void DelayedNotificationsCannotRestoreAnOlderQuota()
        {
            MemoryDirectory directory = new MemoryDirectory();
            MutableRetentionOptions options = new MutableRetentionOptions();
            using LogRetentionController controller = new LogRetentionController(
                "mock:\\retention-live-notifications", new MockTracer(), options, () => directory);
            options.Set(10);
            int reads = directory.ReadCount;
            options.Notify(new LogRetentionOptions(0));
            options.Set(10);
            directory.ReadCount.ShouldEqual(reads);
            options.Set(0);
            options.Notify(new LogRetentionOptions(10));
            directory.ReadCount.ShouldEqual(reads);
        }

        [TestCase]
        public void SharedSnapshotsRetainTheLastGoodQuotaAndPublishOtherValidPolicies()
        {
            MockTracer tracer = new MockTracer();
            int reads = 0;
            bool readSucceeds = true;
            Dictionary<string, string> values = new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.LogMaxBytes, "0" },
            };
            using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                tracer,
                GitConfigOptionsProvider.CreateRegistrations(tracer),
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string error) =>
                {
                    names.ShouldContain(name => name == GVFSConstants.GitConfig.LogMaxBytes);
                    reads++;
                    snapshot = readSucceeds ? new GitConfigSnapshot(values) : null;
                    error = readSucceeds ? null : "Expected read failure.";
                    return readSucceeds;
                },
                Timeout.InfiniteTimeSpan,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
            IOptionsMonitor<LogRetentionOptions> options = provider.GetLogRetentionOptions();
            ReferenceEquals(options, provider.GetLogRetentionOptions()).ShouldEqual(true);
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now);
            using LogRetentionController controller = new LogRetentionController(
                "mock:\\retention-live-provider", tracer, options, () => directory);
            directory.ReadCount.ShouldEqual(0);

            values[GVFSConstants.GitConfig.LogMaxBytes] = "10";
            provider.Refresh();
            options.CurrentValue.MaximumBytes.ShouldEqual(10L);
            directory.Count.ShouldEqual(1);
            values[GVFSConstants.GitConfig.LogMaxBytes] = "invalid";
            values[GVFSConstants.GitConfig.MaxRetriesConfig] = "8";
            provider.Refresh();
            options.CurrentValue.MaximumBytes.ShouldEqual(10L);
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(8);
            directory.ReadCount.ShouldEqual(2);
            readSucceeds = false;
            values[GVFSConstants.GitConfig.LogMaxBytes] = "0";
            provider.Refresh();
            options.CurrentValue.MaximumBytes.ShouldEqual(10L);
            readSucceeds = true;
            values.Remove(GVFSConstants.GitConfig.LogMaxBytes);
            provider.Refresh();
            options.CurrentValue.MaximumBytes.ShouldEqual(0L);
            directory.ReadCount.ShouldEqual(2);
            reads.ShouldEqual(5);
        }

        [TestCase("0", 0L)]
        [TestCase("1024", 1024L)]
        [TestCase("1k", 1024L)]
        [TestCase("2M", 2097152L)]
        [TestCase("1g", 1073741824L)]
        [TestCase("+0x10", 16L)]
        [TestCase("010", 8L)]
        [TestCase("9223372036854775807", long.MaxValue)]
        public void QuotaParsesGitByteValues(string raw, long expected)
        {
            GitConfigSnapshot snapshot = new GitConfigSnapshot(new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.LogMaxBytes, raw },
            });
            LogRetentionOptions.TryParse(snapshot, out LogRetentionOptions options, out string error).ShouldEqual(true, error);
            options.MaximumBytes.ShouldEqual(expected);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("true")]
        [TestCase("-1")]
        [TestCase("1gb")]
        [TestCase("9223372036854775808")]
        [TestCase("8589934592g")]
        public void InvalidQuotaDoesNotInventADefaultOrExposeItsValue(string raw)
        {
            GitConfigSnapshot snapshot = new GitConfigSnapshot(new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.LogMaxBytes, raw },
            });
            LogRetentionOptions.TryParse(snapshot, out LogRetentionOptions options, out string error).ShouldEqual(false);
            options.ShouldEqual(null);
            error.ShouldEqual("Invalid gvfs.log-max-bytes. Use a nonnegative byte count, optionally with k, m, or g.");
        }

        [TestCase]
        public void LiveQuotaChangesReevaluateTheBudgetWithoutAnotherConfigWorker()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now);
            directory.Add("clone", 2, Now);
            directory.Add("clone", 3, Now);
            MutableRetentionOptions options = new MutableRetentionOptions();
            using LogRetentionController controller = new LogRetentionController(
                "mock:\\retention-live-quota", new MockTracer(), options, () => directory);
            options.Set(30);
            directory.Count.ShouldEqual(3);
            options.Set(20);
            directory.Count.ShouldEqual(2);
            options.Set(100);
            directory.Add("clone", 4, Now);
            directory.Count.ShouldEqual(3);
            options.Set(10);
            directory.Count.ShouldEqual(1);
        }

        private sealed class MutableRetentionOptions : IOptionsMonitor<LogRetentionOptions>
        {
            private Action<LogRetentionOptions, string> changed;

            public LogRetentionOptions CurrentValue { get; private set; } = new LogRetentionOptions();

            public LogRetentionOptions Get(string name) => this.CurrentValue;

            public IDisposable OnChange(Action<LogRetentionOptions, string> listener)
            {
                this.changed += listener;
                return new Subscription(() => this.changed -= listener);
            }

            public void Set(long maximumBytes)
            {
                this.CurrentValue = new LogRetentionOptions(maximumBytes);
                this.Notify(this.CurrentValue);
            }

            public void Notify(LogRetentionOptions options)
            {
                this.changed?.Invoke(options, string.Empty);
            }

            private sealed class Subscription : IDisposable
            {
                private Action unsubscribe;

                public Subscription(Action unsubscribe)
                {
                    this.unsubscribe = unsubscribe;
                }

                public void Dispose()
                {
                    Interlocked.Exchange(ref this.unsubscribe, null)?.Invoke();
                }
            }
        }

        private sealed class MemoryDirectory : LogRetentionDirectory
        {
            private readonly object sync = new object();
            private readonly List<LogRetentionFile> files = new List<LogRetentionFile>();
            private int reads;

            public Dictionary<string, int> Failures { get; } = new Dictionary<string, int>();
            public int InaccessibleFiles { get; set; }
            public Action OnDelete { get; set; }
            public bool AcquireCleanupLock { get; set; } = true;
            public int ReadCount => Volatile.Read(ref this.reads);

            public int Count
            {
                get
                {
                    lock (this.sync)
                    {
                        return this.files.Count;
                    }
                }
            }

            public List<string> Names => this.ReadFiles(out int _).Select(file => file.Name).ToList();

            public override bool TryAcquireCleanupLock() => this.AcquireCleanupLock;

            public LogRetentionFile Add(string type, int part, DateTime lastWrite, long length = 10, bool inUse = false, bool previousSession = false)
            {
                string stamp = previousSession ? "20260901_120000" : "20261021_120000";
                LogRetentionFile.TryParse("gvfs_" + type + "_" + stamp + "_part" + part.ToString("D6") + ".log", out LogRetentionFile file);
                file.LastWriteTimeUtc = lastWrite;
                file.Length = length;
                file.IsInUse = inUse;
                this.AddFile(file);

                return file;
            }

            public void AddFile(LogRetentionFile file)
            {
                lock (this.sync)
                {
                    this.files.Add(file);
                }
            }

            public override List<LogRetentionFile> ReadFiles(out int inaccessibleFiles)
            {
                Interlocked.Increment(ref this.reads);
                inaccessibleFiles = this.InaccessibleFiles;
                lock (this.sync)
                {
                    return this.files.ToList();
                }
            }

            public override bool TryDelete(LogRetentionFile file, out int errorCode)
            {
                if (this.Failures.TryGetValue(file.Name, out errorCode))
                {
                    return false;
                }

                lock (this.sync)
                {
                    this.files.Remove(file);
                }

                this.OnDelete?.Invoke();
                return true;
            }

            public override void Dispose()
            {
            }
        }
    }
}
