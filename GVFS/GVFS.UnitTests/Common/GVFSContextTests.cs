using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.Common.Tracing;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using Moq;
using NUnit.Framework;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GVFSContextTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void ContextDisposalCanPreserveTheProcessTracer(bool preserveTracer)
        {
            Mock<ITracer> tracer = new Mock<ITracer>();
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment();
            PhysicalFileSystem fileSystem = new PhysicalFileSystem();
            using (GVFSContext context = new GVFSContext(
                tracer.Object,
                fileSystem,
                new MockGitRepo(tracer.Object, enlistment, fileSystem),
                enlistment))
            {
                if (preserveTracer)
                {
                    context.DisposeWithoutTracer();
                }
                else
                {
                    context.Dispose();
                }

                Assert.That(context.Tracer, Is.Null);
            }

            tracer.Verify(value => value.Dispose(), preserveTracer ? Times.Never() : Times.Once());
        }
    }
}
