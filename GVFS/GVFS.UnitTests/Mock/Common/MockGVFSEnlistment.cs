using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Tracing;
using GVFS.UnitTests.Mock.Git;
using System.Collections.Generic;
using System.IO;

namespace GVFS.UnitTests.Mock.Common
{
    public class MockGVFSEnlistment : GVFSEnlistment
    {
        private MockGitProcess gitProcess;

        public MockGVFSEnlistment()
            : base(Path.Combine("mock:", "path"), "mock://repoUrl", Path.Combine("mock:", "git"), authentication: null)
        {
            this.GitObjectsRoot = Path.Combine("mock:", "path", ".git", "objects");
            this.LocalObjectsRoot = this.GitObjectsRoot;
            this.GitPackRoot = Path.Combine("mock:", "path", ".git", "objects", "pack");
        }

        public MockGVFSEnlistment(string enlistmentRoot, string repoUrl, string gitBinPath,
            MockGitProcess gitProcess, GitAuthentication authentication = null)
            : base(enlistmentRoot, repoUrl, gitBinPath, authentication)
        {
            this.gitProcess = gitProcess;
        }

        public MockGVFSEnlistment(MockGitProcess gitProcess)
            : this()
        {
            this.gitProcess = gitProcess;
        }

        public override string GitObjectsRoot { get; protected set; }

        public override string LocalObjectsRoot { get; protected set; }

        public override string GitPackRoot { get; protected set; }

        public override GitProcess CreateGitProcess()
        {
            return this.gitProcess ?? new MockGitProcess();
        }

        public override GitProcess CreateGitProcess(ITracer tracer)
        {
            return this.CreateGitProcess();
        }

        /// <summary>The merged Git configuration that <see cref="CreateConfigReader"/> returns.</summary>
        public Dictionary<string, string> ConfigValues { get; } = new Dictionary<string, string>();

        /// <summary>When set, every merged read of <see cref="CreateConfigReader"/> fails with this error.</summary>
        public string ConfigReadError { get; set; }

        /// <summary>The local Git configuration that <see cref="CreateConfigReader"/> returns.</summary>
        public Dictionary<string, string> LocalConfigValues { get; } = new Dictionary<string, string>();

        /// <summary>When set, every local read of <see cref="CreateConfigReader"/> fails with this error.</summary>
        public string LocalConfigReadError { get; set; }

        public override GitConfigReader CreateConfigReader(ITracer tracer, bool requiresRepository = true)
        {
            return TestGitConfigReader.FromMergedAndLocalValues(tracer, this.ConfigValues, this.ConfigReadError, this.LocalConfigValues, this.LocalConfigReadError);
        }
    }
}
