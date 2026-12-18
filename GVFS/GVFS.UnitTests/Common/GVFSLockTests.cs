using GVFS.Common;
using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Tests.Should;
using GVFS.UnitTests.Category;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Virtual;
using Moq;
using NUnit.Framework;
using System;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Common
{
    [TestFixture]
    public class GVFSLockTests : TestsWithCommonRepo
    {
        private static readonly NamedPipeMessages.LockData DefaultLockData = new NamedPipeMessages.LockData(
            pid: 1234,
            isElevated: false,
            checkAvailabilityOnly: false,
            parsedCommand: "git command",
            gitCommandSessionId: "123");

        [TestCase("MountNotReady", true, false, "not finished initializing")]
        [TestCase("MountNotReady", false, false, "not finished initializing")]
        [TestCase("UnmountInProgress", true, false, "unmounting")]
        [TestCase("UnmountInProgress", false, false, "unmounting")]
        [TestCase("LockAcquired", false, true, null)]
        [TestCase("LockAvailable", true, true, null)]
        [TestCase("LockAcquired", true, false, "Unexpected response")]
        [TestCase("LockAvailable", false, false, "Unexpected response")]
        public void InitialLockResponsePreservesMountErrorsAndAcceptanceChecks(string response, bool checkAvailabilityOnly, bool expectedSuccess, string expectedError)
        {
            using (MockNamedPipeClient pipe = new MockNamedPipeClient
            {
                Response = new NamedPipeMessages.Message(response, null),
            })
            {
                GVFSLock.TryAcquireGVFSLockForProcess(
                    unattended: true, pipe, "git status", 123, false, true,
                    checkAvailabilityOnly, gvfsEnlistmentRoot: null, gitCommandSessionId: string.Empty,
                    out string error).ShouldEqual(expectedSuccess);

                if (expectedError == null)
                {
                    error.ShouldBeNull();
                }
                else
                {
                    error.ShouldContain(expectedError);
                }
            }
        }

        [TestCase("LockDeniedGVFS", "MountNotReady", "not finished initializing", true)]
        [TestCase("LockDeniedGit", "MountNotReady", "not finished initializing", true)]
        [TestCase("LockDeniedGVFS", "UnmountInProgress", "unmounting", true)]
        [TestCase("LockDeniedGit", "UnmountInProgress", "unmounting", true)]
        [TestCase("LockDeniedGVFS", "MountNotReady", "not finished initializing", false)]
        [TestCase("LockDeniedGit", "MountNotReady", "not finished initializing", false)]
        [TestCase("LockDeniedGVFS", "UnmountInProgress", "unmounting", false)]
        [TestCase("LockDeniedGit", "UnmountInProgress", "unmounting", false)]
        public void MountStateChangeStopsLockRetriesAndReportsError(string denial, string mountState, string expectedError, bool unattended)
        {
            int responsesRead = 0;
            NamedPipeMessages.Message[] responses =
            {
                CreateLockDenialResponse(denial),
                new NamedPipeMessages.Message(mountState, null),
            };

            using (MockNamedPipeClient pipe = new MockNamedPipeClient
            {
                ReadResponseCallback = () =>
                {
                    Assert.That(responsesRead, Is.LessThan(responses.Length), "The hook retried after the mount state changed.");
                    return responses[responsesRead++];
                },
            })
            {
                GVFSLock.TryAcquireGVFSLockForProcess(
                    unattended, pipe, "git status --serialize=mock:\\status", 123, false, true,
                    checkAvailabilityOnly: true, gvfsEnlistmentRoot: null, gitCommandSessionId: string.Empty,
                    out string error).ShouldBeFalse();

                error.ShouldContain(expectedError);
                responsesRead.ShouldEqual(2);
            }
        }

        [TestCase("LockDeniedGVFS", true)]
        [TestCase("LockDeniedGit", true)]
        [TestCase("LockDeniedGVFS", false)]
        [TestCase("LockDeniedGit", false)]
        public void LockAcquisitionWaitsThroughTemporaryRemount(string denial, bool unattended)
        {
            int responsesRead = 0;
            NamedPipeMessages.Message[] responses =
            {
                CreateLockDenialResponse(denial),
                new NamedPipeMessages.Message("MountNotReady", null),
                new NamedPipeMessages.Message("LockAcquired", null),
            };

            using (MockNamedPipeClient pipe = new MockNamedPipeClient
            {
                ReadResponseCallback = () =>
                {
                    Assert.That(responsesRead, Is.LessThan(responses.Length));
                    return responses[responsesRead++];
                },
            })
            {
                GVFSLock.TryAcquireGVFSLockForProcess(
                    unattended, pipe, "git checkout branch", 123, false, true,
                    checkAvailabilityOnly: false, gvfsEnlistmentRoot: null, gitCommandSessionId: string.Empty,
                    out string error).ShouldBeTrue();

                error.ShouldBeNull();
                responsesRead.ShouldEqual(3);
            }
        }

        [TestCase("LockAcquired", false, true, null)]
        [TestCase("LockAvailable", true, true, null)]
        [TestCase("LockAcquired", true, false, "Unexpected response")]
        [TestCase("LockAvailable", false, false, "Unexpected response")]
        public void LockRetryPreservesAcceptanceChecksAndErrors(string response, bool checkAvailabilityOnly, bool expectedSuccess, string expectedError)
        {
            int responsesRead = 0;
            using (MockNamedPipeClient pipe = new MockNamedPipeClient
            {
                ReadResponseCallback = () => ++responsesRead == 1
                    ? new NamedPipeMessages.AcquireLock.Response("LockDeniedGVFS", denyGVFSMessage: "Waiting for GVFS").CreateMessage()
                    : new NamedPipeMessages.Message(response, null),
            })
            {
                GVFSLock.TryAcquireGVFSLockForProcess(
                    unattended: true, pipe, "git status", 123, false, true,
                    checkAvailabilityOnly, gvfsEnlistmentRoot: null, gitCommandSessionId: string.Empty,
                    out string error).ShouldEqual(expectedSuccess);

                responsesRead.ShouldEqual(2);
                if (expectedError == null)
                {
                    error.ShouldBeNull();
                }
                else
                {
                    error.ShouldContain(expectedError);
                }
            }
        }

        [TestCase("LockDeniedGVFS", "LockDeniedGit")]
        [TestCase("LockDeniedGit", "LockDeniedGVFS")]
        public void LockRetriesContinueWhileAnotherOwnerHoldsTheLock(string firstDenial, string secondDenial)
        {
            int responsesRead = 0;
            NamedPipeMessages.Message[] responses =
            {
                CreateLockDenialResponse(firstDenial),
                CreateLockDenialResponse(secondDenial),
                new NamedPipeMessages.Message("LockAvailable", null),
            };

            using (MockNamedPipeClient pipe = new MockNamedPipeClient
            {
                ReadResponseCallback = () =>
                {
                    Assert.That(responsesRead, Is.LessThan(responses.Length));
                    return responses[responsesRead++];
                },
            })
            {
                GVFSLock.TryAcquireGVFSLockForProcess(
                    unattended: true, pipe, "git status", 123, false, true,
                    checkAvailabilityOnly: true, gvfsEnlistmentRoot: null, gitCommandSessionId: string.Empty,
                    out string error).ShouldBeTrue();

                error.ShouldBeNull();
                responsesRead.ShouldEqual(3);
            }
        }

        [TestCase]
        public void PlaceholderCreationLeasesBlockNewOwnersUntilEveryLeaseEnds()
        {
            GVFSLock gvfsLock = new GVFSLock(new MockTracer());
            gvfsLock.TryAcquirePlaceholderCreation((_, _) => true, out IDisposable first, out _).ShouldBeTrue();
            gvfsLock.TryAcquirePlaceholderCreation((_, _) => true, out IDisposable second, out _).ShouldBeTrue();
            try
            {
                gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out _).ShouldBeFalse();
                gvfsLock.TryAcquireLockForGVFS().ShouldBeFalse();
                gvfsLock.IsLockAvailableForExternalRequestor(out _).ShouldBeFalse();
                gvfsLock.GetStatus().ShouldEqual("Held by placeholder creation.");
                first.Dispose();
                first.Dispose();
                gvfsLock.TryAcquireLockForGVFS().ShouldBeFalse();
            }
            finally
            {
                first.Dispose();
                second.Dispose();
            }

            gvfsLock.TryAcquireLockForGVFS().ShouldBeTrue();
            gvfsLock.TryAcquirePlaceholderCreation((_, _) => true, out IDisposable duringBackgroundWork, out _).ShouldBeTrue();
            gvfsLock.TryAcquireLockForGVFS().ShouldBeTrue();
            duringBackgroundWork.Dispose();
            gvfsLock.ReleaseLockHeldByGVFS();
            gvfsLock.TryAcquirePlaceholderCreation((_, _) => false, out _, out _).ShouldBeFalse();
        }

        [TestCase]
        public void PlaceholderLeaseKeepsTheExistingAllowedCommandAsTheReportedOwner()
        {
            ((MockPlatform)GVFSPlatform.Instance).ActiveProcesses.Add(1234);
            GVFSLock gvfsLock = new GVFSLock(new MockTracer());
            NamedPipeMessages.LockData owner = new NamedPipeMessages.LockData(1234, false, false, "git status", string.Empty);
            gvfsLock.TryAcquireLockForExternalRequestor(owner, out _).ShouldBeTrue();
            gvfsLock.TryAcquirePlaceholderCreation((holder, _) => holder?.ParsedCommand == "git status", out IDisposable lease, out _).ShouldBeTrue();
            using (lease)
            {
                gvfsLock.IsLockAvailableForExternalRequestor(out NamedPipeMessages.LockData reported).ShouldBeFalse();
                reported.PID.ShouldEqual(1234);
                gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out reported).ShouldBeFalse();
                reported.PID.ShouldEqual(1234);
                gvfsLock.GetStatus().ShouldEqual("Held by git status (PID:1234)");
                gvfsLock.ReleaseLockHeldByExternalProcess(1234).ShouldBeTrue();
                gvfsLock.GetStatus().ShouldEqual("Held by placeholder creation.");
            }

            gvfsLock.GetStatus().ShouldEqual("Free");
        }

        [TestCase]
        public void PlaceholderLeaseChecksAncestryOutsideAcquisitionLockAndRejectsAReplacementOwner()
        {
            ((MockPlatform)GVFSPlatform.Instance).ActiveProcesses.Add(1234);
            GVFSLock gvfsLock = new GVFSLock(new MockTracer());
            NamedPipeMessages.LockData owner = new NamedPipeMessages.LockData(1234, false, false, "git apply -", string.Empty);
            gvfsLock.TryAcquireLockForExternalRequestor(owner, out _).ShouldBeTrue();
            try
            {
                gvfsLock.TryAcquirePlaceholderCreation((holder, start) =>
                {
                    ReferenceEquals(holder, owner).ShouldBeTrue();
                    start.ShouldEqual((long?)1234);
                    Task replacement = Task.Factory.StartNew(() =>
                    {
                        gvfsLock.ReleaseLockHeldByExternalProcess(1234).ShouldBeTrue();
                        gvfsLock.TryAcquireLockForExternalRequestor(
                            new NamedPipeMessages.LockData(1234, false, false, "git apply -", string.Empty), out _).ShouldBeTrue();
                    }, TaskCreationOptions.LongRunning);
                    replacement.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("The ancestry check blocked lock acquisition or release.");
                    return true;
                }, out IDisposable lease, out _).ShouldBeFalse();
                lease.ShouldBeNull();
                gvfsLock.ReleaseLockHeldByExternalProcess(1234).ShouldBeTrue();
                gvfsLock.TryAcquireLockForGVFS().ShouldBeTrue();
                gvfsLock.ReleaseLockHeldByGVFS();
            }
            finally
            {
                gvfsLock.ReleaseLockHeldByExternalProcess(1234);
            }
        }

        [TestCase]
        public void TryAcquireAndReleaseLockForExternalRequestor()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ReleaseLockHeldByExternalProcess", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;
            GVFSLock gvfsLock = this.AcquireDefaultLock(mockPlatform, mockTracer.Object);

            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            gvfsLock.ReleaseLockHeldByExternalProcess(DefaultLockData.PID);
            this.ValidateLockIsFree(gvfsLock);
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void ReleaseLockHeldByExternalProcess_WhenNoLock()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ReleaseLockHeldByExternalProcess", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            GVFSLock gvfsLock = new GVFSLock(mockTracer.Object);
            this.ValidateLockIsFree(gvfsLock);
            gvfsLock.ReleaseLockHeldByExternalProcess(DefaultLockData.PID).ShouldBeFalse();
            this.ValidateLockIsFree(gvfsLock);
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void ReleaseLockHeldByExternalProcess_DifferentPID()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ReleaseLockHeldByExternalProcess", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;
            GVFSLock gvfsLock = this.AcquireDefaultLock(mockPlatform, mockTracer.Object);
            gvfsLock.ReleaseLockHeldByExternalProcess(4321).ShouldBeFalse();
            this.ValidateLockHeld(gvfsLock, DefaultLockData);
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void ReleaseLockHeldByExternalProcess_WhenGVFSHasLock()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockInternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ReleaseLockHeldByExternalProcess", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            GVFSLock gvfsLock = this.AcquireGVFSLock(mockTracer.Object);

            gvfsLock.ReleaseLockHeldByExternalProcess(DefaultLockData.PID).ShouldBeFalse();
            this.ValidateLockHeldByGVFS(gvfsLock);
            mockTracer.VerifyAll();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ReleaseLockHeldByGVFS_WhenNoLock()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            GVFSLock gvfsLock = new GVFSLock(mockTracer.Object);
            this.ValidateLockIsFree(gvfsLock);
            Assert.Throws<InvalidOperationException>(() => gvfsLock.ReleaseLockHeldByGVFS());
            mockTracer.VerifyAll();
        }

        [TestCase]
        [Category(CategoryConstants.ExceptionExpected)]
        public void ReleaseLockHeldByGVFS_WhenExternalHasLockShouldThrow()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;
            GVFSLock gvfsLock = this.AcquireDefaultLock(mockPlatform, mockTracer.Object);

            Assert.Throws<InvalidOperationException>(() => gvfsLock.ReleaseLockHeldByGVFS());
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void TryAcquireLockForGVFS()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockInternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "ReleaseLockHeldByGVFS", It.IsAny<EventMetadata>()));
            GVFSLock gvfsLock = this.AcquireGVFSLock(mockTracer.Object);

            // Should be able to call again when GVFS has the lock
            gvfsLock.TryAcquireLockForGVFS().ShouldBeTrue();
            this.ValidateLockHeldByGVFS(gvfsLock);

            gvfsLock.ReleaseLockHeldByGVFS();
            this.ValidateLockIsFree(gvfsLock);
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void TryAcquireLockForGVFS_WhenExternalLock()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockInternal", It.IsAny<EventMetadata>()));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;
            GVFSLock gvfsLock = this.AcquireDefaultLock(mockPlatform, mockTracer.Object);

            gvfsLock.TryAcquireLockForGVFS().ShouldBeFalse();
            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenGVFSLock()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockInternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            GVFSLock gvfsLock = this.AcquireGVFSLock(mockTracer.Object);

            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out existingExternalHolder).ShouldBeFalse();
            this.ValidateLockHeldByGVFS(gvfsLock);
            existingExternalHolder.ShouldBeNull();
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenExternalLock()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;
            GVFSLock gvfsLock = this.AcquireDefaultLock(mockPlatform, mockTracer.Object);

            NamedPipeMessages.LockData newLockData = new NamedPipeMessages.LockData(4321, false, false, "git new", "123");
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(newLockData, out existingExternalHolder).ShouldBeFalse();
            this.ValidateLockHeld(gvfsLock, DefaultLockData);
            this.ValidateExistingExternalHolder(DefaultLockData, existingExternalHolder);
            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            mockTracer.VerifyAll();
        }

        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenExternalHolderTerminated()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ExternalLockHolderExited", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            mockTracer.Setup(x => x.SetGitCommandSessionId(string.Empty));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;
            GVFSLock gvfsLock = this.AcquireDefaultLock(mockPlatform, mockTracer.Object);
            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);

            NamedPipeMessages.LockData newLockData = new NamedPipeMessages.LockData(4321, false, false, "git new", "123");
            mockPlatform.ActiveProcesses.Add(newLockData.PID);
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(newLockData, out existingExternalHolder).ShouldBeTrue();
            existingExternalHolder.ShouldBeNull();
            this.ValidateLockHeld(gvfsLock, newLockData);
            mockTracer.VerifyAll();
        }

        /// <summary>
        /// Regression test for OrphanedGVFSLockIsCleanedUp flake: simulates the original lock holder
        /// exiting and the OS recycling its PID to a different, unrelated process before the orphan
        /// check fires. Identity is preserved via process start time, so the orphan must be detected
        /// even though the (now-different) process at the holder's PID still appears active.
        /// </summary>
        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenHolderPidRecycled()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ExternalLockHolderExited", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            mockTracer.Setup(x => x.SetGitCommandSessionId(string.Empty));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;

            // Acquire as DefaultLockData.PID with an explicit start time so the new identity-check
            // path (not the legacy fallback) runs.
            mockPlatform.ActiveProcesses.Add(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes[DefaultLockData.PID] = 1000;
            GVFSLock gvfsLock = new GVFSLock(mockTracer.Object);
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out existingExternalHolder).ShouldBeTrue();
            existingExternalHolder.ShouldBeNull();
            this.ValidateLockHeld(gvfsLock, DefaultLockData);

            // Simulate PID recycling: the PID is still reported active (a different process now owns it),
            // but the start time differs from the one we captured at acquisition.
            mockPlatform.ProcessStartTimes[DefaultLockData.PID] = 2000;

            NamedPipeMessages.LockData newLockData = new NamedPipeMessages.LockData(4321, false, false, "git new", "456");
            mockPlatform.ActiveProcesses.Add(newLockData.PID);
            mockPlatform.ProcessStartTimes[newLockData.PID] = 3000;
            gvfsLock.TryAcquireLockForExternalRequestor(newLockData, out existingExternalHolder).ShouldBeTrue();
            existingExternalHolder.ShouldBeNull();
            this.ValidateLockHeld(gvfsLock, newLockData);

            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            mockPlatform.ActiveProcesses.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(newLockData.PID);
            mockTracer.VerifyAll();
        }

        /// <summary>
        /// Inverse of the PID-recycle test: when start time still matches, the original holder
        /// must still be considered the active holder and a new acquisition must be denied.
        /// Guards against an over-eager orphan detector that would release any lock on every check.
        /// </summary>
        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenHolderStartTimeMatches()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;

            mockPlatform.ActiveProcesses.Add(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes[DefaultLockData.PID] = 1000;
            GVFSLock gvfsLock = new GVFSLock(mockTracer.Object);
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out existingExternalHolder).ShouldBeTrue();
            this.ValidateLockHeld(gvfsLock, DefaultLockData);

            // Start time is unchanged -- holder is genuinely still alive; new acquire must be denied.
            NamedPipeMessages.LockData newLockData = new NamedPipeMessages.LockData(4321, false, false, "git new", "456");
            mockPlatform.ActiveProcesses.Add(newLockData.PID);
            mockPlatform.ProcessStartTimes[newLockData.PID] = 3000;
            gvfsLock.TryAcquireLockForExternalRequestor(newLockData, out existingExternalHolder).ShouldBeFalse();
            this.ValidateExistingExternalHolder(DefaultLockData, existingExternalHolder);
            this.ValidateLockHeld(gvfsLock, DefaultLockData);

            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            mockPlatform.ActiveProcesses.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(newLockData.PID);
            mockTracer.VerifyAll();
        }

        /// <summary>
        /// When the start-time read returns positive evidence that the holder is gone
        /// (ProcessNotFound), the orphaned lock must be released.
        /// </summary>
        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenHolderProcessNotFound()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ExternalLockHolderExited", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            mockTracer.Setup(x => x.SetGitCommandSessionId(string.Empty));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;

            mockPlatform.ActiveProcesses.Add(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes[DefaultLockData.PID] = 1000;
            GVFSLock gvfsLock = new GVFSLock(mockTracer.Object);
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out existingExternalHolder).ShouldBeTrue();
            this.ValidateLockHeld(gvfsLock, DefaultLockData);

            // Positive evidence the holder is gone.
            mockPlatform.ProcessStartTimeResults[DefaultLockData.PID] = ProcessStartTimeResult.ProcessNotFound;

            NamedPipeMessages.LockData newLockData = new NamedPipeMessages.LockData(4321, false, false, "git new", "456");
            mockPlatform.ActiveProcesses.Add(newLockData.PID);
            mockPlatform.ProcessStartTimes[newLockData.PID] = 3000;
            gvfsLock.TryAcquireLockForExternalRequestor(newLockData, out existingExternalHolder).ShouldBeTrue();
            existingExternalHolder.ShouldBeNull();
            this.ValidateLockHeld(gvfsLock, newLockData);

            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            mockPlatform.ActiveProcesses.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimeResults.Remove(DefaultLockData.PID);
            mockTracer.VerifyAll();
        }

        /// <summary>
        /// When the holder's PID is now occupied by a process we cannot open (Inaccessible), the
        /// original holder must be gone: we successfully opened it at acquire time, and that access
        /// is stable for a process's lifetime, so an access-denied result means the PID was recycled
        /// to a different process. The orphaned lock must be released.
        /// </summary>
        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenHolderInaccessible()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "ExternalLockHolderExited", It.IsAny<EventMetadata>(), Keywords.Telemetry));
            mockTracer.Setup(x => x.SetGitCommandSessionId(string.Empty));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;

            mockPlatform.ActiveProcesses.Add(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes[DefaultLockData.PID] = 1000;
            GVFSLock gvfsLock = new GVFSLock(mockTracer.Object);
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out existingExternalHolder).ShouldBeTrue();
            this.ValidateLockHeld(gvfsLock, DefaultLockData);

            // The PID is now occupied by a process we cannot open.
            mockPlatform.ProcessStartTimeResults[DefaultLockData.PID] = ProcessStartTimeResult.Inaccessible;

            NamedPipeMessages.LockData newLockData = new NamedPipeMessages.LockData(4321, false, false, "git new", "456");
            mockPlatform.ActiveProcesses.Add(newLockData.PID);
            mockPlatform.ProcessStartTimes[newLockData.PID] = 3000;
            gvfsLock.TryAcquireLockForExternalRequestor(newLockData, out existingExternalHolder).ShouldBeTrue();
            existingExternalHolder.ShouldBeNull();
            this.ValidateLockHeld(gvfsLock, newLockData);

            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            mockPlatform.ActiveProcesses.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimeResults.Remove(DefaultLockData.PID);
            mockTracer.VerifyAll();
        }

        /// <summary>
        /// Anti-false-release guard: when the start-time read is Indeterminate (e.g. a transient
        /// resource failure), we do NOT know whether the holder is alive, so the lock must be KEPT.
        /// Releasing here could hand the lock to a second writer while the original git process is
        /// still running -- the worst-case regression this hardening prevents.
        /// </summary>
        [TestCase]
        public void TryAcquireLockForExternalRequestor_WhenHolderIndeterminateKeepsLock()
        {
            Mock<ITracer> mockTracer = new Mock<ITracer>(MockBehavior.Strict);
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Informational, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "TryAcquireLockExternal", It.IsAny<EventMetadata>()));
            mockTracer.Setup(x => x.RelatedEvent(It.IsAny<int>(), EventLevel.Verbose, "ExternalHolderLivenessIndeterminate", It.IsAny<EventMetadata>()));
            MockPlatform mockPlatform = (MockPlatform)GVFSPlatform.Instance;

            mockPlatform.ActiveProcesses.Add(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes[DefaultLockData.PID] = 1000;
            GVFSLock gvfsLock = new GVFSLock(mockTracer.Object);
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out existingExternalHolder).ShouldBeTrue();
            this.ValidateLockHeld(gvfsLock, DefaultLockData);

            // We cannot determine whether the holder is alive.
            mockPlatform.ProcessStartTimeResults[DefaultLockData.PID] = ProcessStartTimeResult.Indeterminate;

            // A new requestor must be denied -- the lock is still held by the (possibly-alive) holder.
            NamedPipeMessages.LockData newLockData = new NamedPipeMessages.LockData(4321, false, false, "git new", "456");
            mockPlatform.ActiveProcesses.Add(newLockData.PID);
            mockPlatform.ProcessStartTimes[newLockData.PID] = 3000;
            gvfsLock.TryAcquireLockForExternalRequestor(newLockData, out existingExternalHolder).ShouldBeFalse();
            this.ValidateExistingExternalHolder(DefaultLockData, existingExternalHolder);
            this.ValidateLockHeld(gvfsLock, DefaultLockData);

            mockPlatform.ActiveProcesses.Remove(DefaultLockData.PID);
            mockPlatform.ActiveProcesses.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(DefaultLockData.PID);
            mockPlatform.ProcessStartTimes.Remove(newLockData.PID);
            mockPlatform.ProcessStartTimeResults.Remove(DefaultLockData.PID);
            mockTracer.VerifyAll();
        }

        private static NamedPipeMessages.Message CreateLockDenialResponse(string denial)
        {
            return new NamedPipeMessages.AcquireLock.Response(
                denial,
                responseData: denial == NamedPipeMessages.AcquireLock.DenyGitResult ? DefaultLockData : null,
                denyGVFSMessage: "Waiting for GVFS").CreateMessage();
        }

        private GVFSLock AcquireDefaultLock(MockPlatform mockPlatform, ITracer mockTracer)
        {
            GVFSLock gvfsLock = new GVFSLock(mockTracer);
            this.ValidateLockIsFree(gvfsLock);
            NamedPipeMessages.LockData existingExternalHolder;
            gvfsLock.TryAcquireLockForExternalRequestor(DefaultLockData, out existingExternalHolder).ShouldBeTrue();
            existingExternalHolder.ShouldBeNull();
            mockPlatform.ActiveProcesses.Add(DefaultLockData.PID);
            this.ValidateLockHeld(gvfsLock, DefaultLockData);
            return gvfsLock;
        }

        private GVFSLock AcquireGVFSLock(ITracer mockTracer)
        {
            GVFSLock gvfsLock = new GVFSLock(mockTracer);
            this.ValidateLockIsFree(gvfsLock);
            gvfsLock.TryAcquireLockForGVFS().ShouldBeTrue();
            this.ValidateLockHeldByGVFS(gvfsLock);
            return gvfsLock;
        }

        private void ValidateLockIsFree(GVFSLock gvfsLock)
        {
            this.ValidateLock(gvfsLock, null, expectedStatus: "Free", expectedGitCommand: null, expectedIsAvailable: true);
        }

        private void ValidateLockHeldByGVFS(GVFSLock gvfsLock)
        {
            this.ValidateLock(gvfsLock, null, expectedStatus: "Held by GVFS.", expectedGitCommand: null, expectedIsAvailable: false);
        }

        private void ValidateLockHeld(GVFSLock gvfsLock, NamedPipeMessages.LockData expected)
        {
            this.ValidateLock(gvfsLock, expected, expectedStatus: $"Held by {expected.ParsedCommand} (PID:{expected.PID})", expectedGitCommand: expected.ParsedCommand, expectedIsAvailable: false);
        }

        private void ValidateLock(
            GVFSLock gvfsLock,
            NamedPipeMessages.LockData expected,
            string expectedStatus,
            string expectedGitCommand,
            bool expectedIsAvailable)
        {
            gvfsLock.GetStatus().ShouldEqual(expectedStatus);
            NamedPipeMessages.LockData existingHolder;
            gvfsLock.IsLockAvailableForExternalRequestor(out existingHolder).ShouldEqual(expectedIsAvailable);
            this.ValidateExistingExternalHolder(expected, existingHolder);
            gvfsLock.GetLockedGitCommand().ShouldEqual(expectedGitCommand);
            NamedPipeMessages.LockData externalHolder = gvfsLock.GetExternalHolder();
            this.ValidateExistingExternalHolder(expected, externalHolder);
        }

        private void ValidateExistingExternalHolder(NamedPipeMessages.LockData expected, NamedPipeMessages.LockData actual)
        {
            if (actual != null)
            {
                expected.ShouldNotBeNull();
                actual.ShouldNotBeNull();
                actual.PID.ShouldEqual(expected.PID);
                actual.IsElevated.ShouldEqual(expected.IsElevated);
                actual.CheckAvailabilityOnly.ShouldEqual(expected.CheckAvailabilityOnly);
                actual.ParsedCommand.ShouldEqual(expected.ParsedCommand);
                actual.GitCommandSessionId.ShouldEqual(expected.GitCommandSessionId);
            }
            else
            {
                expected.ShouldBeNull();
            }
        }
    }
}
