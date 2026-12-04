using GVFS.CommandLine;
using GVFS.Common.NamedPipes;
using GVFS.Common.Prefetch;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;

namespace GVFS.UnitTests.CommandLine
{
    [TestFixture]
    public class PrefetchVerbTests
    {
        [TestCase("--objects", "abc", "--commits")]
        [TestCase("--objects", "abc", "--files", "file.txt")]
        [TestCase("--objects-list", "objects.txt", "--folders-list", "folders.txt")]
        [TestCase("--stdin-objects-list", "--stdin-files-list")]
        [TestCase("--stdin-objects-list", "--hydrate")]
        [TestCase("--commit-depth", "0")]
        [TestCase("--commit-depth", "1", "--files", "file.txt")]
        [TestCase("--objects", "abc", "--commit-depth", "-1")]
        public void ParserRejectsInvalidObjectOptionCombinations(params string[] arguments)
        {
            Assert.That(PrefetchVerb.CreateCommand().Parse(arguments).Errors, Is.Not.Empty);
        }

        [TestCase("--objects", "abc")]
        [TestCase("--objects-list", "objects.txt", "--commit-depth", "0")]
        [TestCase("--stdin-objects-list", "--commit-depth", "2")]
        [TestCase("--objects", "abc", "--objects-list", "objects.txt", "--stdin-objects-list")]
        [TestCase("--files", "file.txt")]
        [TestCase("--commits")]
        public void ParserAcceptsSupportedPrefetchModes(params string[] arguments)
        {
            Assert.That(PrefetchVerb.CreateCommand().Parse(arguments).Errors, Is.Empty);
        }

        [Test]
        public void ObjectListDoesNotApplyPathFormatting()
        {
            string objectId = new string('a', 40);
            List<string> objects = new List<string>();
            Assert.That(
                BlobPrefetcher.TryLoadObjectList(
                    new MockGVFSEnlistment(), " " + objectId.ToUpperInvariant() + " ;" + objectId, null, objects, false, out string error),
                Is.True, error);
            Assert.That(objects, Is.EqualTo(new[] { objectId }));
        }

        [TestCase("")]
        [TestCase("HEAD")]
        [TestCase("abc123")]
        [TestCase("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/")]
        public void ObjectListRejectsInvalidIds(string input)
        {
            Assert.That(
                BlobPrefetcher.TryLoadObjectList(new MockGVFSEnlistment(), input, null, new List<string>(), false, out string error),
                Is.False);
            Assert.That(error, Is.Not.Empty);
        }

        [Test]
        public void ObjectPrefetchMessagesRoundTripWithDepthAndCounts()
        {
            NamedPipeMessages.PrefetchObjects.Request request = new NamedPipeMessages.PrefetchObjects.Request
            {
                ObjectIds = new List<string> { new string('a', 40) },
                CommitDepth = 3,
            };
            NamedPipeMessages.Message message = request.CreateMessage();
            Assert.That(message.Header, Is.EqualTo("PrefetchObjects"));
            NamedPipeMessages.PrefetchObjects.Request parsed = NamedPipeMessages.PrefetchObjects.Request.FromMessage(message);
            Assert.That(parsed.ObjectIds, Is.EqualTo(request.ObjectIds));
            Assert.That(parsed.CommitDepth, Is.EqualTo(3));
            Assert.That(parsed.TryValidate(out _, out _), Is.True);

            NamedPipeMessages.PrefetchObjects.Response response = new NamedPipeMessages.PrefetchObjects.Response
            {
                Success = true,
                AlreadyCachedCount = 1,
            };
            Assert.That(response.CreateMessage().Header, Is.EqualTo("PrefetchObjectsComplete"));
            Assert.That(NamedPipeMessages.PrefetchObjects.Response.FromMessage(response.CreateMessage()).AlreadyCachedCount, Is.EqualTo(1));
        }

        [TestCase(-1, false)]
        [TestCase(0, true)]
        [TestCase(2, true)]
        public void ObjectPrefetchRequestValidatesDepth(int depth, bool expectedValid)
        {
            NamedPipeMessages.PrefetchObjects.Request request = new NamedPipeMessages.PrefetchObjects.Request
            {
                ObjectIds = new List<string> { new string('a', 40) },
                CommitDepth = depth,
            };
            Assert.That(request.TryValidate(out _, out string error), Is.EqualTo(expectedValid));
            Assert.That(string.IsNullOrEmpty(error), Is.EqualTo(expectedValid));
        }

        [Test]
        public void ObjectPrefetchRequestRejectsMissingIds()
        {
            NamedPipeMessages.PrefetchObjects.Request request = new NamedPipeMessages.PrefetchObjects.Request();
            Assert.That(request.TryValidate(out _, out string error), Is.False);
            Assert.That(error, Is.Not.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClonePrefetchContextIsOptIn(bool fromClone)
        {
            const string EnlistmentRoot = @"mock:\repo with spaces";
            const string LogFilePath = @"mock:\repo with spaces\.gvfs\logs\gvfs_prefetch.log";
            using (StringWriter output = new StringWriter())
            using (MockTracer tracer = new MockTracer())
            {
                PrefetchVerb verb = new PrefetchVerb { FromClone = fromClone, Output = output };
                string title = "Original title";
                verb.WriteClonePrefetchContext(tracer, EnlistmentRoot, LogFilePath, value => title = value);
                Assert.That(tracer.RelatedWarningEvents, Is.Empty);
                if (fromClone)
                {
                    Assert.That(title, Is.EqualTo("VFS for Git: history prefetch - " + EnlistmentRoot));
                    Assert.That(output.ToString(), Does.Contain("Repository: " + EnlistmentRoot));
                    Assert.That(output.ToString(), Does.Contain("Prefetch client process ID: " + Environment.ProcessId));
                    Assert.That(output.ToString(), Does.Contain("builds local pack indexes"));
                    Assert.That(output.ToString(), Does.Contain("After mount succeeds, you can use the repository while prefetch runs."));
                    Assert.That(output.ToString(), Does.Contain("gvfs prefetch --commits"));
                    Assert.That(output.ToString(), Does.Contain("Log: " + LogFilePath));
                    Assert.That(output.ToString(), Does.Not.Contain("If the mount performs this prefetch"));
                }
                else
                {
                    Assert.That(output.ToString(), Is.Empty);
                    Assert.That(title, Is.EqualTo("Original title"));
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ClonePrefetchContextContinuesAfterTitleFailure(bool accessDenied)
        {
            using (StringWriter output = new StringWriter())
            using (MockTracer tracer = new MockTracer())
            {
                PrefetchVerb verb = new PrefetchVerb { FromClone = true, Output = output };
                Exception failure = accessDenied
                    ? new UnauthorizedAccessException("Console title access denied")
                    : new IOException("Console title unavailable");

                verb.WriteClonePrefetchContext(
                    tracer,
                    @"mock:\repo",
                    @"mock:\repo\.gvfs\logs\gvfs_prefetch.log",
                    _ => throw failure);

                Assert.That(tracer.RelatedWarningEvents, Has.Count.EqualTo(1));
                Assert.That(tracer.RelatedWarningEvents[0], Does.Contain(failure.GetType().FullName));
                Assert.That(tracer.RelatedWarningEvents[0], Does.Contain(failure.Message));
                Assert.That(tracer.RelatedWarningEvents[0], Does.Contain(nameof(PrefetchVerb.WriteClonePrefetchContext)));
                Assert.That(output.ToString(), Does.Contain(@"Repository: mock:\repo"));
                Assert.That(output.ToString(), Does.Contain("gvfs prefetch --commits"));
            }
        }
    }
}
