#nullable enable

using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class BlockedProcessConfigTests
    {
        [TestCase]
        public void EntriesAddExactCaseInsensitiveBasenamesWithoutAnImplicitExtension()
        {
            using MockTracer tracer = new MockTracer();
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer, () => Snapshot(" ; RG.EXE; windirstat.exe ;rg.exe;; ", "scanner", "caf\u00e9.exe"));
            BlockedProcessConfig options = provider.GetBlockedProcessOptions().CurrentValue;
            options.IsBlocked("rg.exe").ShouldBeTrue();
            options.IsBlocked("WINDIRSTAT.EXE").ShouldBeTrue();
            options.IsBlocked("scanner").ShouldBeTrue();
            options.IsBlocked("CAF\u00c9.EXE").ShouldBeTrue();
            options.IsBlocked("scanner.exe").ShouldBeFalse();
            options.IsBlocked("rg").ShouldBeFalse();
            options.IsBlocked("other-rg.exe").ShouldBeFalse();
            options.IsBlocked(@"C:\tools\rg.exe").ShouldBeFalse();
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
        }

        [TestCase("")]
        [TestCase(" \t ")]
        [TestCase(";;")]
        [TestCase(" ; \t;; ")]
        public void OnlyTheSuffixAfterTheLastResetIsValidated(string reset)
        {
            using MockTracer tracer = new MockTracer();
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer, () => Snapshot(null, @"C:\invalid.exe", "first.exe", reset, "second.exe", reset, "last.exe"));
            BlockedProcessConfig options = provider.GetBlockedProcessOptions().CurrentValue;
            options.IsBlocked("first.exe").ShouldBeFalse();
            options.IsBlocked("second.exe").ShouldBeFalse();
            options.IsBlocked("LAST.EXE").ShouldBeTrue();
            tracer.RelatedWarningEvents.Count.ShouldEqual(0);
        }

        [TestCase(null)]
        [TestCase(".")]
        [TestCase("..")]
        [TestCase(@"C:\private\bad.exe")]
        [TestCase("private/bad.exe")]
        [TestCase("private\\bad.exe")]
        [TestCase("private*.exe")]
        [TestCase("private?.exe")]
        [TestCase("private:bad.exe")]
        [TestCase("private\"bad.exe")]
        [TestCase("private|bad.exe")]
        [TestCase("private<bad.exe")]
        [TestCase("private>bad.exe")]
        [TestCase("private\0bad.exe")]
        [TestCase("private\nbad.exe")]
        public void InvalidInitialEffectiveEntriesWarnDisableAndCanRecover(string? invalid)
        {
            using MockTracer tracer = new MockTracer();
            GitConfigSnapshot snapshot = Snapshot("valid.exe", invalid);
            using GitConfigOptionsProvider provider = CreateProvider(tracer, () => snapshot);
            IOptionsMonitor<BlockedProcessConfig> options = provider.GetBlockedProcessOptions();
            options.CurrentValue.ShouldBeSameAs(BlockedProcessConfig.Default);
            options.CurrentValue.IsBlocked("valid.exe").ShouldBeFalse();
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            tracer.RelatedWarningEvents[0].ShouldContain("initial process blocklist is invalid", "disabled");
            tracer.RelatedWarningEvents[0].Contains("private").ShouldBeFalse();

            snapshot = Snapshot("valid.exe");
            provider.Refresh();
            options.CurrentValue.IsBlocked("valid.exe").ShouldBeTrue();
        }

        [TestCase(false)]
        [TestCase(true)]
        [NUnit.Framework.Category(GVFS.UnitTests.Category.CategoryConstants.ExceptionExpected)]
        public void InitialSharedReadFailureWarnsDisablesAndCanRecover(bool throws)
        {
            using MockTracer tracer = new MockTracer();
            bool fails = true;
            using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                tracer,
                Registrations(tracer),
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = Snapshot("rg.exe");
                    error = fails ? "private-read-error" : null;
                    if (fails && throws)
                    {
                        throw new InvalidOperationException("private-read-error");
                    }

                    return !fails;
                },
                Timeout.InfiniteTimeSpan,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
            IOptionsMonitor<BlockedProcessConfig> options = provider.GetBlockedProcessOptions();
            options.CurrentValue.ShouldBeSameAs(BlockedProcessConfig.Default);
            tracer.RelatedWarningEvents.Any(message =>
                message.Contains("initial Git configuration read failed") &&
                message.Contains("disabled") &&
                !message.Contains("private-read-error")).ShouldBeTrue();
            foreach (MockTracer.RecordedEvent entry in tracer.SnapshotRelatedEvents().Where(
                entry => (entry.Keyword & GVFS.Common.Tracing.Keywords.Telemetry) != 0))
            {
                GVFSJsonOptions.Serialize(entry.Metadata).Contains("private-read-error").ShouldBeFalse();
            }

            fails = false;
            provider.Refresh();
            options.CurrentValue.IsBlocked("rg.exe").ShouldBeTrue();
        }

        [TestCase]
        public void EquivalentSetsDoNotNotifyAndInvalidRefreshRetainsTheLastPolicy()
        {
            using MockTracer tracer = new MockTracer();
            GitConfigSnapshot snapshot = Snapshot("rg.exe", "scanner.exe");
            using GitConfigOptionsProvider provider = CreateProvider(tracer, () => snapshot);
            IOptionsMonitor<BlockedProcessConfig> options = provider.GetBlockedProcessOptions();
            BlockedProcessConfig initial = options.CurrentValue;
            int changes = 0;
            using IDisposable? subscription = options.OnChange((value, name) => ++changes);

            snapshot = Snapshot(null, "ignored*.exe", string.Empty, "SCANNER.EXE; rg.exe;RG.EXE");
            provider.Refresh();
            options.CurrentValue.ShouldBeSameAs(initial);
            changes.ShouldEqual(0);

            snapshot = Snapshot("rg.exe", "private*.exe");
            provider.Refresh();
            provider.Refresh();
            options.CurrentValue.ShouldBeSameAs(initial);
            changes.ShouldEqual(0);
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            tracer.RelatedWarningEvents[0].Contains("private").ShouldBeFalse();

            snapshot = Snapshot("windirstat.exe");
            provider.Refresh();
            options.CurrentValue.IsBlocked("windirstat.exe").ShouldBeTrue();
            options.CurrentValue.IsBlocked("rg.exe").ShouldBeFalse();
            initial.IsBlocked("rg.exe").ShouldBeTrue();
            changes.ShouldEqual(1);

            snapshot = GitConfigSnapshot.Empty;
            provider.Refresh();
            options.CurrentValue.ShouldBeSameAs(BlockedProcessConfig.Default);
            changes.ShouldEqual(2);
            snapshot = Snapshot(null, "invalid*.exe", " ; ; ");
            provider.Refresh();
            changes.ShouldEqual(2);
        }

        [TestCase]
        public void SharedSnapshotPublishesScalarAndBlocklistUpdatesIndependently()
        {
            using MockTracer tracer = new MockTracer();
            GitConfigSnapshot snapshot = Snapshot("rg.exe");
            using GitConfigOptionsProvider provider = CreateProvider(tracer, () => snapshot);
            IOptionsMonitor<BlockedProcessConfig> blocked = provider.GetBlockedProcessOptions();
            BlockedProcessConfig accepted = blocked.CurrentValue;
            int changes = 0;
            int observedRetries = 0;
            using IDisposable? subscription = blocked.OnChange((value, name) =>
            {
                observedRetries = provider.GetRetryOptions().CurrentValue.MaxRetries;
                ++changes;
            });

            snapshot = GitConfigSnapshot.FromEntries(new Dictionary<string, List<string>>
            {
                { GVFSConstants.GitConfig.MaxRetriesConfig, new List<string> { "1", "3" } },
                { GVFSConstants.GitConfig.BlockedProcesses, new List<string> { "bad*.exe" } },
            });
            provider.Refresh();
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(3);
            blocked.CurrentValue.ShouldBeSameAs(accepted);
            changes.ShouldEqual(0);

            snapshot = GitConfigSnapshot.FromEntries(new Dictionary<string, List<string>>
            {
                { GVFSConstants.GitConfig.MaxRetriesConfig, new List<string> { "4" } },
                { GVFSConstants.GitConfig.BlockedProcesses, new List<string> { "scanner.exe" } },
            });
            provider.Refresh();
            blocked.CurrentValue.IsBlocked("scanner.exe").ShouldBeTrue();
            changes.ShouldEqual(1);
            observedRetries.ShouldEqual(4);
        }

        private static GitConfigOptionsRegistration[] Registrations(MockTracer tracer)
        {
            return new GitConfigOptionsRegistration[]
            {
                RetryConfig.CreateOptionsRegistration(tracer),
                BlockedProcessConfig.CreateOptionsRegistration(tracer),
            };
        }

        private static GitConfigOptionsProvider CreateProvider(MockTracer tracer, Func<GitConfigSnapshot> getSnapshot)
        {
            return new GitConfigOptionsProvider(
                tracer,
                Registrations(tracer),
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = getSnapshot();
                    error = null;
                    return true;
                },
                Timeout.InfiniteTimeSpan,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
        }

        private static GitConfigSnapshot Snapshot(params string?[] values)
        {
            return GitConfigSnapshot.FromEntries(new Dictionary<string, List<string>>
            {
                { GVFSConstants.GitConfig.BlockedProcesses, values.Select(value => value!).ToList() },
            });
        }
    }
}
