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
    /// environment, so that the backend choice and the GIT_CONFIG_COUNT and GIT_CONFIG_PARAMETERS
    /// entries do not depend on the test process. libgit2 still selects config files from the process
    /// environment; use <see cref="IsolatedLibGit2Config"/> to control it.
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

        /// <summary>
        /// A reader whose in-process backend returns <paramref name="values"/>, read at each call.
        /// A null value is a key without a value. The git.exe backend fails the test if it runs.
        /// </summary>
        public static GitConfigReader FromValues(ITracer? tracer, IReadOnlyDictionary<string, string?> values)
        {
            return new GitConfigReader(tracer, ReadValues(values), UnexpectedGitRead, new Hashtable());
        }

        /// <summary>
        /// A reader whose merged reads return <paramref name="values"/> and whose local level lists
        /// <paramref name="localValues"/>, each read at each call. A null value is a key without a value.
        /// When <paramref name="error"/> or <paramref name="localError"/> is set, the merged or local
        /// reads fail with it.
        /// </summary>
        public static GitConfigReader FromMergedAndLocalValues(
            ITracer? tracer,
            IReadOnlyDictionary<string, string?> values,
            string? error,
            IReadOnlyDictionary<string, string?> localValues,
            string? localError)
        {
            GitConfigReader.TryListConfigEntries list = ListLocalValues(localValues, localError);
            return error == null
                ? new GitConfigReader(tracer, ReadValues(values), UnexpectedGitRead, list, list, new Hashtable())
                : new GitConfigReader(tracer, FailRead(error), FailRead(error), list, list, new Hashtable());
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

        /// <summary>
        /// A reader whose local level is <paramref name="localValues"/>, read at each call. When
        /// <paramref name="error"/> is set, both backends fail with it. A merged read, a file listing,
        /// or a listing of another level fails the test.
        /// </summary>
        public static GitConfigReader FromLocalValues(ITracer? tracer, IReadOnlyDictionary<string, string?> localValues, string? error = null)
        {
            GitConfigReader.TryListConfigEntries list = ListLocalValues(localValues, error);
            return Listing(tracer ?? NullTracer.Instance, list, list);
        }

        private static bool UnexpectedGitRead(string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error)
        {
            Assert.Fail("The reader must not read with git.exe: " + string.Join(", ", names));
            entries = null;
            error = null;
            return false;
        }

        private static GitConfigReader.TryReadConfigEntries FailRead(string error)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? readError) =>
            {
                entries = null;
                readError = error;
                return false;
            };
        }

        private static GitConfigReader.TryReadConfigEntries ReadValues(IReadOnlyDictionary<string, string?> values)
        {
            return (string[] names, CancellationToken cancellation, out Dictionary<string, List<string>>? entries, out string? error) =>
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
            };
        }

        /// <summary>Lists <paramref name="localValues"/> as the local level. A null value is a key without a value.</summary>
        private static GitConfigReader.TryListConfigEntries ListLocalValues(IReadOnlyDictionary<string, string?> localValues, string? error)
        {
            return (GitConfigScope? scope, string? configFile, out Dictionary<string, List<string>>? entries, out string? listError) =>
            {
                Assert.That(configFile, Is.Null, "The reader must not list a file.");
                Assert.That(scope, Is.EqualTo(GitConfigScope.Local), "The reader must list only the local level.");
                entries = null;
                listError = error;
                if (error != null)
                {
                    return false;
                }

                entries = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string?> value in localValues)
                {
                    entries.Add(GitConfigSnapshot.NormalizeName(value.Key), new List<string> { value.Value! });
                }

                return true;
            };
        }
    }
}
