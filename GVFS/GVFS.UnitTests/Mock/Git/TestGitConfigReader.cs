#nullable enable

using GVFS.Common.Git;
using GVFS.Common.Tracing;
using NUnit.Framework;
using System;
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

        /// <summary>A reader whose backends both fail; each read reports <paramref name="error"/>.</summary>
        public static GitConfigReader Failing(ITracer? tracer, string error)
        {
            GitConfigReader.TryReadConfigEntries read =
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? readError) =>
                {
                    entries = null;
                    readError = error;
                    return false;
                };
            return new GitConfigReader(tracer, read, read, new Hashtable());
        }

        /// <summary>
        /// A reader whose in-process backend returns <paramref name="values"/>, read at each call.
        /// A null value is a key without a value. The git.exe backend fails the test if it runs.
        /// </summary>
        public static GitConfigReader FromValues(ITracer? tracer, IReadOnlyDictionary<string, string?> values)
        {
            return new GitConfigReader(
                tracer,
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, string?> value in values)
                    {
                        string name = GitConfigSnapshot.NormalizeName(value.Key);
                        if (Array.IndexOf(names, name) >= 0)
                        {
                            if (!entries.TryGetValue(name, out List<string>? list))
                            {
                                list = new List<string>();
                                entries.Add(name, list);
                            }

                            list.Add(value.Value!);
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

        /// <summary>
        /// A reader that lists levels and files with the given backends. A merged read fails the test.
        /// </summary>
        /// <param name="environment">The environment to test. Null selects an empty environment.</param>
        internal static GitConfigReader Listing(
            ITracer tracer,
            GitConfigReader.TryListConfigEntries listWithLibGit2,
            GitConfigReader.TryListConfigEntries listWithGit,
            IDictionary? environment = null)
        {
            GitConfigReader.TryReadConfigEntries failRead =
                (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
                {
                    Assert.Fail("The reader must not read merged config: " + string.Join(", ", names));
                    entries = null;
                    error = null;
                    return false;
                };
            return new GitConfigReader(tracer, failRead, failRead, listWithLibGit2, listWithGit, environment ?? new Hashtable());
        }
    }
}
