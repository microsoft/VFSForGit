using GVFS.Common.NamedPipes;
using GVFS.Platform.Windows;
using GVFS.Service.Handlers;
using GVFS.Service.Updates;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class StageUpdateTests
    {
        private static readonly Version Candidate = new Version(2, 1, 200, 1);
        private string parent;
        private string root;
        private string installRoot;
        private string source;
        private SecurePackageStaging staging;
        private InstallerVerifier verifier;
        private UpdateRecordStore records;
        private StageUpdateBroker broker;
        private DateTimeOffset now;
        private Func<StagedPackage, PackageIdentity> verify;

        [SetUp]
        public void SetUp()
        {
            this.parent = Path.Combine(Path.GetTempPath(), "GVFS.StageUpdateTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.parent);
            this.root = Path.Combine(this.parent, "broker");
            this.installRoot = Path.Combine(this.parent, "installed");
            this.source = Path.Combine(this.parent, "download.exe");
            File.WriteAllText(this.source, "test installer bytes");
            SecurityIdentifier owner = WindowsIdentity.GetCurrent().User;
            this.staging = new SecurePackageStaging(this.root, owner, this.installRoot);
            this.records = new UpdateRecordStore(this.root, owner, this.installRoot);
            this.verify = _ => new PackageIdentity(
                PackageAuthorizationPolicy.ExpectedProductName, Candidate, PackageAuthorizationPolicy.GetProcessArchitecture());
            this.verifier = new InstallerVerifier(
                this.staging, new SecurityFloorStore(this.root, owner, this.installRoot),
                new PackageAuthorizationPolicy(), package => this.verify(package));
            this.now = DateTimeOffset.UtcNow;
            this.broker = new StageUpdateBroker(this.installRoot, this.records, this.verifier, owner, () => this.now);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.parent, true);
        }

        [Test]
        public void StagingReservationPrecedesCopyAndStagedResultRetainsVerifiedPackage()
        {
            Guid recordedPackage = Guid.Empty;
            UpdateAttemptState recordedState = UpdateAttemptState.Failed;
            this.verify = package =>
            {
                UpdateAttempt reservation = JsonSerializer.Deserialize<UpdateAttempt>(
                    File.ReadAllText(Path.Combine(this.root, UpdateRecordStore.ActiveFileName)));
                recordedPackage = reservation.PackageId;
                recordedState = reservation.State;
                return this.Identity();
            };

            UpdateAttempt result = this.Stage();
            Assert.That(recordedPackage, Is.EqualTo(result.PackageId));
            Assert.That(recordedState, Is.EqualTo(UpdateAttemptState.Staging));
            Assert.That(result.State, Is.EqualTo(UpdateAttemptState.Staged));
            Assert.That(result.Revision, Is.EqualTo(2));
            Assert.That(File.ReadAllText(result.StagedInstallerPath), Is.EqualTo("test installer bytes"));
            Assert.That(result.InstallerLogPath, Does.StartWith(this.root + "\\attempt-"));
            Assert.That(Path.GetDirectoryName(result.InstallerLogPath), Is.Not.EqualTo(Path.GetDirectoryName(result.StagedInstallerPath)));
            Assert.That(this.records.Read(result.AttemptId).PackageId, Is.EqualTo(result.PackageId));
            Assert.That(Directory.Exists(Path.Combine(this.installRoot, "Current")), Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AnyExistingVersionEntryRejectsStagingWithoutCreatingState(bool directory)
        {
            string versionPath = Path.Combine(this.installRoot, "Versions", Candidate.ToString());
            Directory.CreateDirectory(Path.GetDirectoryName(versionPath));
            if (directory)
            {
                Directory.CreateDirectory(versionPath);
            }
            else
            {
                File.WriteAllText(versionPath, "not a directory");
            }

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => this.Stage());
            Assert.That(error.Message, Does.Contain("already exists"));
            Assert.That(error.Message, Does.Contain("administrator"));
            Assert.That(Directory.Exists(this.root), Is.False);
        }

        [TestCase("2.1.200.1")]
        [TestCase("2.1.200.2")]
        public void ActiveAttemptRejectsSameAndDifferentVersionRequests(string requested)
        {
            UpdateAttempt first = this.Stage();
            using (FileStream opened = LocalPackageFile.OpenRead(this.source))
            {
                Assert.Throws<UpdateConflictException>(() => this.broker.Stage(new Version(requested), opened, () => false));
            }

            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
            Assert.That(this.records.Read(first.AttemptId).State, Is.EqualTo(UpdateAttemptState.Staged));
        }

        [Test]
        public void ConcurrentStageCannotAcquireTheRecordGateOrCopyAnotherPackage()
        {
            bool denied = false;
            this.verify = _ =>
            {
                using (FileStream secondSource = LocalPackageFile.OpenRead(this.source))
                {
                    try
                    {
                        this.broker.Stage(Candidate, secondSource, () => false);
                    }
                    catch (ProtectedStateBusyException)
                    {
                        denied = true;
                    }
                }

                return this.Identity();
            };
            this.Stage();
            Assert.That(denied, Is.True);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
        }

        [Test]
        public void ExpiredStagedAttemptDiscardsOnlyItsPackageAndKeepsRecordAndLog()
        {
            UpdateAttempt first = this.Stage();
            File.WriteAllText(first.InstallerLogPath, "keep this log");
            this.now += StageUpdateBroker.StagedLifetime;
            UpdateAttempt next = this.Stage();

            UpdateAttempt expired = this.records.Read(first.AttemptId);
            Assert.That(expired.State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(expired.ResultMessage, Does.Contain("expired"));
            Assert.That(expired.CleanupComplete, Is.True);
            Assert.That(File.Exists(first.StagedInstallerPath), Is.False);
            Assert.That(File.ReadAllText(first.InstallerLogPath), Is.EqualTo("keep this log"));
            Assert.That(next.AttemptId, Is.Not.EqualTo(first.AttemptId));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
        }

        [TestCase(UpdateAttemptState.Launching)]
        [TestCase(UpdateAttemptState.Running)]
        public void ClaimedAttemptsNeverExpire(UpdateAttemptState state)
        {
            UpdateAttempt record = this.Stage();
            record = this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Launching);
            if (state == UpdateAttemptState.Running)
            {
                record = this.records.Transition(record.AttemptId, record.Revision, state, helperProcessId: 123, helperStartTimeUtc: this.now);
            }

            this.now += TimeSpan.FromDays(30);
            Assert.Throws<UpdateConflictException>(() => this.Stage());
            Assert.That(this.records.Read(record.AttemptId).State, Is.EqualTo(state));
            Assert.That(File.Exists(record.StagedInstallerPath), Is.True);
        }

        [Test]
        public void ClockRollbackDoesNotExpireAnAttempt()
        {
            this.Stage();
            this.now -= TimeSpan.FromDays(1);
            Assert.Throws<UpdateConflictException>(() => this.Stage());
        }

        [Test]
        public void InterruptedStagingIsRecoveredBeforeAnotherCopy()
        {
            UpdateAttempt interrupted;
            using (UpdateRecordStore.Session session = this.records.Acquire())
            {
                interrupted = session.Reserve(Candidate, this.now);
            }

            using (FileStream sourceStream = LocalPackageFile.OpenRead(this.source))
            using (StagedPackage partial = this.staging.Copy(sourceStream, interrupted.PackageId))
            {
                partial.Retain();
            }

            this.Stage();
            UpdateAttempt recovered = this.records.Read(interrupted.AttemptId);
            Assert.That(recovered.State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(recovered.CleanupComplete, Is.True);
            Assert.That(File.Exists(interrupted.StagedInstallerPath), Is.False);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
        }

        [Test]
        public void TrustFailureLeavesADurableFailureAndNoRetainedPackage()
        {
            this.verify = _ => throw new CryptographicException("bad digest");
            Assert.Throws<CryptographicException>(() => this.Stage());
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
            string archive = Directory.GetFiles(this.root, "attempt-*.json")[0];
            UpdateAttempt failed = JsonSerializer.Deserialize<UpdateAttempt>(File.ReadAllText(archive));
            Assert.That(failed.State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(failed.ResultMessage, Does.Contain("bad digest"));
            Assert.That(failed.CleanupComplete, Is.True);
            Assert.That(File.Exists(Path.Combine(this.root, UpdateRecordStore.ActiveFileName)), Is.False);
        }

        [Test]
        public void CancellationAfterTrustRemovesPackageAndDoesNotPublishStaged()
        {
            int checks = 0;
            using (FileStream sourceStream = LocalPackageFile.OpenRead(this.source))
            {
                Assert.Throws<OperationCanceledException>(() => this.broker.Stage(Candidate, sourceStream, () => ++checks == 2));
            }

            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
            Assert.That(File.Exists(Path.Combine(this.root, UpdateRecordStore.ActiveFileName)), Is.False);
        }

        [Test]
        public void FailedCleanupKeepsTerminalOutcomeAndSlotUntilRetrySucceeds()
        {
            UpdateAttempt record = this.Stage();
            record = this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Failed, "verification failed");
            using (AuthorizedPackage lease = this.verifier.VerifyStaged(record.PackageId, Candidate))
            {
                Assert.Throws<ProtectedStateBusyException>(() => this.records.CleanupTerminal(record.AttemptId));
                Assert.Throws<ProtectedStateBusyException>(() => this.Stage());
                UpdateAttempt pending = this.records.Read(record.AttemptId);
                Assert.That(pending.State, Is.EqualTo(UpdateAttemptState.Failed));
                Assert.That(pending.ResultMessage, Is.EqualTo("verification failed"));
                Assert.That(pending.CleanupComplete, Is.False);
                Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
            }

            this.Stage();
            Assert.That(this.records.Read(record.AttemptId).CleanupComplete, Is.True);
        }

        [Test]
        public void CompareAndSwapPreventsLaunchAfterExpiryOrAnotherClaim()
        {
            UpdateAttempt record = this.Stage();
            UpdateAttempt claimed = this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Launching);
            Assert.Throws<UpdateConflictException>(() =>
                this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Failed, "expired"));
            Assert.Throws<UpdateConflictException>(() => this.records.CleanupTerminal(record.AttemptId));
            Assert.That(this.records.Read(record.AttemptId).Revision, Is.EqualTo(claimed.Revision));
        }

        [Test]
        public void CompletedRecordRemainsQueryableWhileAnotherAttemptIsActive()
        {
            UpdateAttempt record = this.Stage();
            this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Failed, "cancelled");
            this.records.CleanupTerminal(record.AttemptId);
            UpdateAttempt next = this.Stage();
            this.records.CleanupTerminal(record.AttemptId);
            Assert.That(this.records.Read(next.AttemptId).State, Is.EqualTo(UpdateAttemptState.Staged));
            Assert.That(this.records.Read(record.AttemptId).ResultMessage, Is.EqualTo("cancelled"));
        }

        [Test]
        public void InterruptedArchiveKeepsTheSlotUntilRetryPreservesTheTerminalRecord()
        {
            UpdateAttempt record = this.Stage();
            this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Failed, "final verification failed");
            string archivePath = Path.Combine(this.root, "attempt-" + record.AttemptId.ToString("N") + ".json");
            using (FileStream blocker = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
            {
                Assert.Throws<IOException>(() => this.records.CleanupTerminal(record.AttemptId));
                Assert.That(File.Exists(record.StagedInstallerPath), Is.False);
                UpdateAttempt pending = this.records.Read(record.AttemptId);
                Assert.That(pending.CleanupComplete, Is.True);
                Assert.That(pending.ResultMessage, Is.EqualTo("final verification failed"));
                Assert.Throws<IOException>(() => this.Stage());
                Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
            }

            this.Stage();
            Assert.That(this.records.Read(record.AttemptId).ResultMessage, Is.EqualTo("final verification failed"));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
        }

        [TestCase("corrupt json")]
        [TestCase("null")]
        public void CorruptActiveRecordFailsClosedWithoutAnotherPackage(string corrupt)
        {
            UpdateAttempt record = this.Stage();
            File.WriteAllText(Path.Combine(this.root, UpdateRecordStore.ActiveFileName), corrupt);
            Assert.Catch(() => this.Stage());
            Assert.That(File.Exists(record.StagedInstallerPath), Is.True);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
        }

        [Test]
        public void PersistedArbitraryPathsCannotAuthorizeOrDiscardOtherFiles()
        {
            UpdateAttempt record = this.Stage();
            record.StagedInstallerPath = this.source;
            File.WriteAllText(Path.Combine(this.root, UpdateRecordStore.ActiveFileName), JsonSerializer.Serialize(record));
            Assert.Throws<InvalidDataException>(() => this.records.CleanupTerminal(record.AttemptId));
            Assert.That(File.ReadAllText(this.source), Is.EqualTo("test installer bytes"));
        }

        [Test]
        public async Task RealPipeStageRevertsImpersonationBeforeTrustAndPersistsSuccess()
        {
            bool impersonatedDuringTrust = true;
            this.verify = _ =>
            {
                using (WindowsIdentity impersonated = WindowsIdentity.GetCurrent(true))
                {
                    impersonatedDuringTrust = impersonated != null;
                }

                return this.Identity();
            };
            NamedPipeMessages.StageUpdateRequest request = new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = this.source,
                ExpectedVersion = Candidate.ToString()
            };
            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(request.ToMessage());
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Success), response.ErrorMessage);
            Assert.That(impersonatedDuringTrust, Is.False);
            Assert.That(this.records.Read(Guid.ParseExact(response.AttemptId, "N")).State, Is.EqualTo(UpdateAttemptState.Staged));
        }

        [TestCase("null")]
        [TestCase("{")]
        [TestCase("{\"InstallerPath\":\"C:\\\\bad.exe\",\"ExpectedVersion\":\"2.1.200.1\",\"Arguments\":\"/DIR=evil\"}")]
        public async Task RealPipeMalformedRequestsReturnFailureAndKeepServerAlive(string json)
        {
            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(
                new NamedPipeMessages.Message(NamedPipeMessages.StageUpdateRequest.Header, json));
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.ErrorMessage, Is.Not.Empty);
            Assert.That(response.AttemptId, Is.Null);
            Assert.That(Directory.Exists(this.root), Is.False);
        }

        [Test]
        public async Task RealPipeTrustFailureReportsDiagnosticsAndDoesNotReturnAnAttempt()
        {
            this.verify = _ => throw new CryptographicException("signature digest mismatch");
            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(
                new NamedPipeMessages.StageUpdateRequest
                {
                    InstallerPath = this.source,
                    ExpectedVersion = Candidate.ToString()
                }.ToMessage());
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.ErrorMessage, Does.Contain("signature digest mismatch"));
            Assert.That(response.AttemptId, Is.Null);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public async Task RealPipeContentionReturnsExplicitRetryWithoutASecondCopy()
        {
            using (UpdateRecordStore.Session held = this.records.Acquire())
            {
                NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(
                    new NamedPipeMessages.StageUpdateRequest
                    {
                        InstallerPath = this.source,
                        ExpectedVersion = Candidate.ToString()
                    }.ToMessage());
                Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
                Assert.That(response.Retryable, Is.True);
                Assert.That(response.AttemptId, Is.Null);
                Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
            }
        }

        private UpdateAttempt Stage()
        {
            using (FileStream openedAsCaller = LocalPackageFile.OpenRead(this.source))
            {
                return this.broker.Stage(Candidate, openedAsCaller, () => false);
            }
        }

        private PackageIdentity Identity()
        {
            return new PackageIdentity(
                PackageAuthorizationPolicy.ExpectedProductName, Candidate, PackageAuthorizationPolicy.GetProcessArchitecture());
        }

        private async Task<NamedPipeMessages.StageUpdateRequest.Response> SendOverPipe(NamedPipeMessages.Message request)
        {
            string name = "GVFS.StageTests." + Guid.NewGuid().ToString("N");
            StageUpdateHandler handler = new StageUpdateHandler(this.broker);
            using (MockTracer tracer = new MockTracer())
            using (NamedPipeServerStream server = new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096))
            using (NamedPipeClient client = new NamedPipeClient(name))
            {
                Task connected = server.WaitForConnectionAsync();
                Assert.That(client.Connect(), Is.True);
                await connected;
                client.SendRequest(request);
                NamedPipeServer.Connection connection = new NamedPipeServer.Connection(server, tracer, () => false);
                handler.Run(tracer, connection.ReadMessage(), connection);
                NamedPipeMessages.Message response = client.ReadResponse();
                Assert.That(response.Header, Is.EqualTo(NamedPipeMessages.StageUpdateRequest.Response.Header));
                return NamedPipeMessages.StageUpdateRequest.Response.FromMessage(response);
            }
        }
    }
}
