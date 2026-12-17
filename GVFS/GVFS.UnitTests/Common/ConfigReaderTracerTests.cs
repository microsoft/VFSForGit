using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using NUnit.Framework;
using System.Collections;
using System.Collections.Generic;

namespace GVFS.UnitTests.Common
{
    // The mount process passes its tracer to every config reader so that retries are traced.
    [TestFixture]
    public class ConfigReaderTracerTests
    {
        [TestCase]
        public void CacheServerResolverCreatesItsConfigReadersWithTheTracer()
        {
            MockTracer tracer = new MockTracer();
            TracerCapturingEnlistment enlistment = this.CreateEnlistment();

            CacheServerResolver.GetCacheServerFromConfig(enlistment, tracer);

            (enlistment.CapturedReaderTracers.Count > 0).ShouldBeTrue();
            foreach (ITracer capturedTracer in enlistment.CapturedReaderTracers)
            {
                capturedTracer.ShouldBeSameAs(tracer);
            }
        }

        [TestCase]
        public void GitConfigReaderCreatesItsGitProcessWithTheTracerWhenTheEnvironmentChangesGitConfig()
        {
            MockTracer tracer = new MockTracer();
            TracerCapturingEnlistment enlistment = this.CreateEnlistment();

            RetryConfig.LoadFromGitConfig(
                tracer,
                new GitConfigReader(tracer, enlistment, tracer, new Hashtable { { "GIT_CONFIG", "C:\\config" } }, requiresRepository: false));

            // One git.exe process reads all settings.
            enlistment.CapturedTracers.Count.ShouldEqual(1);
            enlistment.CapturedTracers[0].ShouldBeSameAs(tracer);
        }

        [TestCase]
        public void GitConfigReaderDoesNotStartGitWhenLibGit2ReadsTheSettings()
        {
            TracerCapturingEnlistment enlistment = this.CreateEnlistment();

            // The mock working directory does not exist, so libgit2 reads the empty isolated global config.
            using (new IsolatedLibGit2Config())
            {
                MockTracer tracer = new MockTracer();
                RetryConfig.LoadFromGitConfig(
                    tracer,
                    new GitConfigReader(tracer, enlistment, tracer, new Hashtable { { "PATH", "C:\\bin" } }, requiresRepository: false));
            }

            enlistment.CapturedTracers.Count.ShouldEqual(0);
        }

        private TracerCapturingEnlistment CreateEnlistment()
        {
            MockGitProcess git = new MockGitProcess();
            git.SetExpectedCommandResult(
                "config",
                () => new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.GenericFailureCode),
                matchPrefix: true);
            return new TracerCapturingEnlistment(git);
        }

        private class TracerCapturingEnlistment : MockGVFSEnlistment
        {
            public TracerCapturingEnlistment(MockGitProcess gitProcess)
                : base(gitProcess)
            {
            }

            public List<ITracer> CapturedTracers { get; } = new List<ITracer>();

            public List<ITracer> CapturedReaderTracers { get; } = new List<ITracer>();

            public override GitProcess CreateGitProcess(ITracer tracer)
            {
                this.CapturedTracers.Add(tracer);
                return base.CreateGitProcess(tracer);
            }

            public override GitConfigReader CreateConfigReader(ITracer tracer, bool requiresRepository = true)
            {
                this.CapturedReaderTracers.Add(tracer);
                return base.CreateConfigReader(tracer, requiresRepository);
            }
        }
    }
}
