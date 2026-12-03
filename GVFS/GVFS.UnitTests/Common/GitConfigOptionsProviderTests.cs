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
using System.Threading;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GitConfigOptionsProviderTests
    {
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
            tracer.RelatedErrorEvents.Count.ShouldEqual(0);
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
            Func<bool>? throwText = null)
        {
            TextOptions ReadText(GitConfigSnapshot snapshot)
            {
                bool present = snapshot.TryGetValue("gvfs.test-text", out string? value);
                return new TextOptions(present, value);
            }

            GitConfigOptionsMonitor<TextOptions> text = new GitConfigOptionsMonitor<TextOptions>(
                new[] { "gvfs.test-text", "gvfs.max-retries" },
                new TextOptions(false, null),
                (snapshot, error) => ReadText(snapshot ?? GitConfigSnapshot.Empty),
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
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(2),
                loadInitial: true);
        }

        private sealed record TextOptions(bool Present, string? Value);
    }
}
