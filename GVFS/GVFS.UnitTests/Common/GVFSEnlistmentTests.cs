using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System.Collections.Generic;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GVFSEnlistmentTests
    {
        private const string EnlistmentId = "520dcf634ce34065a06abaa4010a256f";
        private const string ReadError = "fatal: bad config line 1 in file .git/config";

        [TestCase]
        public void CanGetEnlistmentId()
        {
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            enlistment.LocalConfigValues.Add(GVFSConstants.GitConfig.EnlistmentId, " " + EnlistmentId + " ");

            enlistment.GetEnlistmentId().ShouldEqual(EnlistmentId);
        }

        [TestCase]
        public void AnUnsetValuelessOrUnreadableEnlistmentIdIsEmpty()
        {
            new MockGVFSEnlistment().GetEnlistmentId().ShouldEqual(string.Empty);

            MockGVFSEnlistment valueless = new MockGVFSEnlistment();
            valueless.LocalConfigValues.Add(GVFSConstants.GitConfig.EnlistmentId, null);
            valueless.GetEnlistmentId().ShouldEqual(string.Empty);

            MockGVFSEnlistment unreadable = new MockGVFSEnlistment();
            unreadable.LocalConfigValues.Add(GVFSConstants.GitConfig.EnlistmentId, EnlistmentId);
            unreadable.LocalConfigReadError = ReadError;
            unreadable.GetEnlistmentId().ShouldEqual(string.Empty);
        }

        [TestCase]
        public void ReadOriginUrlReturnsTheTrimmedLocalValue()
        {
            Enlistment.ReadOriginUrl(CreateReader(" mock://repo \t")).ShouldEqual("mock://repo");
        }

        [TestCase]
        public void ReadOriginUrlReturnsEmptyForAValuelessKey()
        {
            Enlistment.ReadOriginUrl(CreateReader(null)).ShouldEqual(string.Empty);
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ReadOriginUrlThrowsWhenTheKeyIsUnset()
        {
            GitConfigReader reader = TestGitConfigReader.FromLocalValues(null, new Dictionary<string, string>());

            InvalidRepoException exception = Assert.Throws<InvalidRepoException>(() => Enlistment.ReadOriginUrl(reader));

            exception.Message.ShouldContain("remote 'origin' is not configured");
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ReadOriginUrlThrowsTheErrorButNotTheValueWhenTheReadFails()
        {
            GitConfigReader reader = TestGitConfigReader.FromLocalValues(
                null,
                new Dictionary<string, string> { { "remote.origin.url", "mock://user:secret@repo" } },
                ReadError);

            InvalidRepoException exception = Assert.Throws<InvalidRepoException>(() => Enlistment.ReadOriginUrl(reader));

            exception.Message.ShouldEqual("Could not get origin url. git error: " + ReadError);
        }

        private static GitConfigReader CreateReader(string originUrl)
        {
            return TestGitConfigReader.FromLocalValues(null, new Dictionary<string, string> { { "remote.origin.url", originUrl } });
        }
    }
}
