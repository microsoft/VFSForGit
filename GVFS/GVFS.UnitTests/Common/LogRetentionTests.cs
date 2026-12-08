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
        [TestCase("service")]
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

        [TestCase(0, 2)]
        [TestCase(-1, 1)]
        [TestCase(1, 2)]
        public void AgeUsesTheExactUtcLastWriteBoundary(int ticks, int remaining)
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(30) + TimeSpan.FromTicks(ticks));
            directory.Add("clone", 2, Now);
            EventMetadata summary = new LogRetentionPolicy().Clean(directory, Now);
            directory.Count.ShouldEqual(remaining);
            Convert.ToInt32(summary["RetainedFileCount"]).ShouldEqual(remaining);
        }

        [TestCase(199, 199)]
        [TestCase(200, 200)]
        [TestCase(201, 200)]
        public void FileCountUsesTheExactBoundary(int count, int remaining)
        {
            MemoryDirectory directory = new MemoryDirectory();
            for (int i = 1; i <= count; i++)
            {
                directory.Add("clone", i, Now);
            }

            new LogRetentionPolicy().Clean(directory, Now);
            directory.Count.ShouldEqual(remaining);
        }

        [TestCase(-1, 2)]
        [TestCase(0, 2)]
        [TestCase(1, 1)]
        public void BytesUseTheExactBoundary(long difference, int remaining)
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now, length: LogRetentionPolicy.MaximumBytes - 1 + difference);
            directory.Add("clone", 2, Now, length: 1);
            new LogRetentionPolicy().Clean(directory, Now);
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
            new LogRetentionPolicy(maximumBytes: record.Length * 2).Clean(directory, Now);
            directory.Count.ShouldEqual(1);
        }

        [TestCase]
        public void NewestSegmentOfEveryTypeSurvivesAgeAndBudgets()
        {
            string[] types =
            {
                "clone", "mount_process", "mount_verb", "mount_repoupgrade", "prefetch", "repair", "dehydrate",
                "health", "sparse", "service", "productupgrade_verb", "productupgrade_process", "productupgrade_system_installer",
            };
            MemoryDirectory directory = new MemoryDirectory();
            foreach (string type in types)
            {
                directory.Add(type, 1, Now - TimeSpan.FromDays(90));
                directory.Add(type, 2, Now - TimeSpan.FromDays(90));
            }

            EventMetadata summary = new LogRetentionPolicy(maximumFiles: 1, maximumBytes: 1).Clean(directory, Now);
            directory.Count.ShouldEqual(types.Length);
            directory.Names.All(name => name.EndsWith("_part000002.log", StringComparison.Ordinal)).ShouldEqual(true);
            Convert.ToInt32(summary["ExcessFileCount"]).ShouldEqual(types.Length - 1);
            Convert.ToInt64(summary["ProtectedBytes"]).ShouldEqual(types.Length * 10L);
            Convert.ToInt64(summary["RetainedBytes"]).ShouldEqual(types.Length * 10L);
            Convert.ToInt64(summary["ExcessBytes"]).ShouldEqual((types.Length * 10L) - 1);
        }

        [TestCase(4, false, true)]
        [TestCase(3, false, false)]
        public void OlderSessionsPrecedeClosedCurrentMountSegments(int limit, bool oldRemains, bool currentRemains)
        {
            MemoryDirectory directory = new MemoryDirectory();
            LogRetentionFile current = directory.Add("mount_process", 1, Now - TimeSpan.FromDays(20));
            directory.Add("mount_process", 2, Now, inUse: true);
            LogRetentionFile old = directory.Add("mount_process", 1, Now - TimeSpan.FromDays(1), previousSession: true);
            directory.Add("clone", 1, Now);
            directory.Add("mount_verb", 1, Now);
            new LogRetentionPolicy(maximumFiles: limit).Clean(directory, Now);
            directory.Names.Contains(old.Name).ShouldEqual(oldRemains);
            directory.Names.Contains(current.Name).ShouldEqual(currentRemains);
        }

        [TestCase]
        public void OldCurrentMountSegmentsStillExpire()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("mount_process", 1, Now - TimeSpan.FromDays(31));
            directory.Add("mount_process", 2, Now - TimeSpan.FromDays(31), inUse: true);
            new LogRetentionPolicy().Clean(directory, Now);
            directory.Count.ShouldEqual(1);
        }

        [TestCase]
        public void CollisionGuidsDoNotReplaceCreationOrderAndPartsUseNumericOrder()
        {
            MemoryDirectory directory = new MemoryDirectory();
            LogRetentionFile.TryParse("gvfs_clone_20261021_120000_ffffffffffffffffffffffffffffffff.log", out LogRetentionFile older);
            older.CreationTimeUtc = Now.AddSeconds(-1);
            LogRetentionFile.TryParse("gvfs_clone_20261021_120000_00000000000000000000000000000000_part999999.log", out LogRetentionFile lowerPart);
            lowerPart.CreationTimeUtc = Now.AddSeconds(1);
            LogRetentionFile.TryParse("gvfs_clone_20261021_120000_00000000000000000000000000000000_part1000000.log", out LogRetentionFile newest);
            newest.CreationTimeUtc = Now;
            directory.AddFile(older);
            directory.AddFile(lowerPart);
            directory.AddFile(newest);
            new LogRetentionPolicy(maximumFiles: 1).Clean(directory, Now);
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
            new LogRetentionPolicy(maximumFiles: 1).Clean(directory, Now);
            directory.Count.ShouldEqual(2);
        }

        [TestCase]
        public void IncompleteClosedPartsCannotTakeProtectionFromUsableSegments()
        {
            MemoryDirectory directory = new MemoryDirectory();
            LogRetentionFile usable = directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now).IsCompleteSegment = false;
            new LogRetentionPolicy(maximumFiles: 1).Clean(directory, Now);
            directory.Names.Single().ShouldEqual(usable.Name);
        }

        [TestCase]
        public void ActiveIncompletePartsPreserveThePreviousUsableSegment()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            LogRetentionFile active = directory.Add("clone", 2, Now, inUse: true);
            active.IsCompleteSegment = false;
            EventMetadata summary = new LogRetentionPolicy(maximumFiles: 1).Clean(directory, Now);
            directory.Count.ShouldEqual(2);
            Convert.ToInt32(summary["IncompleteSegmentCount"]).ShouldEqual(1);
            active.IsCompleteSegment = true;
            active.IsInUse = false;
            new LogRetentionPolicy(maximumFiles: 1).Clean(directory, Now);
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
            EventMetadata summary = new LogRetentionPolicy(maximumFiles: 1, maximumBytes: 1).Clean(directory, Now);
            directory.Count.ShouldEqual(5);
            Convert.ToInt32(summary["DeletionFailureCount"]).ShouldEqual(2);
            Convert.ToInt32(summary["InaccessibleFileCount"]).ShouldEqual(2);
            Convert.ToInt64(summary["InaccessibleBytes"]).ShouldEqual(10L);
            ((bool)summary["RetainedSizeSummaryComplete"]).ShouldEqual(false);
            Convert.ToInt64(summary["RetainedBytes"]).ShouldEqual(50L);
            Convert.ToInt64(summary["ActiveOrLockedBytes"]).ShouldEqual(10L);
            Convert.ToInt64(summary["UnsafeBytes"]).ShouldEqual(10L);
            Convert.ToInt32(summary["RetainedFileCount"]).ShouldEqual(6);
            Convert.ToInt32(summary["ExcessFileCount"]).ShouldEqual(5);
        }

        [TestCase]
        public void InaccessibleMetadataStillCountsAgainstTheFileBudget()
        {
            MemoryDirectory directory = new MemoryDirectory { InaccessibleFiles = 1 };
            directory.Add("clone", 1, Now);
            directory.Add("clone", 2, Now);
            EventMetadata summary = new LogRetentionPolicy(maximumFiles: 2).Clean(directory, Now);
            directory.Count.ShouldEqual(1);
            Convert.ToInt32(summary["PreCleanupFileCount"]).ShouldEqual(3);
            Convert.ToInt32(summary["RetainedFileCount"]).ShouldEqual(2);
            Convert.ToInt32(summary["ExcessFileCount"]).ShouldEqual(0);
            ((bool)summary["PreCleanupSizeSummaryComplete"]).ShouldEqual(false);
            ((bool)summary["RetainedSizeSummaryComplete"]).ShouldEqual(false);
        }

        [TestCase]
        public void ConcurrentCleanupSkipsWithoutReadingOrDeletingHistory()
        {
            MemoryDirectory directory = new MemoryDirectory { AcquireCleanupLock = false };
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now);
            EventMetadata summary = new LogRetentionPolicy(maximumFiles: 1).Clean(directory, Now);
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
            new LogRetentionPolicy().Clean(directory, Now);
            directory.Count.ShouldEqual(2);
            directory.Failures.Clear();
            new LogRetentionPolicy().Clean(directory, Now);
            directory.Count.ShouldEqual(1);
        }

        [TestCase]
        public void SummaryUsesRetainedStateAfterConcurrentCreation()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            directory.Add("clone", 2, Now);
            directory.OnDelete = () => directory.Add("service", 1, Now, length: 500, inUse: true);
            EventMetadata summary = new LogRetentionPolicy(maximumBytes: 100).Clean(directory, Now);
            Convert.ToInt64(summary["PreCleanupBytes"]).ShouldEqual(20L);
            Convert.ToInt64(summary["LargestFileBytes"]).ShouldEqual(10L);
            Convert.ToInt64(summary["DeletedBytes"]).ShouldEqual(10L);
            Convert.ToInt64(summary["RetainedBytes"]).ShouldEqual(510L);
            Convert.ToInt64(summary["ExcessBytes"]).ShouldEqual(410L);
        }

        [TestCase]
        public void DisabledModeDoesNotResolvePathsOpenDirectoriesOrEmitEvents()
        {
            MockTracer tracer = new MockTracer();
            IDisposable worker = LogRetentionMaintenance.Start(
                null, tracer, enabled: false,
                openDirectory: () => throw new AssertionException("Disabled retention opened a directory."));
            worker.ShouldEqual(null);
            tracer.RelatedEventNames.Count.ShouldEqual(0);
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
            GVFSConstants.GitConfig.EnableLogRetentionDefault.ShouldEqual(false);
        }

        [TestCase]
        public void PeriodicCleanupRunsWithoutANewLogAndStopsOnDisposal()
        {
            MemoryDirectory directory = new MemoryDirectory();
            directory.Add("clone", 2, Now);
            MockTracer tracer = new MockTracer();
            using (IDisposable worker = LogRetentionMaintenance.Start(
                "mock:\\retention-periodic", tracer, enabled: true, openDirectory: () => directory,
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
                "mock:\\retention-shared", first, true, () => directory, interval: TimeSpan.FromMilliseconds(10));
            using (IDisposable secondRegistration = LogRetentionMaintenance.Start(
                "mock:\\retention-shared", second, true,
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
                options.Set(true);
                directory.Count.ShouldEqual(1);
                int reads = directory.ReadCount;
                options.Set(true);
                directory.ReadCount.ShouldEqual(reads);
                options.Set(false);
                directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
                directory.ReadCount.ShouldEqual(reads);
                options.Set(true);
                directory.Count.ShouldEqual(1);
                directory.ReadCount.ShouldEqual(reads + 2);
            }
            finally
            {
                controller.Dispose();
            }

            int finalReads = directory.ReadCount;
            options.Set(false);
            options.Set(true);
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
            options.Set(true);
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            SpinWait.SpinUntil(() => directory.Count == 1, TimeSpan.FromSeconds(5)).ShouldEqual(true);
            options.Set(false);
            int reads = directory.ReadCount;
            directory.Add("clone", 1, Now - TimeSpan.FromDays(90));
            Thread.Sleep(40);
            directory.Count.ShouldEqual(2);
            directory.ReadCount.ShouldEqual(reads);
        }

        [TestCase]
        public void DelayedNotificationsCannotRestoreAnOlderGateValue()
        {
            MemoryDirectory directory = new MemoryDirectory();
            MutableRetentionOptions options = new MutableRetentionOptions();
            using LogRetentionController controller = new LogRetentionController(
                "mock:\\retention-live-notifications", new MockTracer(), options, () => directory);
            options.Set(true);
            int reads = directory.ReadCount;
            options.Notify(new LogRetentionOptions(false));
            options.Set(true);
            directory.ReadCount.ShouldEqual(reads);
            options.Set(false);
            options.Notify(new LogRetentionOptions(true));
            directory.ReadCount.ShouldEqual(reads);
        }

        [TestCase]
        public void SharedSnapshotsRetainTheLastGoodGateAndPublishOtherValidPolicies()
        {
            MockTracer tracer = new MockTracer();
            int reads = 0;
            bool readSucceeds = true;
            Dictionary<string, string> values = new Dictionary<string, string>
            {
                { GVFSConstants.GitConfig.EnableLogRetention, "false" },
            };
            using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                tracer,
                GitConfigOptionsProvider.CreateRegistrations(tracer),
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string error) =>
                {
                    names.ShouldContain(name => name == GVFSConstants.GitConfig.EnableLogRetention);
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

            values[GVFSConstants.GitConfig.EnableLogRetention] = "true";
            provider.Refresh();
            options.CurrentValue.Enabled.ShouldEqual(true);
            directory.Count.ShouldEqual(1);
            values[GVFSConstants.GitConfig.EnableLogRetention] = "invalid";
            values[GVFSConstants.GitConfig.MaxRetriesConfig] = "8";
            provider.Refresh();
            options.CurrentValue.Enabled.ShouldEqual(true);
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(8);
            directory.ReadCount.ShouldEqual(2);
            readSucceeds = false;
            values[GVFSConstants.GitConfig.EnableLogRetention] = "false";
            provider.Refresh();
            options.CurrentValue.Enabled.ShouldEqual(true);
            readSucceeds = true;
            values.Remove(GVFSConstants.GitConfig.EnableLogRetention);
            provider.Refresh();
            options.CurrentValue.Enabled.ShouldEqual(false);
            directory.ReadCount.ShouldEqual(2);
            reads.ShouldEqual(5);
        }

        [TestCase(true, true, true, 0)]
        [TestCase(false, true, false, 0)]
        [TestCase(null, true, false, 0)]
        [TestCase(null, false, false, 1)]
        [TestCase(true, false, false, 1)]
        public void ConfigurationRequiresASuccessfulExplicitOptIn(bool? configured, bool success, bool expected, int warnings)
        {
            MockTracer tracer = new MockTracer();
            string requestedKey = null;
            bool enabled = LogRetentionConfiguration.Read(
                tracer,
                (string key, out bool? value, out string error) =>
                {
                    requestedKey = key;
                    value = configured;
                    error = success ? null : "Invalid or inaccessible config.";
                    return success;
                });
            requestedKey.ShouldEqual(GVFSConstants.GitConfig.EnableLogRetention);
            enabled.ShouldEqual(expected);
            tracer.RelatedWarningEvents.Count.ShouldEqual(warnings);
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

            public void Set(bool enabled)
            {
                this.CurrentValue = new LogRetentionOptions(enabled);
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
