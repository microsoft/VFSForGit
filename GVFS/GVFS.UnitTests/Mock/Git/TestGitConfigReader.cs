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
    /// Creates readers with an empty environment, independent of the test process's GIT_CONFIG* variables.
    /// </summary>
    public static class TestGitConfigReader
    {
        public static GitConfigReader FromValues(ITracer tracer, IReadOnlyDictionary<string, string> values)
        {
            return new GitConfigReader(
                tracer,
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    entries = new Dictionary<string, List<string>>();
                    foreach (string name in names)
                    {
                        if (values.TryGetValue(name, out string? value))
                        {
                            entries.Add(name, new List<string> { value });
                        }
                    }

                    error = null;
                    return true;
                },
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    Assert.Fail("The reader must not read with git.exe: " + string.Join(", ", names));
                    entries = null;
                    error = null;
                    return false;
                },
                new Hashtable());
        }

        /// <summary>A reader whose git.exe backend fails the test if it runs.</summary>
        public static GitConfigReader LibGit2Only(ITracer tracer, string workingDirectoryRoot)
        {
            return new GitConfigReader(
                tracer,
                GitConfigReader.CreateLibGit2Backend(tracer, workingDirectoryRoot, requiresRepository: false),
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
                GitConfigReader.CreateLibGit2Backend(tracer, workingDirectoryRoot, requiresRepository: false),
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
