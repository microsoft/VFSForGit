#nullable enable

using GVFS.Common.Git;
using GVFS.Common.Tracing;
using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;
using System.Threading;

namespace GVFS.UnitTests.Mock.Git
{
    /// <summary>
    /// Creates <see cref="GitConfigReader"/> instances that read with the real libgit2 and an empty
    /// environment, so that the result does not depend on the GIT_CONFIG* variables of the test process.
    /// </summary>
    public static class TestGitConfigReader
    {
        /// <summary>A reader whose git.exe backend fails the test if it runs.</summary>
        public static GitConfigReader LibGit2Only(ITracer tracer, string workingDirectoryRoot)
        {
            return new GitConfigReader(
                tracer,
                GitConfigReader.CreateLibGit2Backend(tracer, workingDirectoryRoot, readWithoutRepository: true),
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    Assert.Fail("The reader must not read with git.exe: " + string.Join(", ", names));
                    entries = null;
                    error = null;
                    return false;
                },
                new Hashtable());
        }

        /// <summary>A reader whose git.exe backend fails with <paramref name="gitError"/>.</summary>
        public static GitConfigReader LibGit2ThenFailingGit(ITracer tracer, string workingDirectoryRoot, string gitError)
        {
            return new GitConfigReader(
                tracer,
                GitConfigReader.CreateLibGit2Backend(tracer, workingDirectoryRoot, readWithoutRepository: true),
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    entries = null;
                    error = gitError;
                    return false;
                },
                new Hashtable());
        }
    }
}
