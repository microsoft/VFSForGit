using System.Collections.Generic;
using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.Mount;
using NUnit.Framework;

namespace GVFS.CommandLine.Tests
{
    [TestFixture]
    public class SharedEnlistmentIdTests
    {
        private const string PrimaryEnlistmentId = "520dcf634ce34065a06abaa4010a256f";

        [TestCase(" " + PrimaryEnlistmentId + " ", true)]
        [TestCase("0123456789abcdef0123456789abcdef", false)]
        [TestCase(null, false)]
        public void TheSharedLocalValueIsComparedWithThePrimaryId(string sharedValue, bool expectedMatch)
        {
            GitConfigReader reader = CreateReader(
                new Dictionary<string, List<string>> { { GVFSConstants.GitConfig.EnlistmentId, new List<string> { sharedValue } } },
                error: null);

            Assert.That(InProcessMount.TryCheckSharedEnlistmentId(reader, PrimaryEnlistmentId, out bool matches, out string error), Is.True, error);
            Assert.That(matches, Is.EqualTo(expectedMatch));
        }

        [TestCase]
        public void AnUnsetSharedValueDoesNotMatch()
        {
            GitConfigReader reader = CreateReader(new Dictionary<string, List<string>>(), error: null);

            Assert.That(InProcessMount.TryCheckSharedEnlistmentId(reader, PrimaryEnlistmentId, out bool matches, out string error), Is.True, error);
            Assert.That(matches, Is.False);
        }

        [TestCase]
        public void AReadFailureReturnsTheError()
        {
            GitConfigReader reader = CreateReader(entries: null, error: "fatal: bad config line 1 in file .git/config");

            Assert.That(InProcessMount.TryCheckSharedEnlistmentId(reader, PrimaryEnlistmentId, out bool matches, out string error), Is.False);
            Assert.That(matches, Is.False);
            Assert.That(error, Is.EqualTo("fatal: bad config line 1 in file .git/config"));
        }

        /// <summary>
        /// A reader whose local level lists <paramref name="entries"/>, or whose backends both fail with
        /// <paramref name="error"/>. A merged read or a read of another level fails the test.
        /// </summary>
        private static GitConfigReader CreateReader(Dictionary<string, List<string>> entries, string error)
        {
            GitConfigReader.TryReadConfigEntries failRead =
                (string[] names, System.Threading.CancellationToken cancellation, out Dictionary<string, List<string>> readEntries, out string readError) =>
                {
                    Assert.Fail("The reader must not read merged config.");
                    readEntries = null;
                    readError = null;
                    return false;
                };
            GitConfigReader.TryListConfigEntries list =
                (GitConfigScope? scope, string configFile, out Dictionary<string, List<string>> listed, out string listError) =>
                {
                    Assert.That(scope, Is.EqualTo(GitConfigScope.Local));
                    Assert.That(configFile, Is.Null);
                    listed = entries;
                    listError = error;
                    return entries != null;
                };
            return new GitConfigReader(NullTracer.Instance, failRead, failRead, list, list, new System.Collections.Hashtable());
        }
    }
}
