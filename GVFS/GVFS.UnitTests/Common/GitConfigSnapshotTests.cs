#nullable enable

using GVFS.Common.Git;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;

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
    }
}
