using GVFS.Common.Git;
using NUnit.Framework;
using System.Collections.Generic;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GitConfigSnapshotBoolTests
    {
        [TestCase(null, true)]
        [TestCase("", false)]
        [TestCase("true", true)]
        [TestCase("YeS", true)]
        [TestCase("ON", true)]
        [TestCase("false", false)]
        [TestCase("No", false)]
        [TestCase("OFF", false)]
        [TestCase("2", true)]
        [TestCase("-2", true)]
        [TestCase("+0", false)]
        [TestCase("-0", false)]
        [TestCase("0x10", true)]
        [TestCase("010", true)]
        [TestCase("1k", true)]
        [TestCase("0G", false)]
        [TestCase(" 1", true)]
        [TestCase("2147483647", true)]
        [TestCase("-2147483648", true)]
        [TestCase("-2g", true)]
        public void GitBooleanShapesKeepTheirMeaning(string raw, bool expected)
        {
            GitConfigSnapshot snapshot = new GitConfigSnapshot(new Dictionary<string, string> { ["gvfs.log-rotation"] = raw });
            Assert.That(snapshot.TryGetBool("gvfs.log-rotation", out bool? value, out string error), Is.True);
            Assert.That(value, Is.EqualTo(expected));
            Assert.That(error, Is.Null);
        }

        [TestCase("invalid")]
        [TestCase("k")]
        [TestCase("0xk")]
        [TestCase(" true ")]
        [TestCase("1 ")]
        [TestCase("08")]
        [TestCase("0x")]
        [TestCase("+")]
        [TestCase("1.0")]
        [TestCase("2147483648")]
        [TestCase("-2147483649")]
        [TestCase("2g")]
        [TestCase("2147483647k")]
        [TestCase("9223372036854775807")]
        [TestCase("-9223372036854775808")]
        [TestCase("\u4e2d")]
        public void InvalidBooleansDoNotBecomeFalseOrExposeRawValues(string raw)
        {
            GitConfigSnapshot snapshot = new GitConfigSnapshot(new Dictionary<string, string> { ["gvfs.log-rotation"] = raw });
            Assert.That(snapshot.TryGetBool("gvfs.log-rotation", out bool? value, out string error), Is.False);
            Assert.That(value, Is.Null);
            Assert.That(error, Is.EqualTo("Invalid boolean value for 'gvfs.log-rotation'."));
        }

        [TestCase]
        public void AnUnsetBooleanStaysDistinctFromAnExplicitEmptyValue()
        {
            Assert.That(GitConfigSnapshot.Empty.TryGetBool("gvfs.log-rotation", out bool? value, out string error), Is.True);
            Assert.That(value, Is.Null);
            Assert.That(error, Is.Null);
        }
    }
}
