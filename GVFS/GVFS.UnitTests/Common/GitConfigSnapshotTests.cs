#nullable enable

using GVFS.Common.Git;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GitConfigSnapshotTests
    {
        [TestCase]
        public void MultivaluesPreserveOrderPresenceAndLastScalarWithoutMutableAliases()
        {
            List<string> values = new List<string> { "first", null!, string.Empty, "last" };
            Dictionary<string, List<string>> entries = new Dictionary<string, List<string>>
            {
                { "gvfs.test-values", values },
                { "gvfs.test-bare", new List<string> { null! } },
                { "gvfs.test-empty", new List<string> { string.Empty } },
                { "gvfs.test-none", new List<string>() },
            };
            GitConfigSnapshot snapshot = GitConfigSnapshot.FromEntries(entries);
            values[0] = "changed";
            values.Clear();
            entries.Clear();

            IReadOnlyList<string?> frozen = snapshot.GetValues("GVFS.TEST-VALUES");
            Assert.That(frozen, Is.EqualTo(new[] { "first", null, string.Empty, "last" }));
            snapshot.TryGetValue("GVFS.TEST-VALUES", out string? last).ShouldBeTrue();
            last.ShouldEqual("last");
            snapshot.TryGetValue("gvfs.test-bare", out string? bare).ShouldBeTrue();
            bare.ShouldBeNull();
            snapshot.TryGetValue("gvfs.test-empty", out string? empty).ShouldBeTrue();
            empty.ShouldEqual(string.Empty);
            snapshot.TryGetValue("gvfs.test-none", out _).ShouldBeFalse();
            snapshot.GetValues("gvfs.absent").Count.ShouldEqual(0);
            Assert.Throws<NotSupportedException>(() => ((IList<string?>)frozen)[0] = "changed");
        }

        [TestCase]
        public void ScalarConstructorCopiesValuesAndRetainsNullPresence()
        {
            Dictionary<string, string?> values = new Dictionary<string, string?>
            {
                { "gvfs.test-value", "original" },
                { "gvfs.test-bare", null },
            };
            GitConfigSnapshot snapshot = new GitConfigSnapshot(values);
            values.Clear();

            snapshot.ReadString("GVFS.TEST-VALUE", out string? value, out string? error).ShouldBeTrue();
            value.ShouldEqual("original");
            error.ShouldBeNull();
            Assert.That(snapshot.GetValues("gvfs.test-value"), Is.EqualTo(new[] { "original" }));
            snapshot.TryGetValue("gvfs.test-bare", out value).ShouldBeTrue();
            value.ShouldBeNull();
            Assert.That(snapshot.GetValues("gvfs.test-bare"), Is.EqualTo(new string?[] { null }));
            snapshot.TryGetValue("gvfs.absent", out value).ShouldBeFalse();
        }

        [TestCase]
        public void SubsectionKeysKeepTheirCaseAndOtherPartsIgnoreIt()
        {
            GitConfigSnapshot snapshot = GitConfigSnapshot.FromEntries(new Dictionary<string, List<string>>
            {
                { "probe.MiXed Sub.key", new List<string> { "mixed" } },
                { "probe.oldsub.key", new List<string> { "old" } },
                { "probe.\u00fc.k", new List<string> { "non-ascii" } },
            });

            snapshot.TryGetValue("PROBE.MiXed Sub.KEY", out string? mixed).ShouldBeTrue();
            mixed.ShouldEqual("mixed");
            snapshot.TryGetValue("probe.mixed sub.key", out _).ShouldBeFalse();
            snapshot.TryGetValue("probe.OldSub.key", out _).ShouldBeFalse();
            snapshot.TryGetValue("Probe.\u00fc.K", out string? nonAscii).ShouldBeTrue();
            nonAscii.ShouldEqual("non-ascii");
        }

        [TestCase("gvfs.a.b.c.key", "gvfs.a.b.c.key")]
        [TestCase("GVFS.Sub.KEY", "gvfs.Sub.key")]
        [TestCase("url.https://example.com/.insteadOf", "url.https://example.com/.insteadof")]
        [TestCase("Probe..Key", "probe..key")]
        [TestCase("probe.a\rb.k", "probe.a\rb.k")]
        public void NamesNormalizeTheSectionAndKeyOnly(string name, string expected)
        {
            GitConfigSnapshot.NormalizeName(name).ShouldEqual(expected);
        }

        [TestCase(".key")]
        [TestCase("section.")]
        [TestCase("section")]
        [TestCase("sec_tion.key")]
        [TestCase("section.1key")]
        [TestCase("section.ke_y")]
        [TestCase("section.sub\nline.key")]
        [TestCase("section.sub\0nul.key")]
        public void InvalidNamesAreRejectedAndReadAsUnset(string name)
        {
            Assert.Throws<ArgumentException>(() => GitConfigSnapshot.NormalizeName(name));
            GitConfigSnapshot.Empty.TryGetValue(name, out _).ShouldBeFalse();
            GitConfigSnapshot.Empty.GetValues(name).Count.ShouldEqual(0);
        }

        [TestCase]
        public void GitPatternsMatchOnlyTheRequestedNamesIncludingRegexCharacters()
        {
            const string Subsection = "a.b*c+(d)|[e]{f}?^$\\ g\u00fc";
            Regex pattern = new Regex(GitConfigSnapshot.CreateGitPattern(new[] { "Probe." + Subsection + ".Key", "gvfs.test" }));

            pattern.IsMatch("probe." + Subsection + ".key").ShouldBeTrue();
            pattern.IsMatch("gvfs.test").ShouldBeTrue();
            pattern.IsMatch("probe.aXb*c+(d)|[e]{f}?^$\\ g\u00fc.key").ShouldBeFalse();
            pattern.IsMatch("probe.abbbc.key").ShouldBeFalse();
            pattern.IsMatch("gvfs.test.extra").ShouldBeFalse();
        }
    }
}
