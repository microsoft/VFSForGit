#nullable enable

using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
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
    public class GitConfigOptionsProviderTests
    {
        [TestCase(null, 2, 0)]
        [TestCase("", 2, 0)]
        [TestCase("  ", 2, 0)]
        [TestCase("0", 0, 0)]
        [TestCase(" 3 ", 3, 3)]
        [TestCase("2147483647", int.MaxValue, int.MaxValue)]
        [TestCase("-1", 2, 0)]
        [TestCase("2147483648", 2, 0)]
        [TestCase("not-an-integer", 2, 0)]
        public void RuntimePoliciesShareTheInitialSnapshotAndPreserveStartupRanges(string? value, int backoff, int maximum)
        {
            using MockTracer tracer = new MockTracer();
            using MockRuntimePolicyOptions options = new MockRuntimePolicyOptions(tracer, value, value);
            options.ReadCount.ShouldEqual(1);
            CollectionAssert.AreEquivalent(new[]
            {
                "gvfs.max-retries", "gvfs.timeout-seconds", "gvfs.read-timeout-seconds",
                "gvfs.status-cache-backoff-seconds", "gvfs.max-active-enumerations",
                "gvfs.blocked-processes",
                "gvfs.log-rotation", "gvfs.log-max-bytes",
                "gvfs.show-hydration-status", "gvfs.trust-pack-indexes", "gvfs.enable-packfile-recovery",
            }, options.RequestedNames);
            options.Provider.GetStatusCacheOptions().CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(backoff));
            options.Provider.GetActiveEnumerationOptions().CurrentValue.MaxActiveEnumerations.ShouldEqual(maximum);
        }

        [TestCase]
        public void RuntimePoliciesValidateIndependentlyAndNotifyOnlyAcceptedChanges()
        {
            using MockTracer tracer = new MockTracer();
            using MockRuntimePolicyOptions options = new MockRuntimePolicyOptions(tracer, "10", "20");
            IOptionsMonitor<GitStatusCacheConfig> status = options.Provider.GetStatusCacheOptions();
            IOptionsMonitor<ActiveEnumerationConfig> enumerations = options.Provider.GetActiveEnumerationOptions();
            int statusChanges = 0;
            int enumerationChanges = 0;
            int retryChanges = 0;
            List<int> enumerationValuesAtStatusChange = new List<int>();
            using IDisposable? statusSubscription = status.OnChange((_, _) =>
            {
                statusChanges++;
                enumerationValuesAtStatusChange.Add(enumerations.CurrentValue.MaxActiveEnumerations);
            });
            using IDisposable? enumerationSubscription = enumerations.OnChange((_, _) => enumerationChanges++);
            using IDisposable? retrySubscription = options.Provider.GetRetryOptions().OnChange((_, _) => retryChanges++);
            options.Refresh("invalid", "5");
            status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(10));
            enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(5);
            statusChanges.ShouldEqual(0);
            enumerationChanges.ShouldEqual(1);
            options.Refresh("0", "-1");
            status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.Zero);
            enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(5);
            statusChanges.ShouldEqual(1);
            enumerationChanges.ShouldEqual(1);
            CollectionAssert.AreEqual(new[] { 5 }, enumerationValuesAtStatusChange);
            options.Refresh("0", "5");
            statusChanges.ShouldEqual(1);
            enumerationChanges.ShouldEqual(1);
            options.ReadSucceeds = false;
            options.Refresh("1", "1");
            status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.Zero);
            enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(5);
            statusChanges.ShouldEqual(1);
            enumerationChanges.ShouldEqual(1);
            options.ReadSucceeds = true;
            options.Refresh(null, null);
            status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(2));
            enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(0);
            statusChanges.ShouldEqual(2);
            enumerationChanges.ShouldEqual(2);
            CollectionAssert.AreEqual(new[] { 5, 0 }, enumerationValuesAtStatusChange);
            retryChanges.ShouldEqual(0);
            options.ReadCount.ShouldEqual(6);
            CollectionAssert.AreEqual(
                new[] { TimeSpan.FromSeconds(10), TimeSpan.Zero, TimeSpan.FromSeconds(2) },
                tracer.SnapshotRelatedEvents().Where(e => e.Name == "GitStatusCacheConfig_Loaded")
                    .Select(e => (TimeSpan)e.Metadata["BackOffTime"]).ToArray());
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void StatusPolicyDiagnosticsCannotRejectInitialOrRefreshedValues()
        {
            using MockTracer tracer = new MockTracer();
            bool failDiagnostic = true;
            tracer.RelatedEventCallback = (name, _) =>
            {
                if (name == "GitStatusCacheConfig_Loaded" && failDiagnostic)
                {
                    throw new InvalidOperationException("PRIVATE diagnostic failure.");
                }
            };
            using MockRuntimePolicyOptions options = new MockRuntimePolicyOptions(tracer, "7", "4");
            options.Provider.GetStatusCacheOptions().CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(7));
            options.Provider.GetActiveEnumerationOptions().CurrentValue.MaxActiveEnumerations.ShouldEqual(4);
            options.Provider.LastFailure!.ShouldContain("Initialize");
            failDiagnostic = false;
            options.Refresh("8", "5");
            options.Provider.GetStatusCacheOptions().CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(8));
            failDiagnostic = true;
            options.Refresh("9", "6");
            options.Provider.GetStatusCacheOptions().CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(9));
            options.Provider.GetActiveEnumerationOptions().CurrentValue.MaxActiveEnumerations.ShouldEqual(6);
            options.Provider.LastFailure!.ShouldContain("Observer");
            foreach (MockTracer.RecordedEvent entry in tracer.SnapshotRelatedEvents()
                .Where(e => (e.Keyword & GVFS.Common.Tracing.Keywords.Telemetry) != 0))
            {
                GVFSJsonOptions.Serialize(entry.Metadata).Contains("PRIVATE").ShouldBeFalse();
            }
        }

        [TestCase]
        public void InvalidRuntimePolicyDetailsRemainBoundedAndLocalAtStartupAndRefresh()
        {
            const string Sensitive = "PRIVATE-CONFIG-";
            using MockTracer tracer = new MockTracer();
            string value = Sensitive + new string('x', 100_000);
            using MockRuntimePolicyOptions options = new MockRuntimePolicyOptions(tracer, value, value);
            options.Provider.GetStatusCacheOptions().CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(2));
            options.Provider.GetActiveEnumerationOptions().CurrentValue.MaxActiveEnumerations.ShouldEqual(0);
            options.Refresh("3", "4");
            options.Refresh(value, value);
            options.Provider.GetStatusCacheOptions().CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(3));
            options.Provider.GetActiveEnumerationOptions().CurrentValue.MaxActiveEnumerations.ShouldEqual(4);
            foreach (MockTracer.RecordedEvent entry in tracer.SnapshotRelatedEvents().Where(e => (e.Keyword & GVFS.Common.Tracing.Keywords.Telemetry) != 0))
            {
                GVFSJsonOptions.Serialize(entry.Metadata).Contains(Sensitive).ShouldBeFalse();
                entry.Metadata.ContainsKey("Error").ShouldBeFalse();
            }

            tracer.RelatedWarningEvents.Count.ShouldEqual(4);
            foreach (string warning in tracer.RelatedWarningEvents)
            {
                Assert.That(warning.Length, Is.LessThan(2500));
                warning.ShouldContain(Sensitive);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RuntimePolicyStartupAcceptsCompletedSlowSnapshotsButRefreshRejectsExpiredSnapshots(bool readSucceeds)
        {
            using MockTracer tracer = new MockTracer();
            int reads = 0;
            using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                tracer,
                GitConfigOptionsProvider.CreateRegistrations(tracer),
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    reads++;
                    snapshot = new GitConfigSnapshot(new Dictionary<string, string?>
                    {
                        { "gvfs.status-cache-backoff-seconds", reads == 1 ? "7" : "8" },
                        { "gvfs.max-active-enumerations", reads == 1 ? "9" : "10" },
                    });
                    error = readSucceeds ? null : "The initial snapshot is unavailable.";
                    cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                    return readSucceeds;
                },
                Timeout.InfiniteTimeSpan,
                TimeSpan.FromMilliseconds(25),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
            reads.ShouldEqual(1);
            IOptionsMonitor<GitStatusCacheConfig> status = provider.GetStatusCacheOptions();
            IOptionsMonitor<ActiveEnumerationConfig> enumerations = provider.GetActiveEnumerationOptions();
            status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(readSucceeds ? 7 : 2));
            enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(readSucceeds ? 9 : 0);
            provider.Refresh();
            reads.ShouldEqual(2);
            status.CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(readSucceeds ? 7 : 2));
            enumerations.CurrentValue.MaxActiveEnumerations.ShouldEqual(readSucceeds ? 9 : 0);
            Assert.IsNotNull(provider.LastFailure);
        }

        [TestCase(GVFSConstants.GitConfig.ShowHydrationStatus, GVFSConstants.GitConfig.ShowHydrationStatusDefault)]
        [TestCase(GVFSConstants.GitConfig.TrustPackIndexes, GVFSConstants.GitConfig.TrustPackIndexesDefault)]
        [TestCase(GVFSConstants.GitConfig.EnablePackfileRecovery, GVFSConstants.GitConfig.EnablePackfileRecoveryDefault)]
        public void FlagSettingsReloadAndUseTheSafeValueWhenInvalidOrUnreadable(string key, bool defaultValue)
        {
            using MockTracer tracer = new MockTracer();
            Dictionary<string, string?> values = new Dictionary<string, string?>();
            bool readSucceeds = false;
            using GitConfigOptionsProvider provider = new GitConfigOptionsProvider(
                tracer,
                GitConfigOptionsProvider.CreateRegistrations(tracer),
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(values);
                    error = readSucceeds ? null : "The snapshot is unavailable.";
                    return readSucceeds;
                },
                Timeout.InfiniteTimeSpan,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
            Func<GitConfigFlag> current = SelectFlag(provider, key, out Type optionsType);
            int changes = 0;
            using IDisposable? subscription = SubscribeToFlag(provider, key, () => changes++);

            current().Value.ShouldBeFalse();
            current().Error.ShouldNotBeNull();

            readSucceeds = true;
            provider.Refresh();
            current().Value.ShouldEqual(defaultValue);
            current().Error.ShouldBeNull();

            values[key] = null;
            provider.Refresh();
            current().Value.ShouldBeTrue();

            values[key] = "off";
            provider.Refresh();
            current().Value.ShouldBeFalse();
            current().Error.ShouldBeNull();

            values[key] = "true";
            provider.Refresh();
            int changesBeforeInvalidValue = changes;
            values[key] = "flase";
            provider.Refresh();
            current().Value.ShouldBeFalse();
            current().Error!.ShouldContain(key);
            changes.ShouldEqual(changesBeforeInvalidValue + 1);
            tracer.SnapshotRelatedEvents().Any(e =>
                e.Name == "GitConfigOptionsFailure" &&
                (string)e.Metadata["OptionsType"] == optionsType.Name &&
                (string)e.Metadata["FailureCategory"] == "Parse").ShouldBeTrue();

            values[key] = "true";
            provider.Refresh();
            current().Value.ShouldBeTrue();
            readSucceeds = false;
            provider.Refresh();
            current().Value.ShouldBeFalse();
            current().Error.ShouldEqual("The snapshot is unavailable.");
        }

        [TestCase]
        public void ARegistrationWithoutAFailureValueKeepsItsValueWhenTheReadFails()
        {
            using MockTracer tracer = new MockTracer();
            using MockRuntimePolicyOptions options = new MockRuntimePolicyOptions(tracer, "7", "4");
            options.ReadSucceeds = false;
            options.Refresh("8", "5");
            options.Provider.GetStatusCacheOptions().CurrentValue.BackoffTime.ShouldEqual(TimeSpan.FromSeconds(7));
            options.Provider.GetActiveEnumerationOptions().CurrentValue.MaxActiveEnumerations.ShouldEqual(4);
        }

        private static Func<GitConfigFlag> SelectFlag(GitConfigOptionsProvider provider, string key, out Type optionsType)
        {
            switch (key)
            {
                case GVFSConstants.GitConfig.ShowHydrationStatus:
                    optionsType = typeof(HydrationStatusConfig);
                    return () => provider.GetHydrationStatusOptions().CurrentValue;
                case GVFSConstants.GitConfig.TrustPackIndexes:
                    optionsType = typeof(TrustPackIndexesConfig);
                    return () => provider.GetTrustPackIndexesOptions().CurrentValue;
                default:
                    optionsType = typeof(PackfileRecoveryConfig);
                    return () => provider.GetPackfileRecoveryOptions().CurrentValue;
            }
        }

        private static IDisposable? SubscribeToFlag(GitConfigOptionsProvider provider, string key, Action onChange)
        {
            switch (key)
            {
                case GVFSConstants.GitConfig.ShowHydrationStatus:
                    return provider.GetHydrationStatusOptions().OnChange((_, _) => onChange());
                case GVFSConstants.GitConfig.TrustPackIndexes:
                    return provider.GetTrustPackIndexesOptions().OnChange((_, _) => onChange());
                default:
                    return provider.GetPackfileRecoveryOptions().OnChange((_, _) => onChange());
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void InitialReadFailuresUseDefaultsReportSafelyAndRecover(int failure)
        {
            using MockTracer tracer = new MockTracer();
            bool fails = true;
            string sensitive = "PRIVATE" + new string('x', 100_000);
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(Values("9", "nine"));
                    error = fails ? sensitive : null;
                    if (fails && failure == 1)
                    {
                        throw new InvalidOperationException(sensitive);
                    }

                    if (fails && failure == 2)
                    {
                        throw new UnformattableException();
                    }

                    return !fails;
                });
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(6);
            provider.GetOptions<TextOptions>().CurrentValue.Present.ShouldBeFalse();
            provider.LastFailure!.ShouldContain("Read");
            Assert.That(provider.LastFailure!.Length, Is.LessThanOrEqualTo(2100));
            if (failure == 2)
            {
                provider.LastFailure.ShouldContain("exception formatting failed: InvalidOperationException");
            }

            AssertSafeTelemetry(tracer);
            fails = false;
            provider.Refresh();
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(9);
            provider.GetOptions<TextOptions>().CurrentValue.Value.ShouldEqual("nine");
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void InitialLoaderFailureIsIsolatedAndRecovers()
        {
            using MockTracer tracer = new MockTracer();
            bool throws = true;
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(Values("9", "nine"));
                    error = null;
                    return true;
                },
                throwInitial: () => throws);
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(9);
            provider.GetOptions<TextOptions>().CurrentValue.Present.ShouldBeFalse();
            provider.LastFailure!.ShouldContain("Initialize");
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
            throws = false;
            provider.Refresh();
            provider.GetOptions<TextOptions>().CurrentValue.Value.ShouldEqual("nine");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void InitialDeadlineAcceptsCompletedReadsButReportsCancelledReads(bool cancels)
        {
            using MockTracer tracer = new MockTracer();
            bool first = true;
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(Values("9", "nine"));
                    error = null;
                    if (first)
                    {
                        first = false;
                        cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)).ShouldBeTrue();
                        if (cancels)
                        {
                            cancellation.ThrowIfCancellationRequested();
                        }
                    }

                    return true;
                },
                readTimeout: TimeSpan.FromMilliseconds(25));
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(cancels ? 6 : 9);
            if (cancels)
            {
                provider.LastFailure!.ShouldContain("ReadTimeout");
                AssertSafeTelemetry(tracer);
            }
            else
            {
                provider.LastFailure.ShouldBeNull();
                tracer.RelatedWarningEvents.Count.ShouldEqual(0);
            }

            provider.Refresh();
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(9);
        }

        [TestCase]
        public void InvalidInitialValuesKeepRawDetailsBoundedAndLocal()
        {
            using MockTracer tracer = new MockTracer();
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    Dictionary<string, string?> values = Values("PRIVATE" + new string('x', 100_000), "one");
                    values["gvfs.timeout-seconds"] = "4";
                    snapshot = new GitConfigSnapshot(values);
                    error = null;
                    return true;
                });
            provider.GetRetryOptions().CurrentValue.MaxRetries.ShouldEqual(6);
            provider.GetRetryOptions().CurrentValue.Timeout.ShouldEqual(TimeSpan.FromSeconds(4));
            AssertSafeTelemetry(tracer);
            MockTracer.RecordedEvent detail = tracer.SnapshotRelatedEvents().Single(
                entry => entry.Name == "RetryConfig_InvalidInitialSetting");
            detail.Keyword.ShouldEqual(GVFS.Common.Tracing.Keywords.None);
            string errorDetail = (string)detail.Metadata["Error"];
            errorDetail.ShouldContain("PRIVATE");
            Assert.That(errorDetail.Length, Is.LessThanOrEqualTo(2048));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("gvfs.sub\nsection.value")]
        [TestCase("gvfs.bad\"key")]
        [TestCase("gvfs.bad key")]
        public void UnsupportedRegisteredNamesFailBeforeReading(string? name)
        {
            using MockTracer tracer = new MockTracer();
            int reads = 0;
            Assert.Throws<ArgumentException>(() => CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    ++reads;
                    snapshot = GitConfigSnapshot.Empty;
                    error = null;
                    return true;
                },
                textNames: new[] { name! }));
            reads.ShouldEqual(0);
        }

        [TestCase]
        public void DerivedPatternNormalizesCaseAndExcludesNearMatches()
        {
            string pattern = GitConfigSnapshot.CreateGitPattern(new[] { "GVFS.MAX-RETRIES", "gvfs.test-text" });
            System.Text.RegularExpressions.Regex expression = new System.Text.RegularExpressions.Regex(pattern);
            expression.IsMatch("gvfs.max-retries").ShouldBeTrue();
            expression.IsMatch("gvfsXmax-retries").ShouldBeFalse();
            expression.IsMatch("gvfs.max-retries-extra").ShouldBeFalse();
            expression.IsMatch("other.gvfs.max-retries").ShouldBeFalse();
        }

        [TestCase]
        public void OneInitialReadAndRefreshFeedCachedIndependentMonitors()
        {
            using MockTracer tracer = new MockTracer();
            Dictionary<string, string?> values = Values("1", "one");
            int reads = 0;
            string[] requested = Array.Empty<string>();
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    ++reads;
                    requested = (string[])names.Clone();
                    snapshot = new GitConfigSnapshot(values);
                    error = null;
                    return true;
                });
            IOptionsMonitor<RetryConfig> retry = provider.GetRetryOptions();
            IOptionsMonitor<TextOptions> text = provider.GetOptions<TextOptions>();
            provider.GetRetryOptions().ShouldBeSameAs(retry);
            provider.GetOptions<TextOptions>().ShouldBeSameAs(text);
            retry.CurrentValue.MaxRetries.ShouldEqual(1);
            text.CurrentValue.Value.ShouldEqual("one");
            reads.ShouldEqual(1);
            CollectionAssert.AreEquivalent(
                new[] { "gvfs.max-retries", "gvfs.timeout-seconds", "gvfs.read-timeout-seconds", "gvfs.test-text" },
                requested);

            int retryChanges = 0;
            int textChanges = 0;
            using IDisposable? retrySubscription = retry.OnChange((value, name) => ++retryChanges);
            using IDisposable? textSubscription = text.OnChange((value, name) => ++textChanges);
            values["gvfs.max-retries"] = "2";
            provider.Refresh();
            reads.ShouldEqual(2);
            retry.CurrentValue.MaxRetries.ShouldEqual(2);
            retryChanges.ShouldEqual(1);
            textChanges.ShouldEqual(0);

            values["gvfs.test-text"] = "two";
            provider.Refresh();
            reads.ShouldEqual(3);
            retryChanges.ShouldEqual(1);
            textChanges.ShouldEqual(1);
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void InvalidOrThrowingTypeDoesNotBlockAnotherTypesValidUpdate()
        {
            using MockTracer tracer = new MockTracer();
            Dictionary<string, string?> values = Values("1", "one");
            bool throwText = false;
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(values);
                    error = null;
                    return true;
                },
                () => throwText);
            IOptionsMonitor<RetryConfig> retry = provider.GetRetryOptions();
            IOptionsMonitor<TextOptions> text = provider.GetOptions<TextOptions>();
            RetryConfig initial = retry.CurrentValue;

            values["gvfs.max-retries"] = "invalid";
            values["gvfs.test-text"] = "two";
            provider.Refresh();
            retry.CurrentValue.ShouldBeSameAs(initial);
            text.CurrentValue.Value.ShouldEqual("two");
            provider.Refresh();
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);

            values["gvfs.max-retries"] = "2";
            throwText = true;
            provider.Refresh();
            retry.CurrentValue.MaxRetries.ShouldEqual(2);
            text.CurrentValue.Value.ShouldEqual("two");
            provider.LastFailure!.ShouldContain("Parse");
            tracer.RelatedWarningEvents.Count.ShouldEqual(2);
            throwText = false;
            values["gvfs.test-text"] = "three";
            provider.Refresh();
            text.CurrentValue.Value.ShouldEqual("three");
        }

        [TestCase]
        public void SharedReadFailureRetainsEveryTypesAcceptedValue()
        {
            using MockTracer tracer = new MockTracer();
            bool fails = false;
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(Values("1", "one"));
                    error = fails ? "The config file is unavailable." : null;
                    return !fails;
                });
            IOptionsMonitor<RetryConfig> retry = provider.GetRetryOptions();
            IOptionsMonitor<TextOptions> text = provider.GetOptions<TextOptions>();
            RetryConfig acceptedRetry = retry.CurrentValue;
            TextOptions acceptedText = text.CurrentValue;
            int notifications = 0;
            using IDisposable? first = retry.OnChange((value, name) => ++notifications);
            using IDisposable? second = text.OnChange((value, name) => ++notifications);

            fails = true;
            provider.Refresh();
            provider.Refresh();
            retry.CurrentValue.ShouldBeSameAs(acceptedRetry);
            text.CurrentValue.ShouldBeSameAs(acceptedText);
            notifications.ShouldEqual(0);
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void AllValuesArePublishedBeforeNotificationsAndObserverFailuresAreIsolated()
        {
            using MockTracer tracer = new MockTracer();
            Dictionary<string, string?> values = Values("1", "one");
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(values);
                    error = null;
                    return true;
                });
            IOptionsMonitor<RetryConfig> retry = provider.GetRetryOptions();
            IOptionsMonitor<TextOptions> text = provider.GetOptions<TextOptions>();
            string? observedText = null;
            int textChanges = 0;
            using IDisposable? throwing = retry.OnChange((value, name) => throw new InvalidOperationException("Observer failed."));
            using IDisposable? retryObserver = retry.OnChange((value, name) => observedText = text.CurrentValue.Value);
            using IDisposable? textObserver = text.OnChange((value, name) => ++textChanges);

            values["gvfs.max-retries"] = "2";
            values["gvfs.test-text"] = "two";
            provider.Refresh();
            observedText.ShouldEqual("two");
            textChanges.ShouldEqual(1);
            provider.LastFailure!.ShouldContain("Observer");
            tracer.RelatedWarningEvents.Count.ShouldEqual(1);
        }

        [TestCase]
        public void MissingValuelessAndEmptyConfigurationRemainDistinct()
        {
            using MockTracer tracer = new MockTracer();
            Dictionary<string, string?> values = Values("1", null);
            values.Remove("gvfs.test-text");
            using GitConfigOptionsProvider provider = CreateProvider(
                tracer,
                (string[] names, CancellationToken cancellation, out GitConfigSnapshot snapshot, out string? error) =>
                {
                    snapshot = new GitConfigSnapshot(values);
                    error = null;
                    return true;
                });
            IOptionsMonitor<TextOptions> text = provider.GetOptions<TextOptions>();
            text.CurrentValue.Present.ShouldBeFalse();

            values["gvfs.test-text"] = null;
            provider.Refresh();
            text.CurrentValue.Present.ShouldBeTrue();
            text.CurrentValue.Value.ShouldBeNull();
            values["gvfs.test-text"] = string.Empty;
            provider.Refresh();
            text.CurrentValue.Present.ShouldBeTrue();
            text.CurrentValue.Value.ShouldEqual(string.Empty);
            values.Remove("gvfs.test-text");
            provider.Refresh();
            text.CurrentValue.Present.ShouldBeFalse();
        }

        private static Dictionary<string, string?> Values(string retries, string? text) =>
            new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                { "gvfs.max-retries", retries },
                { "gvfs.test-text", text },
            };

        private static GitConfigOptionsProvider CreateProvider(
            MockTracer tracer,
            GitConfigOptionsProvider.TryReadSnapshot read,
            Func<bool>? throwText = null,
            Func<bool>? throwInitial = null,
            TimeSpan? readTimeout = null,
            string[]? textNames = null)
        {
            TextOptions ReadText(GitConfigSnapshot snapshot)
            {
                bool present = snapshot.TryGetValue("gvfs.test-text", out string? value);
                return new TextOptions(present, value);
            }

            GitConfigOptionsMonitor<TextOptions> text = new GitConfigOptionsMonitor<TextOptions>(
                textNames ?? new[] { "GVFS.TEST-TEXT", "GVFS.MAX-RETRIES" },
                new TextOptions(false, null),
                (snapshot, error) =>
                {
                    if (throwInitial?.Invoke() == true)
                    {
                        throw new InvalidOperationException("The initial text loader failed.");
                    }

                    return ReadText(snapshot ?? GitConfigSnapshot.Empty);
                },
                (GitConfigSnapshot snapshot, out TextOptions options, out string? error) =>
                {
                    if (throwText?.Invoke() == true)
                    {
                        throw new InvalidOperationException("The text parser failed.");
                    }

                    options = ReadText(snapshot);
                    error = null;
                    return true;
                },
                (left, right) => left == right);
            return new GitConfigOptionsProvider(
                tracer,
                new GitConfigOptionsRegistration[] { RetryConfig.CreateOptionsRegistration(tracer), text },
                read,
                Timeout.InfiniteTimeSpan,
                readTimeout ?? TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
        }

        private static void AssertSafeTelemetry(MockTracer tracer)
        {
            Assert.That(tracer.TelemetryWarnings.Count, Is.GreaterThanOrEqualTo(1));
            foreach (GVFS.Common.Tracing.EventMetadata warning in tracer.TelemetryWarnings)
            {
                GVFSJsonOptions.Serialize(warning).Contains("PRIVATE").ShouldBeFalse();
                warning.ContainsKey("Exception").ShouldBeFalse();
            }

            foreach (MockTracer.RecordedEvent entry in tracer.SnapshotRelatedEvents())
            {
                if ((entry.Keyword & GVFS.Common.Tracing.Keywords.Telemetry) != 0)
                {
                    GVFSJsonOptions.Serialize(entry.Metadata).Contains("PRIVATE").ShouldBeFalse();
                    entry.Metadata.ContainsKey("Error").ShouldBeFalse();
                }
            }
        }

        private sealed class UnformattableException : Exception
        {
            public override string ToString() => throw new InvalidOperationException("Formatting failed.");
        }

        private sealed record TextOptions(bool Present, string? Value);
    }
}
