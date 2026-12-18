using GVFS.Common;
using GVFS.Common.FileSystem;
using GVFS.UnitTests.Mock.FileSystem;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    [NonParallelizable]
    public class FileCompletionTests
    {
        [TestCase]
        public async Task CompletionRetainsTheWriterThroughTheNativeBarrier()
        {
            List<string> operations = new List<string>();
            using CompletionStream stream = new CompletionStream
            {
                OnFlush = () => operations.Add("managed"),
                OnClose = () => operations.Add("close"),
            };
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = actualStream =>
                {
                    Assert.That(actualStream, Is.SameAs(stream));
                    Assert.That(stream.CanWrite, Is.True);
                    operations.Add("native");
                },
            };

            await fileSystem.CompleteFileAsync(stream, flushToDisk: true);

            Assert.That(operations, Is.EqualTo(new[] { "managed", "native", "close" }));
            Assert.That(stream.CanWrite, Is.False);
        }

        [TestCase]
        public void CompletionPreservesNativeAndCloseFailures()
        {
            Win32Exception nativeFailure = new Win32Exception(5);
            IOException closeFailure = new IOException("close failed");
            using CompletionStream stream = new CompletionStream { OnClose = () => throw closeFailure };
            CompletionFileSystem fileSystem = new CompletionFileSystem { Barrier = _ => throw nativeFailure };

            AggregateException failure = Assert.ThrowsAsync<AggregateException>(
                () => fileSystem.CompleteFileAsync(stream, flushToDisk: true));

            Assert.That(failure.InnerExceptions[0].InnerException, Is.SameAs(nativeFailure));
            Assert.That(failure.InnerExceptions[1].InnerException, Is.SameAs(closeFailure));
            Assert.That(stream.CanWrite, Is.False);
        }

        [TestCase]
        public void ManagedFlushFailureStillClosesTheWriter()
        {
            IOException failure = new IOException("managed flush failed");
            using CompletionStream stream = new CompletionStream { OnFlush = () => throw failure };
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = _ => Assert.Fail("The native barrier must not follow a failed managed flush."),
            };

            FileWriteException result = Assert.ThrowsAsync<FileWriteException>(
                () => fileSystem.CompleteFileAsync(stream, flushToDisk: true));

            Assert.That(result.InnerException, Is.SameAs(failure));
            Assert.That(stream.CanWrite, Is.False);
        }

        [TestCase]
        public async Task BarriersAreBoundedAndCancellationClosesAQueuedWriter()
        {
            using CountdownEvent entered = new CountdownEvent(2);
            using ManualResetEventSlim release = new ManualResetEventSlim();
            using CancellationTokenSource cancellation = new CancellationTokenSource();
            int calls = 0;
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = _ =>
                {
                    Interlocked.Increment(ref calls);
                    entered.Signal();
                    Assert.That(release.Wait(TimeSpan.FromSeconds(10)), Is.True);
                },
            };
            using CompletionStream first = new CompletionStream();
            using CompletionStream second = new CompletionStream();
            using CompletionStream queued = new CompletionStream();
            Task firstTask = fileSystem.CompleteFileAsync(first, true);
            Task secondTask = fileSystem.CompleteFileAsync(second, true);
            Task queuedTask = null;
            try
            {
                Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
                queuedTask = fileSystem.CompleteFileAsync(queued, true, cancellation.Token);
                Assert.That(queuedTask.IsCompleted, Is.False);
                Assert.That(calls, Is.EqualTo(2));
                cancellation.Cancel();
                Assert.ThrowsAsync<OperationCanceledException>(async () => await queuedTask);
                Assert.That(queued.CanWrite, Is.False);
                Assert.That(calls, Is.EqualTo(2));
            }
            finally
            {
                release.Set();
                await Task.WhenAll(firstTask, secondTask).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        [TestCase]
        public async Task DisabledDurabilityStillFlushesAndCloses()
        {
            bool flushed = false;
            using CompletionStream stream = new CompletionStream { OnFlush = () => flushed = true };
            CompletionFileSystem fileSystem = new CompletionFileSystem
            {
                Barrier = _ => Assert.Fail("Durability is disabled."),
            };

            await fileSystem.CompleteFileAsync(stream, flushToDisk: false);

            Assert.That(flushed, Is.True);
            Assert.That(stream.CanWrite, Is.False);
        }

        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        public async Task PhysicalCompletionRoutesTheRetainedHandleAndClosesIt(bool durable, bool failBarrier)
        {
            MockPlatformFileSystem platform = (MockPlatformFileSystem)GVFSPlatform.Instance.FileSystem;
            Action<Microsoft.Win32.SafeHandles.SafeFileHandle> originalCallback = platform.OnFlushFileBuffers;
            string path = Path.Combine(Path.GetTempPath(), "GVFSFileCompletion_" + Guid.NewGuid().ToString("N"));
            using FileStream stream = new FileStream(
                path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            Microsoft.Win32.SafeHandles.SafeFileHandle writerHandle = stream.SafeFileHandle;
            Win32Exception nativeFailure = new Win32Exception(5);
            int calls = 0;
            platform.OnFlushFileBuffers = handle =>
            {
                Assert.That(handle, Is.SameAs(writerHandle));
                Assert.That(handle.IsClosed, Is.False);
                Interlocked.Increment(ref calls);
                if (failBarrier)
                {
                    throw nativeFailure;
                }
            };
            try
            {
                if (failBarrier)
                {
                    FileWriteException failure = Assert.ThrowsAsync<FileWriteException>(
                        () => new PhysicalFileSystem().CompleteFileAsync(stream, durable));
                    Assert.That(failure.InnerException, Is.SameAs(nativeFailure));
                }
                else
                {
                    await new PhysicalFileSystem().CompleteFileAsync(stream, durable);
                }

                Assert.That(calls, Is.EqualTo(durable ? 1 : 0));
                Assert.That(writerHandle.IsClosed, Is.True);
            }
            finally
            {
                platform.OnFlushFileBuffers = originalCallback;
            }
        }

        private class CompletionFileSystem : PhysicalFileSystem
        {
            public Action<Stream> Barrier { get; set; }

            public override void FlushFileBuffers(Stream stream) => this.Barrier(stream);
        }

        private class CompletionStream : MemoryStream
        {
            private bool closed;

            public Action OnFlush { get; set; }
            public Action OnClose { get; set; }

            public override void Flush() => this.OnFlush?.Invoke();

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (!this.closed)
                {
                    this.closed = true;
                    this.OnClose?.Invoke();
                }
            }
        }
    }
}
