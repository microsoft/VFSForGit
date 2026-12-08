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
using System.Text.Json.Nodes;
using System.Threading;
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
        private SecurityFloorStore floors;
        private InstallerVerifier verifier;
        private UpdateRecordStore records;
        private StageUpdateBroker broker;
        private DateTimeOffset now;
        private Func<StagedPackage, PackageIdentity> verify;
        private Func<string, FileStream> openSource;
        private Func<IdentityReferenceCollection> callerGroups;
        private int sourceOpens;
        private MockTracer tracer;

        [OneTimeSetUp]
        public void RequireSupportedFileSystem()
        {
            Assume.That(
                new DriveInfo(Path.GetPathRoot(Path.GetTempPath())).DriveFormat,
                Is.EqualTo("NTFS").IgnoreCase,
                "Protected update record fixtures require NTFS.");
        }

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
            this.floors = new SecurityFloorStore(this.root, owner, this.installRoot);
            this.records = new UpdateRecordStore(this.root, owner, this.installRoot);
            this.verify = _ => new PackageIdentity(
                PackageAuthorizationPolicy.ExpectedProductName, Candidate, PackageAuthorizationPolicy.GetProcessArchitecture());
            this.verifier = new InstallerVerifier(
                this.staging, this.floors,
                new PackageAuthorizationPolicy(), package => this.verify(package));
            this.now = DateTimeOffset.UtcNow;
            this.broker = new StageUpdateBroker(this.installRoot, this.records, this.verifier, owner, () => this.now);
            this.openSource = LocalPackageFile.OpenRead;
            this.callerGroups = () =>
            {
                using (WindowsIdentity caller = WindowsIdentity.GetCurrent(true))
                {
                    return caller?.Groups;
                }
            };
            this.sourceOpens = 0;
            this.tracer = new MockTracer();
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(this.parent, true);
            this.tracer.Dispose();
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
            Assert.That(result.WasStaged, Is.True);
            Assert.That(result.Revision, Is.EqualTo(2));
            Assert.That(File.ReadAllText(result.StagedInstallerPath), Is.EqualTo("test installer bytes"));
            Assert.That(result.InstallerLogPath, Does.StartWith(this.root + "\\attempt-"));
            Assert.That(Path.GetDirectoryName(result.InstallerLogPath), Is.Not.EqualTo(Path.GetDirectoryName(result.StagedInstallerPath)));
            Assert.That(this.records.Read(result.AttemptId).PackageId, Is.EqualTo(result.PackageId));
            Assert.That(Directory.Exists(Path.Combine(this.installRoot, "Current")), Is.False);
            Assert.That(this.tracer.RelatedEventNames, Does.Contain("StageUpdateStaged"));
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
                return this.floors.WithFloor(PackageAuthorizationPolicy.CompiledSecurityFloor, floor =>
                {
                    using (FileStream secondSource = LocalPackageFile.OpenRead(this.source))
                    {
                        try
                        {
                            this.broker.Stage(Candidate, secondSource, () => false);
                        }
                        catch (ProtectedStateBusyException error)
                        {
                            denied = error.Message.Contains(UpdateRecordStore.GateFileName);
                        }
                    }

                    return this.Identity();
                });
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
            Assert.That(this.tracer.RelatedEventNames, Does.Contain("StageUpdateExpiry"));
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
        public void ExpiryStartsWhenVerificationPublishesStaged()
        {
            this.verify = _ =>
            {
                this.now += TimeSpan.FromHours(2);
                return this.Identity();
            };
            UpdateAttempt attempt = this.Stage();
            this.now += TimeSpan.FromHours(22);
            Assert.Throws<UpdateConflictException>(() => this.Stage());
            this.now += TimeSpan.FromHours(2);
            this.Stage();
            Assert.That(this.records.Read(attempt.AttemptId).State, Is.EqualTo(UpdateAttemptState.Failed));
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
            string archive = Path.Combine(this.root, UpdateRecordStore.LastFailureFileName);
            UpdateAttempt failed = JsonSerializer.Deserialize<UpdateAttempt>(File.ReadAllText(archive));
            Assert.That(failed.State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(failed.ResultMessage, Does.Contain("bad digest"));
            Assert.That(failed.CleanupComplete, Is.True);
            Assert.That(File.Exists(Path.Combine(this.root, UpdateRecordStore.ActiveFileName)), Is.False);
            Assert.That(this.tracer.RelatedEventMetadata[this.tracer.RelatedEventMetadata.Count - 1]["State"], Is.EqualTo("Failed"));
        }

        [Test]
        public void CancellationAfterTrustRemovesPackageAndDoesNotPublishStaged()
        {
            bool stop = false;
            this.verify = _ =>
            {
                stop = true;
                return this.Identity();
            };
            using (FileStream sourceStream = LocalPackageFile.OpenRead(this.source))
            {
                Assert.Throws<OperationCanceledException>(() => this.broker.Stage(Candidate, sourceStream, () => stop));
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
                UpdateConflictException conflict = Assert.Throws<UpdateConflictException>(() => this.Stage());
                Assert.That(conflict.ActiveAttempt.AttemptId, Is.EqualTo(record.AttemptId));
                Assert.That(conflict.InnerException, Is.TypeOf<ProtectedStateBusyException>());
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
        public void CompareAndSwapRejectsStaleTerminalTransition()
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
                Assert.Throws<ProtectedStateBusyException>(() => this.records.CleanupTerminal(record.AttemptId));
                Assert.That(File.Exists(record.StagedInstallerPath), Is.False);
                UpdateAttempt pending = this.records.Read(record.AttemptId);
                Assert.That(pending.CleanupComplete, Is.True);
                Assert.That(pending.ResultMessage, Is.EqualTo("final verification failed"));
                Assert.Throws<UpdateConflictException>(() => this.Stage());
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
            bool impersonatedDuringOpen = false;
            this.openSource = path =>
            {
                using (WindowsIdentity impersonated = WindowsIdentity.GetCurrent(true))
                {
                    impersonatedDuringOpen = impersonated != null;
                }

                return LocalPackageFile.OpenRead(path);
            };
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
            Assert.That(impersonatedDuringOpen, Is.True);
            Assert.That(this.records.Read(Guid.ParseExact(response.AttemptId, "N")).State, Is.EqualTo(UpdateAttemptState.Staged));
        }

        [TestCase("null")]
        [TestCase("{")]
        [TestCase("arguments")]
        public async Task RealPipeMalformedRequestsReturnExplicitFailureBeforeSourceOpen(string json)
        {
            if (json == "arguments")
            {
                json = JsonSerializer.Serialize(new NamedPipeMessages.StageUpdateRequest
                {
                    InstallerPath = this.source,
                    ExpectedVersion = Candidate.ToString()
                });
                json = json.Substring(0, json.Length - 1) + ",\"Arguments\":\"/DIR=evil\"}";
            }

            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(
                new NamedPipeMessages.Message(NamedPipeMessages.StageUpdateRequest.Header, json));
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.ErrorMessage, Is.Not.Empty);
            Assert.That(response.AttemptId, Is.Null);
            Assert.That(Directory.Exists(this.root), Is.False);
            Assert.That(this.sourceOpens, Is.Zero);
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
            Assert.That(response.Retryable, Is.False);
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

        [TestCase("2.1")]
        [TestCase("02.1.200.1")]
        [TestCase("2.1.200.1 /DIR=evil")]
        public async Task RealPipeInvalidVersionRejectsBeforeSourceOpen(string version)
        {
            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = this.source,
                ExpectedVersion = version
            }.ToMessage());
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.ErrorMessage, Does.Contain("canonical four-part"));
            Assert.That(this.sourceOpens, Is.Zero);
            Assert.That(Directory.Exists(this.root), Is.False);
        }

        [Test]
        public async Task FailedSourceOpenRevertsImpersonationAndCreatesNoState()
        {
            bool impersonated = false;
            this.openSource = _ =>
            {
                using (WindowsIdentity caller = WindowsIdentity.GetCurrent(true))
                {
                    impersonated = caller != null;
                }

                throw new UnauthorizedAccessException("caller cannot read installer");
            };
            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = this.source,
                ExpectedVersion = Candidate.ToString()
            }.ToMessage());
            Assert.That(response.ErrorMessage, Does.Contain("caller cannot read"));
            Assert.That(impersonated, Is.True);
            using (WindowsIdentity current = WindowsIdentity.GetCurrent(true))
            {
                Assert.That(current, Is.Null);
            }

            Assert.That(Directory.Exists(this.root), Is.False);
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public async Task BothUpdateHandlersRejectNetworkOrMissingCallerGroupsBeforeStateAccess(bool status, bool missing)
        {
            bool impersonated = false;
            this.callerGroups = () =>
            {
                using (WindowsIdentity caller = WindowsIdentity.GetCurrent(true))
                {
                    impersonated = caller != null;
                }

                return missing ? null : new IdentityReferenceCollection
                {
                    new SecurityIdentifier(WellKnownSidType.NetworkSid, null)
                };
            };
            NamedPipeMessages.Message request = status
                ? new NamedPipeMessages.GetUpdateStatusRequest().ToMessage()
                : new NamedPipeMessages.StageUpdateRequest { InstallerPath = this.source, ExpectedVersion = Candidate.ToString() }.ToMessage();
            NamedPipeMessages.Message response = await this.SendRaw(request);
            Assert.That(response.Header, Is.EqualTo(status ? "GetUpdateStatusRequestResponse" : "StageUpdateRequestResponse"));
            using (JsonDocument body = JsonDocument.Parse(response.Body))
            {
                Assert.That(body.RootElement.GetProperty("State").GetInt32(), Is.EqualTo(2));
            }

            Assert.That(response.Body, Does.Contain("local Windows caller"));
            Assert.That(impersonated, Is.True);
            Assert.That(this.sourceOpens, Is.Zero);
            Assert.That(Directory.Exists(this.root), Is.False);
        }

        [Test]
        public void RepeatedUnverifiedFailuresKeepOnlyOneBoundedDiagnosticRecord()
        {
            this.verify = _ => throw new CryptographicException("unsigned input");
            for (int i = 0; i < 5; ++i)
            {
                Assert.Throws<CryptographicException>(() => this.Stage());
            }

            Assert.That(Directory.GetFiles(this.root, "attempt-*.json"), Is.Empty);
            Assert.That(Directory.GetFiles(this.root, "*failure.json"), Has.Length.EqualTo(1));
            UpdateAttempt failed = this.records.ReadCurrent();
            Assert.That(failed.WasStaged, Is.False);
            Assert.That(failed.State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(failed.CleanupComplete, Is.True);
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public void VersionAppearingDuringVerificationLeavesFailureAndNoPackage()
        {
            this.verify = _ =>
            {
                Directory.CreateDirectory(Path.Combine(this.installRoot, "Versions", Candidate.ToString()));
                return this.Identity();
            };
            Assert.Throws<InvalidOperationException>(() => this.Stage());
            UpdateAttempt failed = this.records.ReadCurrent();
            Assert.That(failed.State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(failed.WasStaged, Is.False);
            Assert.That(failed.ResultMessage, Does.Contain("already exists"));
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
        }

        [Test]
        public async Task FailedStagedPublicationKeepsDurableReservationAndReportsRetry()
        {
            FileStream blocker = null;
            this.verify = _ =>
            {
                blocker = new FileStream(
                    Path.Combine(this.root, UpdateRecordStore.ActiveFileName), FileMode.Open, FileAccess.Read, FileShare.None);
                return this.Identity();
            };
            try
            {
                NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(new NamedPipeMessages.StageUpdateRequest
                {
                    InstallerPath = this.source,
                    ExpectedVersion = Candidate.ToString()
                }.ToMessage());
                Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
                Assert.That(response.Retryable, Is.True);
                Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
            }
            finally
            {
                blocker?.Dispose();
            }

            Assert.That(this.records.ReadCurrent().State, Is.EqualTo(UpdateAttemptState.Staging));
            this.verify = _ => this.Identity();
            this.Stage();
            Assert.That(Directory.GetDirectories(this.root, "package-*"), Has.Length.EqualTo(1));
        }

        [Test]
        public void LongTerminalDiagnosticIsBoundedWithoutLosingTerminalOutcome()
        {
            UpdateAttempt record = this.Stage();
            record = this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Failed, new string('x', 10000));
            Assert.That(record.ResultMessage.Length, Is.EqualTo(4096));
            Assert.That(record.ResultMessage, Does.EndWith("[truncated]"));
            Assert.That(this.records.CleanupTerminal(record.AttemptId).State, Is.EqualTo(UpdateAttemptState.Failed));
        }

        [Test]
        public void LifecycleApiCannotPublishUnverifiedStaging()
        {
            UpdateAttempt record;
            using (UpdateRecordStore.Session session = this.records.Acquire())
            {
                record = session.Reserve(Candidate, this.now);
            }

            Assert.Throws<UpdateConflictException>(() =>
                this.records.Transition(record.AttemptId, record.Revision, UpdateAttemptState.Staged));
            Assert.That(this.records.Read(record.AttemptId).State, Is.EqualTo(UpdateAttemptState.Staging));
        }

        [TestCase("SchemaVersion")]
        [TestCase("WasStaged")]
        [TestCase("Revision")]
        public void InvalidRequiredRecordContractFailsClosed(string property)
        {
            this.Stage();
            string path = Path.Combine(this.root, UpdateRecordStore.ActiveFileName);
            JsonObject json = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            if (property == "Revision")
            {
                json[property] = long.MaxValue;
            }
            else
            {
                json.Remove(property);
            }
            File.WriteAllText(path, json.ToJsonString());
            InvalidDataException failure = Assert.Throws<InvalidDataException>(() => this.records.ReadCurrent());
            Assert.That(failure.Message, Does.Contain(path));
            Assert.That(failure.Message, Does.Contain("administrator"));
        }

        [Test]
        public void NewerSchemaHasExplicitOwnerDiagnosticAndDoesNotMutateState()
        {
            this.Stage();
            string path = Path.Combine(this.root, UpdateRecordStore.ActiveFileName);
            JsonObject json = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            json["SchemaVersion"] = 2;
            json["FutureField"] = "newer broker state";
            string bytes = json.ToJsonString();
            File.WriteAllText(path, bytes);
            UpdateConflictException failure = Assert.Throws<UpdateConflictException>(() => this.Stage());
            Assert.That(failure.Message, Does.Contain("matching broker"));
            Assert.That(File.ReadAllText(path), Is.EqualTo(bytes));
        }

        [TestCase("2.1.200.1")]
        [TestCase("2.1.200.2")]
        public async Task ActiveConflictReturnsStructuredIdentityWithoutSuggestingImmediateRetry(string requested)
        {
            UpdateAttempt active = this.Stage();
            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = this.source,
                ExpectedVersion = requested
            }.ToMessage());
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.AttemptId, Is.EqualTo(active.AttemptId.ToString("N")));
            Assert.That(response.ExpectedVersion, Is.EqualTo(Candidate.ToString()));
            Assert.That(response.AttemptState, Is.EqualTo("Staged"));
            Assert.That(response.Retryable, Is.False);
        }

        [TestCase(unchecked((int)0x80092013), true)]
        [TestCase(unchecked((int)0x800B010C), false)]
        public async Task TrustStatusRetryabilityReachesPipeResponse(int status, bool retryable)
        {
            this.verify = _ => throw new AuthenticodeVerificationException("trust failed", status);
            NamedPipeMessages.StageUpdateRequest.Response response = await this.SendOverPipe(new NamedPipeMessages.StageUpdateRequest
            {
                InstallerPath = this.source,
                ExpectedVersion = Candidate.ToString()
            }.ToMessage());
            Assert.That(response.Retryable, Is.EqualTo(retryable));
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
        }

        [Test]
        public async Task ServiceStopWaitsForCurrentPhaseThenCancelsWithoutRetainedPackage()
        {
            using (ManualResetEventSlim verifying = new ManualResetEventSlim())
            using (ManualResetEventSlim release = new ManualResetEventSlim())
            using (ManualResetEventSlim pendingReported = new ManualResetEventSlim())
            {
                this.verify = _ =>
                {
                    verifying.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10)))
                    {
                        throw new IOException("test phase timed out");
                    }

                    return this.Identity();
                };
                Task<Exception> stage = Task.Run(() =>
                {
                    try
                    {
                        this.Stage();
                        return null;
                    }
                    catch (OperationCanceledException error)
                    {
                        return (Exception)error;
                    }
                });
                Assert.That(verifying.Wait(TimeSpan.FromSeconds(10)), Is.True);
                TimeSpan reportedHint = TimeSpan.Zero;
                Task stop = Task.Run(() => this.broker.Stop(hint =>
                {
                    reportedHint = hint;
                    pendingReported.Set();
                }));
                Assert.That(pendingReported.Wait(TimeSpan.FromSeconds(5)), Is.True);
                Assert.That(this.broker.IsStopping, Is.True);
                Assert.That(reportedHint, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(30)));
                Assert.That(stop.IsCompleted, Is.False);
                release.Set();
                Assert.That(await stage.WaitAsync(TimeSpan.FromSeconds(10)), Is.TypeOf<OperationCanceledException>());
                await stop.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(Directory.GetDirectories(this.root, "package-*"), Is.Empty);
                Assert.That(this.records.ReadCurrent().State, Is.EqualTo(UpdateAttemptState.Failed));
            }
        }

        [Test]
        public async Task DisconnectedCallerCanRecoverDurableStageThroughStatus()
        {
            string name = "GVFS.StageDisconnect." + Guid.NewGuid().ToString("N");
            bool probeFailed = false;
            bool cachedBroken = false;
            using (NamedPipeServerStream server = new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096))
            using (NamedPipeClientStream client = new NamedPipeClientStream(name))
            {
                Task connected = server.WaitForConnectionAsync();
                client.Connect(3000);
                await connected;
                NamedPipeStreamWriter writer = new NamedPipeStreamWriter(client);
                writer.WriteMessage(new NamedPipeMessages.StageUpdateRequest
                {
                    InstallerPath = this.source,
                    ExpectedVersion = Candidate.ToString()
                }.ToMessage().ToString());
                NamedPipeServer.Connection connection = new NamedPipeServer.Connection(server, this.tracer, () => false);
                NamedPipeMessages.Message request = connection.ReadMessage();
                new StageUpdateHandler(this.broker, path =>
                {
                    FileStream opened = LocalPackageFile.OpenRead(path);
                    client.Dispose();
                    probeFailed = !connection.TrySendResponse("disconnect probe");
                    cachedBroken = !connection.IsConnected;
                    return opened;
                }).Run(this.tracer, request, connection);
            }

            Assert.That(probeFailed, Is.True);
            Assert.That(cachedBroken, Is.True);
            NamedPipeMessages.GetUpdateStatusRequest.Response response = await this.SendStatus();
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Success));
            Assert.That(response.AttemptState, Is.EqualTo("Staged"));
            Assert.That(response.ExpectedVersion, Is.EqualTo(Candidate.ToString()));
            Assert.That(response.AttemptId, Is.Not.Empty);
            Assert.That(this.tracer.RelatedErrorEvents, Is.Empty);
            Assert.That(this.tracer.RelatedWarningEvents, Has.Some.Contains("query update status"));
        }

        [Test]
        public async Task StatusAndConflictDoNotDisclosePrivateDiagnosticPathsOrCallerData()
        {
            UpdateAttempt attempt = this.Stage();
            const string PrivatePath = @"C:\Users\AnotherUser\Downloads\secret-installer.exe";
            this.records.Transition(attempt.AttemptId, attempt.Revision, UpdateAttemptState.Failed, "Could not read " + PrivatePath);
            NamedPipeMessages.GetUpdateStatusRequest.Response response = await this.SendStatus(attempt.AttemptId);
            string reply = response.ToMessage().ToString();
            Assert.That(response.AttemptState, Is.EqualTo("Failed"));
            Assert.That(response.AttemptError, Does.Contain("failed"));
            Assert.That(reply, Does.Not.Contain("AnotherUser"));
            Assert.That(reply, Does.Not.Contain(PrivatePath));
            Assert.That(reply, Does.Not.Contain(this.source));
            Assert.That(reply, Does.Not.Contain(attempt.StagedInstallerPath));
            Assert.That(reply, Does.Not.Contain("PackageId"));
            Assert.That(reply, Does.Not.Contain("OwnerSID"));
            Assert.That(reply, Does.Not.Contain("InstallerPath"));
            Assert.That(reply, Does.Not.Contain("WorkingDirectory"));
            using (AuthorizedPackage held = this.verifier.VerifyStaged(attempt.PackageId, Candidate))
            {
                NamedPipeMessages.StageUpdateRequest.Response conflict = await this.SendOverPipe(new NamedPipeMessages.StageUpdateRequest
                {
                    InstallerPath = this.source,
                    ExpectedVersion = Candidate.ToString()
                }.ToMessage());
                Assert.That(conflict.AttemptState, Is.EqualTo("Failed"));
                Assert.That(conflict.Retryable, Is.True);
                Assert.That(conflict.ToMessage().ToString(), Does.Not.Contain("AnotherUser"));
            }

            this.records.CleanupTerminal(attempt.AttemptId);
            response = await this.SendStatus(attempt.AttemptId);
            Assert.That(response.CleanupComplete, Is.True);
            Assert.That(response.AttemptState, Is.EqualTo("Failed"));
        }

        [Test]
        public async Task StatusReturnsLatestUnverifiedFailureWithoutAnotherSourceOpen()
        {
            this.verify = _ => throw new CryptographicException("bad digest");
            Assert.Throws<CryptographicException>(() => this.Stage());
            NamedPipeMessages.GetUpdateStatusRequest.Response response = await this.SendStatus();
            Assert.That(response.AttemptState, Is.EqualTo("Failed"));
            Assert.That(response.ExpectedVersion, Is.EqualTo(Candidate.ToString()));
            Assert.That(response.CleanupComplete, Is.True);
            Assert.That(this.sourceOpens, Is.Zero);
            NamedPipeMessages.GetUpdateStatusRequest.Response exact = await this.SendStatus(Guid.ParseExact(response.AttemptId, "N"));
            Assert.That(exact.AttemptId, Is.EqualTo(response.AttemptId));
            Assert.That(exact.AttemptState, Is.EqualTo("Failed"));
        }

        [Test]
        public async Task EmptyStatusIsExplicitAndDoesNotInitializePackagePolicy()
        {
            NamedPipeMessages.GetUpdateStatusRequest.Response response = await this.SendStatus();
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Success));
            Assert.That(response.AttemptState, Is.EqualTo("None"));
            Assert.That(response.AttemptId, Is.Null);
            Assert.That(this.sourceOpens, Is.Zero);
            Assert.That(File.Exists(Path.Combine(this.root, SecurityFloorStore.FloorFileName)), Is.False);
        }

        [Test]
        public async Task CorruptStatusFailsClosedWithoutDisclosingItsPrivatePath()
        {
            this.Stage();
            File.WriteAllText(Path.Combine(this.root, UpdateRecordStore.ActiveFileName), "null");
            NamedPipeMessages.GetUpdateStatusRequest.Response response = await this.SendStatus();
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.AttemptState, Is.Null);
            Assert.That(response.ErrorMessage, Does.Contain("administrator"));
            Assert.That(response.ErrorMessage, Does.Not.Contain(this.root));
        }

        [Test]
        public async Task StatusReadsAndClaimedStageConflictsDoNotAcquireTheWriterGate()
        {
            UpdateAttempt attempt = this.Stage();
            attempt = this.records.Transition(attempt.AttemptId, attempt.Revision, UpdateAttemptState.Launching);
            using (UpdateRecordStore.Session writer = this.records.Acquire())
            {
                NamedPipeMessages.GetUpdateStatusRequest.Response status = await this.SendStatus(attempt.AttemptId);
                Assert.That(status.State, Is.EqualTo(NamedPipeMessages.CompletionState.Success));
                Assert.That(status.AttemptState, Is.EqualTo("Launching"));
                NamedPipeMessages.StageUpdateRequest.Response conflict = await this.SendOverPipe(new NamedPipeMessages.StageUpdateRequest
                {
                    InstallerPath = this.source,
                    ExpectedVersion = Candidate.ToString()
                }.ToMessage());
                Assert.That(conflict.AttemptState, Is.EqualTo("Launching"));
                Assert.That(conflict.Retryable, Is.False);
            }
        }

        [Test]
        public async Task SnapshotFileHandleAllowsAtomicWriterReplacement()
        {
            UpdateAttempt attempt = this.Stage();
            using (ManualResetEventSlim opened = new ManualResetEventSlim())
            using (ManualResetEventSlim release = new ManualResetEventSlim())
            {
                UpdateRecordStore reader = new UpdateRecordStore(
                    this.root, WindowsIdentity.GetCurrent().User, this.installRoot, () =>
                    {
                        opened.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(10)))
                        {
                            throw new IOException("snapshot test timed out");
                        }
                    });
                Task<UpdateAttempt> snapshot = Task.Run(() => reader.Read(attempt.AttemptId));
                IOException writeError = null;
                try
                {
                    Assert.That(opened.Wait(TimeSpan.FromSeconds(10)), Is.True);
                    UpdateAttempt claimed = this.records.Transition(attempt.AttemptId, attempt.Revision, UpdateAttemptState.Launching);
                    Assert.That(claimed.State, Is.EqualTo(UpdateAttemptState.Launching));
                }
                catch (IOException error)
                {
                    writeError = error;
                }
                finally
                {
                    release.Set();
                }

                Assert.That((await snapshot.WaitAsync(TimeSpan.FromSeconds(10))).State, Is.EqualTo(UpdateAttemptState.Staged));
                Assert.That(
                    writeError, Is.Null,
                    writeError?.InnerException is System.ComponentModel.Win32Exception native ? $"Win32 error: {native.NativeErrorCode}" : null);
                Assert.That(this.records.Read(attempt.AttemptId).State, Is.EqualTo(UpdateAttemptState.Launching));
            }
        }

        [Test]
        public async Task LatestCompletedAttemptSupersedesAnOlderPreStageFailure()
        {
            this.verify = _ => throw new CryptographicException("old failed source");
            Assert.Throws<CryptographicException>(() => this.Stage());
            this.verify = _ => this.Identity();
            UpdateAttempt first = this.Stage();
            this.records.Transition(first.AttemptId, first.Revision, UpdateAttemptState.Failed, "first staged outcome");
            this.records.CleanupTerminal(first.AttemptId);
            UpdateAttempt latest = this.Stage();
            this.records.Transition(latest.AttemptId, latest.Revision, UpdateAttemptState.Failed, "latest staged outcome");
            this.records.CleanupTerminal(latest.AttemptId);
            this.records.CleanupTerminal(first.AttemptId);
            NamedPipeMessages.GetUpdateStatusRequest.Response status = await this.SendStatus();
            Assert.That(status.AttemptId, Is.EqualTo(latest.AttemptId.ToString("N")));
            Assert.That(status.AttemptState, Is.EqualTo("Failed"));
            Assert.That(status.CleanupComplete, Is.True);
        }

        [Test]
        public async Task LatestRejectedAttemptSupersedesAnOlderCompletedStage()
        {
            UpdateAttempt prior = this.Stage();
            this.records.Transition(prior.AttemptId, prior.Revision, UpdateAttemptState.Failed, "prior completed outcome");
            this.records.CleanupTerminal(prior.AttemptId);
            this.verify = _ => throw new CryptographicException("new rejected source");
            Assert.Throws<CryptographicException>(() => this.Stage());
            UpdateAttempt rejected = this.records.ReadCurrent();
            Assert.That(rejected.AttemptId, Is.Not.EqualTo(prior.AttemptId));
            Assert.That(rejected.WasStaged, Is.False);
            NamedPipeMessages.GetUpdateStatusRequest.Response current = await this.SendStatus();
            NamedPipeMessages.GetUpdateStatusRequest.Response exact = await this.SendStatus(rejected.AttemptId);
            Assert.That(current.AttemptId, Is.EqualTo(rejected.AttemptId.ToString("N")));
            Assert.That(exact.AttemptId, Is.EqualTo(current.AttemptId));
            Assert.That(current.AttemptState, Is.EqualTo("Failed"));
        }

        [Test]
        public async Task UnknownStatusIdReturnsExplicitNotFound()
        {
            NamedPipeMessages.GetUpdateStatusRequest.Response response = await this.SendStatus(Guid.NewGuid());
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.ErrorMessage, Is.EqualTo("The requested update attempt was not found."));
            Assert.That(response.AttemptId, Is.Null);
        }

        [Test]
        public async Task InvalidBoundedFailureCannotAppearAsAValidExactStatus()
        {
            this.verify = _ => throw new CryptographicException("bad digest");
            Assert.Throws<CryptographicException>(() => this.Stage());
            UpdateAttempt record = this.records.ReadCurrent();
            string path = Path.Combine(this.root, UpdateRecordStore.LastFailureFileName);
            JsonObject json = JsonNode.Parse(File.ReadAllText(path)).AsObject();
            json["CleanupComplete"] = false;
            File.WriteAllText(path, json.ToJsonString());
            NamedPipeMessages.GetUpdateStatusRequest.Response response = await this.SendStatus(record.AttemptId);
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.AttemptState, Is.Null);
        }

        [TestCase(1)]
        [TestCase(50)]
        [TestCase(87)]
        public void UnsupportedAtomicReplacementIsExplicitAndNeverFallsBack(int error)
        {
            using (ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.root, WindowsIdentity.GetCurrent().User))
            {
                File.WriteAllText(root.GetChildPath("source"), "new state");
                File.WriteAllText(root.GetChildPath("target"), "old state");
                int calls = 0;
                IOException failure = Assert.Throws<IOException>(() => root.CommitFileWithReaders("source", "target", (handle, kind, bytes) =>
                {
                    ++calls;
                    return error;
                }));
                Assert.That(calls, Is.EqualTo(1));
                Assert.That(failure.Message, Does.Contain("No legacy fallback"));
                Assert.That(File.ReadAllText(root.GetChildPath("target")), Is.EqualTo("old state"));
                Assert.That(File.ReadAllText(root.GetChildPath("source")), Is.EqualTo("new state"));
            }
        }

        [Test]
        public void AtomicReplacementSharingRetryIsBoundedAndPreservesBothFiles()
        {
            using (ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.root, WindowsIdentity.GetCurrent().User))
            {
                File.WriteAllText(root.GetChildPath("source"), "new state");
                File.WriteAllText(root.GetChildPath("target"), "old state");
                int calls = 0;
                ProtectedStateBusyException failure = Assert.Throws<ProtectedStateBusyException>(() =>
                    root.CommitFileWithReaders("source", "target", (handle, kind, bytes) =>
                    {
                        ++calls;
                        return 32;
                    }));
                Assert.That(calls, Is.EqualTo(5));
                Assert.That(failure.Message, Does.Contain("after 5"));
                Assert.That(File.ReadAllText(root.GetChildPath("target")), Is.EqualTo("old state"));
                Assert.That(File.ReadAllText(root.GetChildPath("source")), Is.EqualTo("new state"));
            }
        }

        [Test]
        public void PosixSlotDeletionReleasesNameWhileSnapshotHandleRemainsOpen()
        {
            using (ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.root, WindowsIdentity.GetCurrent().User))
            {
                File.WriteAllText(root.GetChildPath("slot"), "old state");
                using (FileStream reader = root.OpenFile("slot", FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    root.DeleteFileWithReaders("slot");
                    using (FileStream next = root.OpenFile("slot", FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        next.WriteByte((byte)'n');
                    }

                    Assert.That(reader.ReadByte(), Is.EqualTo((byte)'o'));
                    Assert.That(File.ReadAllText(root.GetChildPath("slot")), Is.EqualTo("n"));
                }
            }
        }

        private UpdateAttempt Stage()
        {
            using (FileStream openedAsCaller = LocalPackageFile.OpenRead(this.source))
            {
                return this.broker.Stage(Candidate, openedAsCaller, () => false, this.tracer);
            }
        }

        private PackageIdentity Identity()
        {
            return new PackageIdentity(
                PackageAuthorizationPolicy.ExpectedProductName, Candidate, PackageAuthorizationPolicy.GetProcessArchitecture());
        }

        private async Task<NamedPipeMessages.StageUpdateRequest.Response> SendOverPipe(NamedPipeMessages.Message request)
        {
            NamedPipeMessages.Message response = await this.SendRaw(request);
            Assert.That(response.Header, Is.EqualTo("StageUpdateRequestResponse"));
            return NamedPipeMessages.StageUpdateRequest.Response.FromMessage(response);
        }

        private async Task<NamedPipeMessages.GetUpdateStatusRequest.Response> SendStatus(Guid? id = null)
        {
            NamedPipeMessages.Message response = await this.SendRaw(
                new NamedPipeMessages.GetUpdateStatusRequest { AttemptId = id?.ToString("N") }.ToMessage());
            Assert.That(response.Header, Is.EqualTo("GetUpdateStatusRequestResponse"));
            return NamedPipeMessages.GetUpdateStatusRequest.Response.FromMessage(response);
        }

        private async Task<NamedPipeMessages.Message> SendRaw(NamedPipeMessages.Message request)
        {
            string name = "GVFS.StageTests." + Guid.NewGuid().ToString("N");
            StageUpdateHandler handler = new StageUpdateHandler(this.broker, path =>
            {
                ++this.sourceOpens;
                return this.openSource(path);
            }, () => this.callerGroups());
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
                NamedPipeMessages.Message read = connection.ReadMessage();
                if (read.Header == NamedPipeMessages.GetUpdateStatusRequest.Header)
                {
                    handler.ReadStatus(tracer, read, connection);
                }
                else
                {
                    handler.Run(tracer, read, connection);
                }

                NamedPipeMessages.Message response = client.ReadResponse();
                return response;
            }
        }
    }
}
