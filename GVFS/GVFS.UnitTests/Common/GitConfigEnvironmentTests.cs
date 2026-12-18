#nullable enable

using GVFS.Common.Git;
using GVFS.Tests.Should;
using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace GVFS.UnitTests.Common
{
    // The expected values and errors are the output of git.exe 2.56 for the same environment, except
    // that the errors do not repeat a value or a key that can contain credentials.
    [TestFixture]
    public class GitConfigEnvironmentTests
    {
        private const string Bogus = "bogus format in GIT_CONFIG_PARAMETERS";

        [TestCase("'a.b'='c'", "a.b=c")]
        [TestCase("'a.b=c=d'", "a.b=c=d")]
        [TestCase("'a.b'", "a.b")]
        [TestCase("'a.b'=", "a.b")]
        [TestCase("'a.b'=''", "a.b=")]
        [TestCase("'a.b'='c d'", "a.b=c d")]
        [TestCase("'a.b'='it'\\''s'\\!'x' 'a.b'='2'", "a.b=it's!x", "a.b=2")]
        [TestCase("'a.b'='1'\t'a.b'='2'\n 'a.b'", "a.b=1", "a.b=2", "a.b")]
        [TestCase("'Section.Sub=X.Key'='v'", "section.Sub=X.key=v")]
        [TestCase("'A.MiXeD Sub.KEY'='v'", "a.MiXeD Sub.key=v")]
        [TestCase("'a.caf\u00e9.b'='\u65e5\u672c'", "a.caf\u00e9.b=\u65e5\u672c")]
        [TestCase("'alias..co'='status'", "alias..co=status")]
        [TestCase("")]
        public void ParametersFollowGitParsing(string parameters, params string[] expected)
        {
            GitConfigEnvironment.TryGetEntries(
                new Hashtable { { "GIT_CONFIG_PARAMETERS", parameters } },
                out List<KeyValuePair<string, string?>> entries,
                out string? error).ShouldBeTrue(error);

            Assert.That(Describe(entries), Is.EqualTo(expected));
        }

        [TestCase(" 'a.b'='c'", Bogus)]
        [TestCase("'a.b'='1'\v'a.b'='2'", Bogus)]
        [TestCase("a.b=c", Bogus)]
        [TestCase("'a.b'='c", Bogus)]
        [TestCase("'a.b'=c", Bogus)]
        [TestCase("'a.b'='c'x", Bogus)]
        [TestCase("'a.b'x", Bogus)]
        [TestCase("'=c'", "bogus config parameter without a key")]
        [TestCase("''='c'", "empty config key")]
        [TestCase("'ab'='c'", "key does not contain a section: ab")]
        [TestCase("'user:token@example'='c'", "key does not contain a section: <redacted>")]
        [TestCase("'.ab'='c'", "key does not contain a section: .ab")]
        [TestCase("'a.'='c'", "key does not contain variable name: a.")]
        [TestCase("'a.1b'='c'", "invalid key: a.1b")]
        [TestCase("'a_b.c'='d'", "invalid key: a_b.c")]
        [TestCase("'a.b\nc.d'='e'", "invalid key (newline): a.b\nc.d")]
        public void ParametersThatGitCannotParseFail(string parameters, string expectedError)
        {
            GitConfigEnvironment.TryGetEntries(
                new Hashtable { { "GIT_CONFIG_PARAMETERS", parameters } },
                out _,
                out string? error).ShouldBeFalse();

            error.ShouldEqual("Unable to parse command-line config: " + expectedError);
        }

        [TestCase]
        public void CountEntriesComeBeforeParameters()
        {
            GitConfigEnvironment.TryGetEntries(
                new Hashtable
                {
                    { "GIT_CONFIG_PARAMETERS", "'a.b'='p'" },
                    { "git_config_count", "2" },
                    { "GIT_CONFIG_KEY_0", "a.b" },
                    { "GIT_CONFIG_VALUE_0", "1" },
                    { "GIT_CONFIG_KEY_1", "A.B" },
                    { "GIT_CONFIG_VALUE_1", string.Empty },
                    { "GIT_CONFIG_KEY_2", "a.b" },
                    { "GIT_CONFIG_VALUE_2", "not counted" },
                },
                out List<KeyValuePair<string, string?>> entries,
                out string? error).ShouldBeTrue(error);

            Assert.That(Describe(entries), Is.EqualTo(new[] { "a.b=1", "a.b=", "a.b=p" }));
        }

        [TestCase("", 0)]
        [TestCase(" 1", 1)]
        [TestCase("+1", 1)]
        [TestCase("-0", 0)]
        public void CountsThatStrtoulAcceptsAreRead(string count, int expectedEntries)
        {
            GitConfigEnvironment.TryGetEntries(
                new Hashtable { { "GIT_CONFIG_COUNT", count }, { "GIT_CONFIG_KEY_0", "a.b" }, { "GIT_CONFIG_VALUE_0", "1" } },
                out List<KeyValuePair<string, string?>> entries,
                out string? error).ShouldBeTrue(error);

            entries.Count.ShouldEqual(expectedEntries);
        }

        [TestCase("x", "bogus count in GIT_CONFIG_COUNT")]
        [TestCase("1 ", "bogus count in GIT_CONFIG_COUNT")]
        [TestCase(" ", "bogus count in GIT_CONFIG_COUNT")]
        [TestCase("0x1", "bogus count in GIT_CONFIG_COUNT")]
        [TestCase("-1", "too many entries in GIT_CONFIG_COUNT")]
        [TestCase("2147483648", "too many entries in GIT_CONFIG_COUNT")]
        [TestCase("4294967296", "too many entries in GIT_CONFIG_COUNT")]
        [TestCase("2", "missing config key GIT_CONFIG_KEY_1")]
        public void CountsThatGitRejectsFail(string count, string expectedError)
        {
            GitConfigEnvironment.TryGetEntries(
                new Hashtable { { "GIT_CONFIG_COUNT", count }, { "GIT_CONFIG_KEY_0", "a.b" }, { "GIT_CONFIG_VALUE_0", "1" } },
                out _,
                out string? error).ShouldBeFalse();

            error.ShouldEqual("Unable to parse command-line config: " + expectedError);
        }

        [TestCase]
        public void ACountEntryWithoutAValueOrAValidKeyFails()
        {
            GitConfigEnvironment.TryGetEntries(
                new Hashtable { { "GIT_CONFIG_COUNT", "1" }, { "GIT_CONFIG_KEY_0", "a.b" } },
                out _,
                out string? error).ShouldBeFalse();
            error.ShouldEqual("Unable to parse command-line config: missing config value GIT_CONFIG_VALUE_0");

            GitConfigEnvironment.TryGetEntries(
                new Hashtable { { "GIT_CONFIG_COUNT", "1" }, { "GIT_CONFIG_KEY_0", "ab" }, { "GIT_CONFIG_VALUE_0", "1" } },
                out _,
                out error).ShouldBeFalse();
            error.ShouldEqual("Unable to parse command-line config: key does not contain a section: ab");
        }

        [TestCase]
        public void AnEnvironmentWithoutConfigHasNoEntries()
        {
            GitConfigEnvironment.TryGetEntries(
                new Hashtable { { "PATH", "C:\\bin" }, { "GIT_CONFIG_KEY_0", "a.b" }, { "GIT_CONFIG_VALUE_0", "1" } },
                out List<KeyValuePair<string, string?>> entries,
                out string? error).ShouldBeTrue(error);

            entries.Count.ShouldEqual(0);
        }

        [TestCase("", false)]
        [TestCase("TRUE", true)]
        [TestCase("Yes", true)]
        [TestCase("on", true)]
        [TestCase("off", false)]
        [TestCase("No", false)]
        [TestCase("false", false)]
        [TestCase("0", false)]
        [TestCase("5", true)]
        [TestCase(" 1", true)]
        [TestCase("1k", true)]
        [TestCase("0x10", true)]
        public void BooleanValuesFollowGit(string value, bool expected)
        {
            GitConfigEnvironment.TryParseBool(value, out bool result).ShouldBeTrue();
            result.ShouldEqual(expected);
        }

        [TestCase("maybe")]
        [TestCase("1 ")]
        [TestCase("2147483648")]
        public void BooleanValuesThatGitRejectsFail(string value)
        {
            GitConfigEnvironment.TryParseBool(value, out _).ShouldBeFalse();
        }

        [TestCase(null, null, new[] { 1 })]
        [TestCase("C:\\global", null, new[] { 1, 3 })]
        [TestCase("/dev/null", null, new[] { 1, 3, 4 })]
        [TestCase(null, "/dev/null", new[] { 1, 2 })]
        [TestCase(null, "C:\\system", new[] { 1 })]
        public void LevelsGitDoesNotReadFollowTheFileSelection(string? global, string? system, int[] expectedLevels)
        {
            Hashtable environment = new Hashtable();
            if (global != null)
            {
                environment["GIT_CONFIG_GLOBAL"] = global;
            }

            if (system != null)
            {
                environment["GIT_CONFIG_SYSTEM"] = system;
            }

            int levels = GitConfigEnvironment.GetLevelsGitDoesNotRead(environment);

            Assert.That(Enumerable.Range(0, 8).Where(level => (levels & (1 << level)) != 0), Is.EqualTo(expectedLevels));
        }

        private static string[] Describe(List<KeyValuePair<string, string?>> entries)
        {
            return entries.Select(entry => entry.Value == null ? entry.Key : entry.Key + "=" + entry.Value).ToArray();
        }
    }
}
