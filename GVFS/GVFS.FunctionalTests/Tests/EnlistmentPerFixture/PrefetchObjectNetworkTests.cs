using GVFS.FunctionalTests.Tools;
using GVFS.Tests.Should;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.FunctionalTests.Tests.EnlistmentPerFixture
{
    [TestFixture]
    [NonParallelizable]
    public class PrefetchObjectNetworkTests
    {
        [TestCase("commit", 0, false, false)]
        [TestCase("tree", 0, false, false)]
        [TestCase("blob", 0, false, false)]
        [TestCase("tag", 0, false, false)]
        [TestCase("combined", 0, false, false)]
        [TestCase("commit", 1, true, false)]
        [TestCase("commit", 2, false, false)]
        [TestCase("missing-pack-root", 1, false, false)]
        [TestCase("commit", 0, false, true)]
        public async Task PrefetchStoresOnlyTheRequestedObjectScope(string kind, int depth, bool seedCommit, bool unexpectedPack)
        {
            string root = GVFSFunctionalTestEnlistment.GetUniqueEnlistmentRoot();
            Directory.CreateDirectory(root);
            string source = Path.Combine(root, "source");
            string destination = Path.Combine(root, "clone");
            string cache = Path.Combine(root, "cache");
            string globalConfig = Path.Combine(root, "global.config");
            File.WriteAllText(globalConfig, "[gvfs]\noptimistic-clone-checkout = true\nmax-retries = 0\nprefetch-offload = false\n");
            Dictionary<string, string> environment = new Dictionary<string, string>
            {
                { "GIT_CONFIG_GLOBAL", globalConfig },
                { "GIT_CONFIG_NOSYSTEM", "1" },
                { "GIT_NO_LAZY_FETCH", "1" },
                { "HOME", root },
            };
            using CancellationTokenSource cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            using TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            Task server = null;
            try
            {
                GitProcess.InvokeProcess(root, $"init \"{source}\"", environment).ExitCode.ShouldEqual(0);
                File.WriteAllText(Path.Combine(source, ".gitattributes"), "* -text\n");
                File.WriteAllText(Path.Combine(source, "first.txt"), "first\n");
                Commit(source, environment);
                string initialCommit = GitProcess.Invoke(source, "rev-parse HEAD").Trim();

                listener.Start();
                string endpoint = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
                const string CacheKey = "object-prefetch";
                string objects = Path.Combine(cache, CacheKey, "gitObjects");
                Directory.CreateDirectory(objects);
                File.WriteAllText(
                    Path.Combine(cache, "mapping.dat"),
                    "A {\"Key\":\"GVFS_LocalCache_MappingVersion\",\"Value\":\"1\"}\r\n" +
                    $"A {{\"Key\":\"{endpoint}\",\"Value\":\"{CacheKey}\"}}\r\n");
                foreach (string directory in Directory.GetDirectories(Path.Combine(source, ".git", "objects")))
                {
                    if (Path.GetFileName(directory).Length == 2)
                    {
                        Directory.CreateDirectory(Path.Combine(objects, Path.GetFileName(directory)));
                        foreach (string file in Directory.GetFiles(directory))
                        {
                            File.Copy(file, Path.Combine(objects, Path.GetFileName(directory), Path.GetFileName(file)));
                        }
                    }
                }

                Directory.CreateDirectory(Path.Combine(source, "new", "nested"));
                File.WriteAllText(Path.Combine(source, "new", "nested", "second.txt"), "second\n");
                Commit(source, environment);
                GitProcess.InvokeProcess(source, "-c core.hooksPath=NUL -c user.name=Test -c user.email=test@example.com tag -a target -m target", environment)
                    .ExitCode.ShouldEqual(0);
                string commit = GitProcess.Invoke(source, "rev-parse HEAD").Trim();
                string tree = GitProcess.Invoke(source, "rev-parse HEAD^{tree}").Trim();
                string nestedTree = GitProcess.Invoke(source, "rev-parse HEAD:new/nested").Trim();
                string blob = GitProcess.Invoke(source, "rev-parse HEAD:new/nested/second.txt").Trim();
                string tag = GitProcess.Invoke(source, "rev-parse refs/tags/target").Trim();
                string requestedId = kind == "tree" ? tree : kind == "blob" ? blob : kind == "tag" ? tag : commit;
                string expansionRoot = kind == "missing-pack-root" ? initialCommit : "HEAD";
                string[] expandedIds = GitProcess.Invoke(source, "rev-list --objects --no-object-names --filter=blob:none " + expansionRoot)
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                using MemoryStream packInput = new MemoryStream(Encoding.ASCII.GetBytes(string.Join("\n", expandedIds) + "\n"));
                string packPrefix = Path.Combine(root, "response");
                ProcessResult packed = GitProcess.InvokeProcess(source, $"pack-objects \"{packPrefix}\"", environment, packInput);
                packed.ExitCode.ShouldEqual(0, packed.Errors);
                byte[] pack = File.ReadAllBytes(packPrefix + "-" + packed.Output.Trim() + ".pack");
                int requests = 0;
                int wireDepth = 0;
                string[] requestedIds = null;
                List<string> acceptHeaders = new List<string>();
                server = CloneNetworkTests.ServeCloneRequests(listener, cancellation.Token, path =>
                {
                    if (path.StartsWith("/gvfs/config", StringComparison.Ordinal))
                    {
                        return ("application/json", Encoding.UTF8.GetBytes("{}"));
                    }

                    if (path.StartsWith("/info/refs", StringComparison.Ordinal))
                    {
                        string reference = initialCommit + " refs/heads/test-branch\n";
                        return ("application/x-git-upload-pack-advertisement",
                            Encoding.ASCII.GetBytes((reference.Length + 4).ToString("x4") + reference));
                    }

                    path.ShouldEqual("/gvfs/objects");
                    ++requests;
                    return depth > 0 || unexpectedPack
                        ? ("application/x-git-packfile", pack)
                        : ("application/x-gvfs-loose-objects", CreateLooseResponse(source, requestedIds));
                }, body =>
                {
                    if (body.Length > 0)
                    {
                        using JsonDocument document = JsonDocument.Parse(body);
                        wireDepth = document.RootElement.GetProperty("commitDepth").GetInt32();
                        requestedIds = document.RootElement.GetProperty("objectIds").EnumerateArray().Select(value => value.GetString()).ToArray();
                    }
                }, header =>
                {
                    if (header != null && header.StartsWith("Accept:", StringComparison.OrdinalIgnoreCase))
                    {
                        acceptHeaders.Add(header.Substring("Accept:".Length).Trim());
                    }
                });

                ProcessResult clone = await Task.Run(() => ProcessHelper.Run(
                    CreateProcess(root, environment, "clone", endpoint, destination, "--branch", "test-branch",
                        "--cache-server-url", "None", "--local-cache-path", cache, "--no-mount", "--no-prefetch"),
                    timeoutMs: 60000));
                clone.ExitCode.ShouldEqual(0, clone.Output + clone.Errors);
                requests.ShouldEqual(0, "The clone must use only the seeded initial objects.");
                string repo = Path.Combine(destination, "src");
                byte[] originalIndex = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
                if (seedCommit)
                {
                    string commitPath = Path.Combine(objects, commit.Substring(0, 2), commit.Substring(2));
                    Directory.CreateDirectory(Path.GetDirectoryName(commitPath));
                    File.Copy(Path.Combine(source, ".git", "objects", commit.Substring(0, 2), commit.Substring(2)), commitPath);
                }

                List<string> arguments = new List<string> { "prefetch", "--objects", requestedId.ToUpperInvariant() };
                if (depth > 0)
                {
                    arguments.AddRange(new[] { "--commit-depth", depth.ToString() });
                }

                if (kind == "combined")
                {
                    string list = Path.Combine(root, "objects.txt");
                    File.WriteAllText(list, "# Comment\n\n" + requestedId + "\n");
                    arguments.AddRange(new[] { "--objects-list", list, "--stdin-objects-list" });
                }

                ProcessStartInfo prefetchProcess = CreateProcess(repo, environment, arguments.ToArray());
                prefetchProcess.RedirectStandardInput = kind == "combined";
                using MemoryStream standardInput = kind == "combined"
                    ? new MemoryStream(Encoding.ASCII.GetBytes(requestedId + "\n"))
                    : null;
                ProcessResult result = await Task.Run(() => ProcessHelper.Run(prefetchProcess, inputStream: standardInput, timeoutMs: 30000));
                bool expectFailure = unexpectedPack || kind == "missing-pack-root";
                result.ExitCode.ShouldEqual(expectFailure ? 3 : 0, result.Output + result.Errors);
                requests.ShouldEqual(1);
                Assert.That(requestedIds, Is.EqualTo(new[] { requestedId }));
                wireDepth.ShouldEqual(depth == 0 ? 1 : depth);
                acceptHeaders.Last().ShouldEqual(depth == 0 ? "application/x-gvfs-loose-objects" : "application/x-git-packfile");
                if (!expectFailure)
                {
                    ObjectExists(repo, environment, requestedId).ShouldEqual(true);
                    ObjectExists(repo, environment, commit).ShouldEqual(depth > 0 || requestedId == commit);
                    ObjectExists(repo, environment, tree).ShouldEqual(depth > 0 || requestedId == tree);
                    ObjectExists(repo, environment, nestedTree).ShouldEqual(depth > 0);
                    ObjectExists(repo, environment, blob).ShouldEqual(requestedId == blob);
                    ObjectExists(repo, environment, tag).ShouldEqual(requestedId == tag);
                    if (depth == 0)
                    {
                        ProcessResult repeat = await Task.Run(() => ProcessHelper.Run(
                            CreateProcess(repo, environment, "prefetch", "--objects", requestedId), timeoutMs: 30000));
                        repeat.ExitCode.ShouldEqual(0, repeat.Output + repeat.Errors);
                        requests.ShouldEqual(1, "The second exact-object request must use the local object.");
                    }
                }
                else
                {
                    ObjectExists(repo, environment, commit).ShouldEqual(false);
                }

                GitProcess.Invoke(repo, "-c core.hooksPath=NUL rev-parse HEAD").Trim().ShouldEqual(initialCommit);
                Assert.That(File.ReadAllBytes(Path.Combine(repo, ".git", "index")), Is.EqualTo(originalIndex));
            }
            finally
            {
                cancellation.Cancel();
                listener.Stop();
                try
                {
                    if (server != null)
                    {
                        await CloneNetworkTests.ObserveCloneServer(server, cancellation.Token);
                    }
                }
                finally
                {
                    RepositoryHelpers.DeleteTestDirectory(root);
                }
            }
        }

        private static void Commit(string source, Dictionary<string, string> environment)
        {
            GitProcess.InvokeProcess(source, "-c core.hooksPath=NUL add .", environment).ExitCode.ShouldEqual(0);
            GitProcess.InvokeProcess(source, "-c core.hooksPath=NUL -c user.name=Test -c user.email=test@example.com commit -m test", environment)
                .ExitCode.ShouldEqual(0);
        }

        private static bool ObjectExists(string repository, Dictionary<string, string> environment, string objectId)
        {
            return GitProcess.InvokeProcess(repository,
                "-c core.hooksPath=NUL -c core.virtualizeobjects=false cat-file -e " + objectId, environment).ExitCode == 0;
        }

        private static ProcessStartInfo CreateProcess(string directory, Dictionary<string, string> environment, params string[] arguments)
        {
            ProcessStartInfo process = new ProcessStartInfo(GVFSTestConfig.PathToGVFS)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (KeyValuePair<string, string> variable in environment)
            {
                process.Environment[variable.Key] = variable.Value;
            }

            foreach (string argument in arguments)
            {
                process.ArgumentList.Add(argument);
            }

            return process;
        }

        private static byte[] CreateLooseResponse(string source, IEnumerable<string> objectIds)
        {
            using MemoryStream stream = new MemoryStream();
            using BinaryWriter writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
            writer.Write(Encoding.ASCII.GetBytes("GVFS "));
            writer.Write((byte)1);
            foreach (string objectId in objectIds)
            {
                byte[] compressed = File.ReadAllBytes(Path.Combine(source, ".git", "objects", objectId.Substring(0, 2), objectId.Substring(2)));
                writer.Write(Convert.FromHexString(objectId));
                writer.Write((long)compressed.Length);
                writer.Write(compressed);
            }

            writer.Write(new byte[20]);
            writer.Flush();
            return stream.ToArray();
        }
    }
}
