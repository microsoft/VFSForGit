using GVFS.Platform.Windows;
using GVFS.Common.NamedPipes;
using GVFS.Service.Handlers;
using GVFS.Service.Updates;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Service
{
    [TestFixture]
    public class UpdateCoordinatorTests
    {
        private string parent;
        private string root;
        private string installed;
        private UpdateRecordStore records;
        private UpdateAttempt staged;
        private Operations operations;
        private MockTracer tracer;
        private UpdateCoordinator coordinator;

        [SetUp]
        public void SetUp()
        {
            this.parent = Path.Combine(Path.GetTempPath(), "GVFS.UpdateCoordinatorTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.parent);
            this.root = Path.Combine(this.parent, "broker");
            this.installed = Path.Combine(this.parent, "installed");
            SecurityIdentifier owner = WindowsIdentity.GetCurrent().User;
            this.records = new UpdateRecordStore(this.root, owner, this.installed);
            Version candidate = new Version(2, 1, 200, 1);
            InstallerVerifier verifier = new InstallerVerifier(
                new SecurePackageStaging(this.root, owner, this.installed),
                new SecurityFloorStore(this.root, owner, this.installed),
                new PackageAuthorizationPolicy(),
                _ => new PackageIdentity(PackageAuthorizationPolicy.ExpectedProductName, candidate, PackageAuthorizationPolicy.GetProcessArchitecture()));
            string source = Path.Combine(this.parent, "source.exe");
            File.WriteAllText(source, "test signed installer");
            using (FileStream opened = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                this.staged = new StageUpdateBroker(this.installed, this.records, verifier, owner, () => DateTimeOffset.UtcNow)
                    .Stage(candidate, opened, () => false);
            }

            this.operations = new Operations();
            this.tracer = new MockTracer();
            this.coordinator = new UpdateCoordinator(this.records, this.operations, this.tracer);
        }

        [TearDown]
        public void TearDown()
        {
            this.coordinator.Stop();
            this.tracer.Dispose();
            Directory.Delete(this.parent, true);
        }

        [Test]
        public void OnlyOneLaunchClaimsTheAttempt()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            Assert.Throws<UpdateConflictException>(() => this.coordinator.Launch(this.staged.AttemptId));
            Assert.That(this.operations.Launches, Is.EqualTo(1));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Launching));
            Assert.That(this.operations.Installs, Is.Zero);
        }

        [Test]
        public void BreakawayFailureIsExplicitAndNeverStartsInstaller()
        {
            this.operations.OnLaunch = () => throw new Win32Exception(5, "CREATE_BREAKAWAY_FROM_JOB failed");
            UpdateConflictException error = Assert.Throws<UpdateConflictException>(() => this.coordinator.Launch(this.staged.AttemptId));
            Assert.That(error.InnerException, Is.TypeOf<Win32Exception>());
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().ResultMessage, Does.Contain("BREAKAWAY"));
            Assert.That(this.operations.Installs, Is.Zero);
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().CleanupComplete, Is.True);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PostStartIdentityFailureRevokesOnlyUnclaimedLaunch(bool helperClaimedRunning)
        {
            this.operations.OnLaunch = () =>
            {
                if (helperClaimedRunning)
                {
                    this.records.Transition(this.staged.AttemptId, this.Read().Revision, UpdateAttemptState.Running);
                }

                throw new UpdateProcessStartedException("birth query failed", new Win32Exception(5));
            };
            UpdateConflictException error = Assert.Throws<UpdateConflictException>(() => this.coordinator.Launch(this.staged.AttemptId));
            Assert.That(error.InnerException, Is.TypeOf<UpdateProcessStartedException>());
            Assert.That(this.Read().State, Is.EqualTo(helperClaimedRunning ? UpdateAttemptState.Running : UpdateAttemptState.Failed));
            if (!helperClaimedRunning)
            {
                Assert.Throws<UpdateConflictException>(() => this.coordinator.RunHelper(this.staged.AttemptId));
                this.coordinator.CheckCompletion();
                Assert.That(this.Read().CleanupComplete, Is.True);
            }

            Assert.That(this.operations.Installs, Is.Zero);
        }

        [Test]
        public void AbortedVisibleLaunchClaimRecoversDuringSameServiceLifetimeAfterIoReturns()
        {
            bool failing = true;
            UpdateCoordinator tested = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    if (state == UpdateAttemptState.Launching)
                    {
                        this.records.Transition(id, revision, state, message, pid, birth, exit);
                    }

                    if (failing)
                    {
                        throw new IOException("disk unavailable");
                    }

                    return this.records.Transition(id, revision, state, message, pid, birth, exit);
                },
                () => { },
                (id, revision) => failing ? throw new IOException("flush unavailable") : this.records.Recommit(id, revision));
            UpdateConflictException error = Assert.Throws<UpdateConflictException>(() => tested.Launch(this.staged.AttemptId));
            Assert.That(error.InnerException, Is.TypeOf<IOException>());
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Launching));
            Assert.That(this.Read().HelperProcessId, Is.EqualTo(Environment.ProcessId));
            failing = false;
            tested.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.operations.Launches, Is.Zero);
        }

        [Test]
        public void HelperCanClaimRunningBeforeCreateProcessReturnsWithoutIdentityOverwrite()
        {
            this.operations.OnLaunch = () => this.records.Transition(
                this.staged.AttemptId, this.Read().Revision, UpdateAttemptState.Running,
                helperProcessId: 12345, helperStartTimeUtc: this.staged.CreatedUtc);
            UpdateAttempt result = this.coordinator.Launch(this.staged.AttemptId);
            Assert.That(result.State, Is.EqualTo(UpdateAttemptState.Running));
            Assert.That(result.HelperProcessId, Is.EqualTo(12345));
            Assert.That(result.HelperStartTimeUtc, Is.EqualTo(this.staged.CreatedUtc));
            Assert.That(this.operations.Installs, Is.Zero);
        }

        [Test]
        public void HelperRunningClaimWinsBetweenLauncherSnapshotAndIdentityWrite()
        {
            int identityWrites = 0;
            UpdateCoordinator tested = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    if (state == UpdateAttemptState.Launching && ++identityWrites == 2)
                    {
                        this.records.Transition(id, revision, UpdateAttemptState.Running, helperProcessId: 12345, helperStartTimeUtc: this.staged.CreatedUtc);
                    }

                    return this.records.Transition(id, revision, state, message, pid, birth, exit);
                });
            UpdateAttempt result = tested.Launch(this.staged.AttemptId);
            Assert.That(result.State, Is.EqualTo(UpdateAttemptState.Running));
            Assert.That(result.HelperProcessId, Is.EqualTo(12345));
            Assert.That(identityWrites, Is.EqualTo(2));
            Assert.That(this.operations.Installs, Is.Zero);
        }

        [Test]
        public void HelperRetriesRunningClaimAfterLauncherIdentityRevisionWins()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            bool injected = false;
            UpdateCoordinator tested = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    if (state == UpdateAttemptState.Running && !injected)
                    {
                        injected = true;
                        this.records.Transition(
                            id, revision, UpdateAttemptState.Launching,
                            helperProcessId: 12345, helperStartTimeUtc: this.staged.CreatedUtc);
                    }

                    return this.records.Transition(id, revision, state, message, pid, birth, exit);
                });
            tested.RunHelper(this.staged.AttemptId);
            Assert.That(injected, Is.True);
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.Read().HelperProcessId, Is.EqualTo(Environment.ProcessId));
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [TestCase(0)]
        [TestCase(17)]
        [TestCase(18)]
        [TestCase(19)]
        [TestCase(3010)]
        public void HelperRecordsExactExitAndNeverClaimsSuccess(int exit)
        {
            this.operations.ExitCode = exit;
            this.coordinator.Launch(this.staged.AttemptId);
            Assert.That(this.coordinator.RunHelper(this.staged.AttemptId), Is.EqualTo(exit == 0 ? 0 : 1));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.Read().InstallerExitCode, Is.EqualTo(exit));
            Assert.That(this.Read().HelperProcessId, Is.EqualTo(Environment.ProcessId));
            Assert.That(this.Read().HelperStartTimeUtc, Is.Not.Null);
            Assert.That(File.Exists(this.staged.StagedInstallerPath), Is.True);
            Assert.That(this.operations.Verifications, Is.Zero);
            Assert.Throws<UpdateConflictException>(() => this.coordinator.RunHelper(this.staged.AttemptId));
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [Test]
        public void RestartBeforeInstallerExitWaitsWithoutInferringOutcome()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            this.records.Transition(this.staged.AttemptId, this.Read().Revision, UpdateAttemptState.Running);
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Running));
            Assert.That(this.operations.Verifications, Is.Zero);
            Assert.That(File.Exists(this.staged.StagedInstallerPath), Is.True);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LostHelperReleasesSlotWithExplicitUnknownOutcomeAndNeverRunsInstallerAgain(bool running)
        {
            this.coordinator.Launch(this.staged.AttemptId);
            if (running)
            {
                this.records.Transition(this.staged.AttemptId, this.Read().Revision, UpdateAttemptState.Running);
            }

            this.operations.HelperAlive = false;
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().ResultMessage, Does.Contain("helper was lost"));
            Assert.That(this.Read().InstallerExitCode, Is.Null);
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.operations.Installs, Is.Zero);
            Assert.That(File.Exists(Path.Combine(this.root, UpdateRecordStore.ActiveFileName)), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LaterCapableServiceFinalizesRetainedExitWithoutRepeatingInstaller(bool installedVersionChanged)
        {
            this.Run();
            UpdateCoordinator restarted = new UpdateCoordinator(this.records, this.operations, this.tracer);
            if (installedVersionChanged)
            {
                this.operations.OnVerify = () => throw new InvalidOperationException("The actual installed version differs.");
            }

            restarted.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(installedVersionChanged ? UpdateAttemptState.Failed : UpdateAttemptState.Succeeded));
            Assert.That(this.Read().InstallerExitCode, Is.Zero);
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [Test]
        public void DirectoryNameDoesNotSubstituteForRunningCodeVersion()
        {
            Assert.Throws<InvalidOperationException>(() => WindowsUpdateOperations.VerifyRunningVersion(
                this.staged.ExpectedVersion, new Version(2, 1, 199, 1)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RecoveryAndHelperClaimRaceCannotRunInstallerAfterTerminalLoss(bool recoveryWins)
        {
            this.records.Transition(
                this.staged.AttemptId, this.staged.Revision, UpdateAttemptState.Launching,
                helperProcessId: 12345678, helperStartTimeUtc: DateTimeOffset.UtcNow);
            this.operations.OnLiveness = (pid, _) => pid == Environment.ProcessId;
            UpdateCoordinator helper = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    if (state == UpdateAttemptState.Running && recoveryWins)
                    {
                        this.coordinator.CheckCompletion();
                    }

                    return this.records.Transition(id, revision, state, message, pid, birth, exit);
                });
            this.operations.OnInstall = () =>
            {
                this.coordinator.CheckCompletion();
                Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Running));
            };

            if (recoveryWins)
            {
                Assert.Throws<UpdateConflictException>(() => helper.RunHelper(this.staged.AttemptId));
                Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
                Assert.That(this.operations.Installs, Is.Zero);
            }
            else
            {
                helper.RunHelper(this.staged.AttemptId);
                Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
                Assert.That(this.operations.Installs, Is.EqualTo(1));
            }
        }

        [Test]
        public void ExitZeroNeedsVerificationBeforeSuccessAndCleanup()
        {
            this.Run();
            this.operations.OnVerify = () =>
            {
                Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
                Assert.That(File.Exists(this.staged.StagedInstallerPath), Is.True);
                File.WriteAllText(this.staged.InstallerLogPath, "installer diagnostics");
            };
            this.coordinator.CheckCompletion();
            Assert.That(this.operations.Verifications, Is.EqualTo(1));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Succeeded));
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(File.Exists(this.staged.StagedInstallerPath), Is.False);
            Assert.That(File.ReadAllText(this.staged.InstallerLogPath), Is.EqualTo("installer diagnostics"));
            Assert.That(this.records.ReadCurrent().AttemptId, Is.EqualTo(this.staged.AttemptId));
        }

        [TestCase(18)]
        [TestCase(19)]
        [TestCase(3010)]
        public void NonzeroExitFailsWithoutAcceptingAnyRunningVersion(int exit)
        {
            this.operations.ExitCode = exit;
            this.Run();
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().InstallerExitCode, Is.EqualTo(exit));
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.operations.Verifications, Is.Zero);
        }

        [TestCase("wrong Current")]
        [TestCase("wrong SCM image")]
        [TestCase("wrong service version")]
        [TestCase("untrusted payload signature")]
        public void VerificationFailurePersistsFailureInsteadOfSuccess(string reason)
        {
            this.Run();
            this.operations.OnVerify = () => throw new CryptographicException(reason);
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().ResultMessage, Does.Contain(reason));
            Assert.That(this.Read().CleanupComplete, Is.True);
        }

        [Test]
        public void InstallerMutexBusyDefersVerificationRatherThanFailsUpdate()
        {
            this.Run();
            this.operations.OnVerify = () => throw new ProtectedStateBusyException("installer", new IOException("busy"));
            Assert.Throws<ProtectedStateBusyException>(() => this.coordinator.CheckCompletion());
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            this.operations.OnVerify = null;
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Succeeded));
        }

        [Test]
        public void OfflineTrustDefersFinalizationWithoutAcceptingUnverifiedPayload()
        {
            this.Run();
            this.operations.OnVerify = () => throw new AuthenticodeVerificationException("offline", unchecked((int)0x800B010E));
            Assert.Throws<AuthenticodeVerificationException>(() => this.coordinator.CheckCompletion());
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.Read().CleanupComplete, Is.False);
            this.operations.OnVerify = null;
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Succeeded));
        }

        [Test]
        public void StopRejectsAnUnclaimedRunWithoutChangingItsRecord()
        {
            this.coordinator.Stop();
            Assert.Throws<OperationCanceledException>(() => this.coordinator.Launch(this.staged.AttemptId));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Staged));
            Assert.That(this.operations.Launches, Is.Zero);
        }

        [Test]
        public void StopDuringVerificationDoesNotFinalizeOrWaitForInstaller()
        {
            this.Run();
            this.operations.OnVerify = this.coordinator.Stop;
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.Read().CleanupComplete, Is.False);
        }

        [Test]
        public void PreExecutionTrustFailureIsDurableBeforeDiscard()
        {
            this.operations.OnInstall = () => throw new CryptographicException("revoked");
            this.Run();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().InstallerExitCode, Is.Null);
            Assert.That(this.Read().ResultMessage, Does.Contain("revoked"));
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.tracer.RelatedWarningEvents, Has.Some.Contains("CryptographicException"));
            Assert.That(this.tracer.RelatedEventNames, Does.Contain("UpdateFinalized"));
        }

        [Test]
        public void UnknownExitPreservesRunningRecordAndPackageWithoutRetry()
        {
            this.operations.OnInstall = () => throw new UpdateExecutionUncertainException("unknown exit", new IOException());
            this.coordinator.Launch(this.staged.AttemptId);
            Assert.Throws<UpdateExecutionUncertainException>(() => this.coordinator.RunHelper(this.staged.AttemptId));
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Running));
            Assert.That(File.Exists(this.staged.StagedInstallerPath), Is.True);
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [Test]
        public void KnownExitSurvivesMoreThanFiveTransientResultWriteFailures()
        {
            int failures = 0;
            UpdateCoordinator tested = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    if (state == UpdateAttemptState.InstallerExited && ++failures <= 7)
                    {
                        throw new IOException("transient result failure");
                    }

                    return this.records.Transition(id, revision, state, message, pid, birth, exit);
                },
                () => { });
            this.operations.ExitCode = 17;
            tested.Launch(this.staged.AttemptId);
            tested.RunHelper(this.staged.AttemptId);
            Assert.That(this.Read().InstallerExitCode, Is.EqualTo(17));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.operations.Installs, Is.EqualTo(1));
            int trace = this.tracer.RelatedEventNames.IndexOf("UpdateInstallerExited");
            Assert.That(trace, Is.GreaterThanOrEqualTo(0));
            Assert.That(this.tracer.RelatedEventMetadata[trace]["InstallerExitCode"], Is.EqualTo(17));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void KnownResultRetryBackoffGrowsToFixedMaximum(bool busy)
        {
            int failures = 0;
            System.Collections.Generic.List<int> waits = new System.Collections.Generic.List<int>();
            UpdateCoordinator tested = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    if (state == UpdateAttemptState.InstallerExited && ++failures <= 12)
                    {
                        if (busy)
                        {
                            throw new ProtectedStateBusyException("result", new IOException("unavailable"));
                        }

                        throw new IOException("storage unavailable");
                    }

                    return this.records.Transition(id, revision, state, message, pid, birth, exit);
                },
                () => { },
                resultRetryDelay: delay => waits.Add(delay));
            tested.Launch(this.staged.AttemptId);
            tested.RunHelper(this.staged.AttemptId);
            Assert.That(waits, Is.EqualTo(new[] { 150, 300, 600, 1200, 2400, 4800, 9600, 19200, 38400, 60000, 60000, 60000 }));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [TestCase(0)]
        [TestCase(17)]
        [TestCase(19)]
        [TestCase(3010)]
        [TestCase(-1)]
        public void LostHelperRecoversExactExitFromProtectedReceiptWithoutAnotherInstaller(int exit)
        {
            UpdateAttempt running = this.BeginRunning();
            this.records.WriteInstallerExit(running, exit);
            this.operations.HelperAlive = false;
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().InstallerExitCode, Is.EqualTo(exit));
            Assert.That(this.Read().State, Is.EqualTo(exit == 0 ? UpdateAttemptState.Succeeded : UpdateAttemptState.Failed));
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.operations.Installs, Is.Zero);
        }

        [TestCase("attempt")]
        [TestCase("package")]
        [TestCase("pid")]
        [TestCase("birth")]
        [TestCase("version")]
        [TestCase("schema")]
        [TestCase("corrupt")]
        [TestCase("partial")]
        public void CorruptOrMismatchedExitReceiptNeverSuppliesInstallerResult(string mismatch)
        {
            UpdateAttempt running = this.BeginRunning();
            this.records.WriteInstallerExit(running, 0);
            string path = Path.Combine(this.root, UpdateRecordStore.GetExitReceiptName(running.AttemptId));
            System.Text.Json.Nodes.JsonObject receipt = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)).AsObject();
            switch (mismatch)
            {
                case "attempt": receipt["AttemptId"] = Guid.NewGuid(); break;
                case "package": receipt["PackageId"] = Guid.NewGuid(); break;
                case "pid": receipt["HelperProcessId"] = Environment.ProcessId + 1; break;
                case "birth": receipt["HelperStartTimeUtc"] = running.HelperStartTimeUtc.Value.AddTicks(1); break;
                case "version": receipt["ExpectedVersion"] = "2.1.200.2"; break;
                case "schema": receipt["SchemaVersion"] = 2; break;
                case "partial": receipt.Remove("HelperStartTimeUtc"); break;
            }

            File.WriteAllText(path, mismatch == "corrupt" ? "incomplete JSON" : receipt.ToJsonString());
            this.operations.HelperAlive = false;
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().InstallerExitCode, Is.Null);
            Assert.That(this.Read().ResultMessage, Does.Contain("helper was lost"));
            Assert.That(this.operations.Installs, Is.Zero);
            Assert.That(this.operations.Verifications, Is.Zero);
        }

        [Test]
        public void ReceiptWriteFailureDoesNotLoseSuccessfulMainRecordResult()
        {
            using (FileStream held = new FileStream(
                Path.Combine(this.root, "update-exit.tmp"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                this.Run();
            }

            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.Read().InstallerExitCode, Is.Zero);
            Assert.That(this.tracer.RelatedWarningEvents, Has.Some.Contains("could not persist its exit receipt"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnsafeReceiptObjectNeverBlocksLostHelperFinalization(bool reparse)
        {
            UpdateAttempt running = this.BeginRunning();
            this.records.WriteInstallerExit(running, 0);
            string path = Path.Combine(this.root, UpdateRecordStore.GetExitReceiptName(running.AttemptId));
            if (reparse)
            {
                File.Delete(path);
                string target = Path.Combine(this.parent, "untrusted-receipt-target");
                Directory.CreateDirectory(target);
                Assert.That(DirectoryJunction.TryCreateOrUpdate(path, target, out string error), Is.True, error);
            }
            else
            {
                FileSecurity permissions = new FileInfo(path).GetAccessControl();
                permissions.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
                new FileInfo(path).SetAccessControl(permissions);
            }

            try
            {
                this.operations.HelperAlive = false;
                this.coordinator.CheckCompletion();
                Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
                Assert.That(this.Read().InstallerExitCode, Is.Null);
                Assert.That(this.Read().CleanupComplete, Is.True);
                Assert.That(this.operations.Installs, Is.Zero);
            }
            finally
            {
                if (reparse)
                {
                    Directory.Delete(path);
                }
            }
        }

        [Test]
        public void BusyReceiptReadRemainsRetryableWithoutUnknownOutcome()
        {
            UpdateAttempt running = this.BeginRunning();
            this.records.WriteInstallerExit(running, 0);
            this.operations.HelperAlive = false;
            using (FileStream held = new FileStream(
                Path.Combine(this.root, UpdateRecordStore.GetExitReceiptName(running.AttemptId)),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<ProtectedStateBusyException>(() => this.coordinator.CheckCompletion());
                Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Running));
            }

            this.coordinator.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Succeeded));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void KilledPersistenceHelperLeavesValidRecordForNextServiceStart(bool keepReceipt)
        {
            this.coordinator.Launch(this.staged.AttemptId);
            string eventName = "Local\\GVFS.UpdatePersistence." + Guid.NewGuid().ToString("N");
            using (EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, eventName))
            {
                ProcessStartInfo start = new ProcessStartInfo(Environment.ProcessPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = AppContext.BaseDirectory
                };
                start.ArgumentList.Add("--update-persistence-probe");
                start.ArgumentList.Add(this.parent);
                start.ArgumentList.Add(this.staged.AttemptId.ToString("N"));
                start.ArgumentList.Add(eventName);
                using (Process child = Process.Start(start))
                {
                    try
                    {
                        Assert.That(ready.WaitOne(TimeSpan.FromSeconds(30)), Is.True);
                        Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Running));
                        if (!keepReceipt)
                        {
                            File.Delete(Path.Combine(this.root, UpdateRecordStore.GetExitReceiptName(this.staged.AttemptId)));
                        }
                    }
                    finally
                    {
                        if (!child.HasExited)
                        {
                            child.Kill();
                        }

                        Assert.That(child.WaitForExit(30000), Is.True);
                    }
                }
            }

            this.operations.OnLiveness = ProcessHandleHelper.IsSameProcessAlive;
            UpdateCoordinator restarted = new UpdateCoordinator(this.records, this.operations, this.tracer);
            restarted.CheckCompletion();
            Assert.That(this.Read().State, Is.EqualTo(keepReceipt ? UpdateAttemptState.Succeeded : UpdateAttemptState.Failed));
            Assert.That(this.Read().InstallerExitCode, Is.EqualTo(keepReceipt ? (int?)0 : null));
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.operations.Installs, Is.Zero);
        }

        internal static bool TryRunPersistenceChild(string[] args)
        {
            if (args.Length != 4 || args[0] != "--update-persistence-probe")
            {
                return false;
            }

            SecurityIdentifier owner = WindowsIdentity.GetCurrent().User;
            UpdateRecordStore records = new UpdateRecordStore(
                Path.Combine(args[1], "broker"), owner, Path.Combine(args[1], "installed"));
            using (MockTracer tracer = new MockTracer())
            using (EventWaitHandle ready = EventWaitHandle.OpenExisting(args[3]))
            {
                UpdateCoordinator coordinator = new UpdateCoordinator(
                    records, new Operations(), tracer,
                    (id, revision, state, message, pid, birth, exit) => state == UpdateAttemptState.InstallerExited
                        ? throw new IOException("Test-owned result write interruption.")
                        : records.Transition(id, revision, state, message, pid, birth, exit),
                    resultRetryDelay: _ =>
                    {
                        ready.Set();
                        Thread.Sleep(60000);
                    });
                coordinator.RunHelper(Guid.ParseExact(args[2], "N"));
            }

            return true;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ResultWriteReconcilesVisibleCommitAndRetriesBusyWithoutRepeatingInstaller(bool commitBeforeError)
        {
            bool injected = false;
            int delays = 0;
            UpdateCoordinator tested = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    if (state == UpdateAttemptState.InstallerExited && !injected)
                    {
                        injected = true;
                        if (commitBeforeError)
                        {
                            this.records.Transition(id, revision, state, message, pid, birth, exit);
                            throw new IOException("flush failed after visible rename");
                        }

                        throw new ProtectedStateBusyException("record", new IOException("busy"));
                    }

                    return this.records.Transition(id, revision, state, message, pid, birth, exit);
                },
                () => ++delays);
            tested.Launch(this.staged.AttemptId);
            tested.RunHelper(this.staged.AttemptId);
            Assert.That(injected, Is.True);
            Assert.That(delays, Is.GreaterThan(0));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.Read().InstallerExitCode, Is.Zero);
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [TestCase(UpdateAttemptState.Launching)]
        [TestCase(UpdateAttemptState.Running)]
        [TestCase(UpdateAttemptState.InstallerExited)]
        public void BusyAfterVisibleWriteReconcilesBeforeAnyExternalOperationRepeats(UpdateAttemptState injectedState)
        {
            bool injected = false;
            UpdateCoordinator tested = new UpdateCoordinator(
                this.records, this.operations, this.tracer,
                (id, revision, state, message, pid, birth, exit) =>
                {
                    UpdateAttempt updated = this.records.Transition(id, revision, state, message, pid, birth, exit);
                    if (state == injectedState && !injected)
                    {
                        injected = true;
                        throw new ProtectedStateBusyException("committed record", new IOException("final flush sharing failure"));
                    }

                    return updated;
                },
                () => { });
            tested.Launch(this.staged.AttemptId);
            tested.RunHelper(this.staged.AttemptId);
            Assert.That(injected, Is.True);
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.InstallerExited));
            Assert.That(this.operations.Launches, Is.EqualTo(1));
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [Test]
        public void CleanupFailureKeepsTerminalOutcomeAndRetriesWithoutReverification()
        {
            this.Run();
            string unexpected = Path.Combine(Path.GetDirectoryName(this.staged.StagedInstallerPath), "unexpected");
            File.WriteAllText(unexpected, "do not delete unknown files");
            Assert.Throws<IOException>(() => this.coordinator.CheckCompletion());
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Succeeded));
            Assert.That(this.Read().CleanupComplete, Is.False);
            File.Delete(unexpected);
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(this.operations.Verifications, Is.EqualTo(1));
            Assert.That(this.operations.Installs, Is.EqualTo(1));
        }

        [Test]
        public void TerminalStateMustRecommitBeforeAnyStagedBytesAreDiscarded()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            this.records.Transition(this.staged.AttemptId, this.Read().Revision, UpdateAttemptState.Failed, "launch failed");
            using (FileStream held = new FileStream(
                Path.Combine(this.root, "update-record.tmp"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<ProtectedStateBusyException>(() => this.records.CleanupTerminal(this.staged.AttemptId));
                Assert.That(File.Exists(this.staged.StagedInstallerPath), Is.True);
            }

            this.coordinator.CheckCompletion();
            Assert.That(this.Read().CleanupComplete, Is.True);
        }

        [Test]
        public void RestartCompletesActiveCleanupJournalEvenAfterCleanupCompleteMarker()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            UpdateAttempt failed = this.records.Transition(
                this.staged.AttemptId, this.Read().Revision, UpdateAttemptState.Failed, "launch failed");
            failed.CleanupComplete = true;
            File.WriteAllText(Path.Combine(this.root, UpdateRecordStore.ActiveFileName), JsonSerializer.Serialize(failed));
            this.coordinator.CheckCompletion();
            Assert.That(File.Exists(Path.Combine(this.root, UpdateRecordStore.ActiveFileName)), Is.False);
            Assert.That(this.Read().CleanupComplete, Is.True);
            Assert.That(File.Exists(this.staged.StagedInstallerPath), Is.False);
        }

        [Test]
        public void PersistentMonitorFailureBacksOffAndDoesNotRepeatTheSameWarning()
        {
            File.WriteAllText(Path.Combine(this.root, UpdateRecordStore.ActiveFileName), "corrupt record");
            int waits = 0;
            int lastDelay = 0;
            this.coordinator.RunCompletionMonitor(delay =>
            {
                ++waits;
                Assert.That(delay, Is.GreaterThanOrEqualTo(lastDelay));
                lastDelay = delay;
                if (waits == 8)
                {
                    this.coordinator.Stop();
                }
            });
            Assert.That(this.tracer.RelatedWarningEvents, Has.Count.EqualTo(1));
            Assert.That(lastDelay, Is.EqualTo(60000));
        }

        [Test]
        public void CompletedHistoryDoesNotNeedMonitorReads()
        {
            this.Run();
            this.coordinator.CheckCompletion();
            File.WriteAllText(Path.Combine(this.root, UpdateRecordStore.LatestFileName), "newer incompatible history");
            Assert.DoesNotThrow(() => this.coordinator.CheckCompletion());
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task RunHandlerRejectsNetworkOrMissingCallerBeforeLaunch(bool missing)
        {
            bool impersonated = false;
            NamedPipeMessages.RunUpdateRequest.Response result = await this.SendRun(
                new NamedPipeMessages.RunUpdateRequest { AttemptId = this.staged.AttemptId.ToString("N") }.ToMessage(),
                () =>
                {
                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent(true))
                    {
                        impersonated = identity != null;
                    }

                    return missing ? null : new IdentityReferenceCollection
                    {
                        new SecurityIdentifier(WellKnownSidType.NetworkSid, null)
                    };
                });
            Assert.That(impersonated, Is.True);
            Assert.That(result.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(result.ErrorMessage, Does.Contain("local Windows caller"));
            Assert.That(this.operations.Launches, Is.Zero);
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Staged));
        }

        [Test]
        public async Task RunHandlerRevertsBeforeProtectedLaunchAndReturnsCanonicalAttempt()
        {
            this.operations.OnLaunch = () =>
            {
                using (WindowsIdentity caller = WindowsIdentity.GetCurrent(true))
                {
                    Assert.That(caller, Is.Null);
                }
            };
            NamedPipeMessages.RunUpdateRequest.Response response = await this.SendRun(
                new NamedPipeMessages.RunUpdateRequest { AttemptId = this.staged.AttemptId.ToString("N") }.ToMessage());
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Success));
            Assert.That(response.AttemptId, Is.EqualTo(this.staged.AttemptId.ToString("N")));
            Assert.That(this.operations.Launches, Is.EqualTo(1));
        }

        [Test]
        public async Task RunHandlerRedactsProtectedFailuresAndExposesRetryableBusy()
        {
            using (FileStream gate = new FileStream(Path.Combine(this.root, UpdateRecordStore.ActiveFileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                NamedPipeMessages.RunUpdateRequest.Response response = await this.SendRun(
                    new NamedPipeMessages.RunUpdateRequest { AttemptId = this.staged.AttemptId.ToString("N") }.ToMessage());
                Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
                Assert.That(response.Retryable, Is.True);
                Assert.That(response.ErrorMessage, Does.Not.Contain(this.root));
                Assert.That(response.ErrorMessage, Does.Contain("Query update status"));
                Assert.That(this.operations.Launches, Is.Zero);
            }
        }

        [Test]
        public async Task BusyAfterAcceptedLaunchDoesNotAdvertiseSameAttemptAsRetryable()
        {
            this.operations.OnLaunch = () => throw new ProtectedStateBusyException("private image path", new IOException("busy"));
            NamedPipeMessages.RunUpdateRequest.Response response = await this.SendRun(
                new NamedPipeMessages.RunUpdateRequest { AttemptId = this.staged.AttemptId.ToString("N") }.ToMessage());
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.Retryable, Is.False);
            Assert.That(response.ErrorMessage, Does.Not.Contain("private image path"));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.operations.Installs, Is.Zero);
        }

        [Test]
        public async Task OversizedRunBodyNeverReachesCallerOrLaunch()
        {
            NamedPipeMessages.RunUpdateRequest.Response response = await this.SendRun(
                new NamedPipeMessages.Message(NamedPipeMessages.RunUpdateRequest.Header, new string(' ', 1025)),
                () => throw new InvalidOperationException("The caller probe must not run."));
            Assert.That(response.State, Is.EqualTo(NamedPipeMessages.CompletionState.Failure));
            Assert.That(response.ErrorMessage, Does.Contain("too large"));
            Assert.That(this.operations.Launches, Is.Zero);
        }

        [Test]
        public void InstallerArgumentsAreFixedAndLogIsOneArgument()
        {
            System.Diagnostics.ProcessStartInfo start = WindowsUpdateOperations.CreateInstallerStartInfo(
                @"C:\protected\package.exe", @"C:\protected", @"C:\protected logs\attempt.log");
            Assert.That(start.ArgumentList, Is.EqualTo(new[]
            {
                "/VERYSILENT", "/SUPPRESSMSGBOXES", "/STAGEIFMOUNTED=true", @"/LOG=C:\protected logs\attempt.log"
            }));
            Assert.That(start.UseShellExecute, Is.False);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("00000000000000000000000000000000")]
        [TestCase(@"..\active-update.json")]
        [TestCase("FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF")]
        public void HelperRecordArgumentRejectsAnythingExceptCanonicalAttemptId(string text)
        {
            Assert.Throws<InvalidDataException>(() => RunUpdateHandler.ParseAttemptId(text));
        }

        private UpdateAttempt Read()
        {
            return this.records.Read(this.staged.AttemptId);
        }

        private UpdateAttempt BeginRunning()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            using (Process process = Process.GetCurrentProcess())
            {
                return this.records.Transition(
                    this.staged.AttemptId, this.Read().Revision, UpdateAttemptState.Running,
                    helperProcessId: process.Id, helperStartTimeUtc: ProcessHandleHelper.GetCreationTimeUtc(process.SafeHandle));
            }
        }

        private void Run()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            this.coordinator.RunHelper(this.staged.AttemptId);
        }

        private async Task<NamedPipeMessages.RunUpdateRequest.Response> SendRun(
            NamedPipeMessages.Message request, Func<IdentityReferenceCollection> groups = null)
        {
            groups ??= () =>
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent(true))
                {
                    return identity?.Groups;
                }
            };
            string name = "GVFS.RunUpdateTests." + Guid.NewGuid().ToString("N");
            using (NamedPipeServerStream server = new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096))
            using (NamedPipeClient client = new NamedPipeClient(name))
            {
                Task connected = server.WaitForConnectionAsync();
                Assert.That(client.Connect(), Is.True);
                await connected;
                client.SendRequest(request);
                NamedPipeServer.Connection connection = new NamedPipeServer.Connection(server, this.tracer, () => false);
                new RunUpdateHandler(this.coordinator, groups).Run(this.tracer, connection.ReadMessage(), connection);
                NamedPipeMessages.Message message = client.ReadResponse();
                Assert.That(message.Header, Is.EqualTo("RunUpdateRequestResponse"));
                return NamedPipeMessages.RunUpdateRequest.Response.FromMessage(message);
            }
        }

        private sealed class Operations : IUpdateOperations
        {
            public int Launches;
            public int Installs;
            public int Verifications;
            public int ExitCode;
            public Action OnLaunch;
            public Action OnInstall;
            public Action OnVerify;

            public bool HelperAlive = true;
            public Func<int, DateTimeOffset, bool> OnLiveness;

            public (int ProcessId, DateTimeOffset Birth) LaunchHelper(Guid attemptId)
            {
                ++this.Launches;
                this.OnLaunch?.Invoke();
                return (Environment.ProcessId, DateTimeOffset.UtcNow);
            }

            public int Install(UpdateAttempt attempt)
            {
                ++this.Installs;
                this.OnInstall?.Invoke();
                return this.ExitCode;
            }

            public void VerifyInstallation(UpdateAttempt attempt)
            {
                ++this.Verifications;
                this.OnVerify?.Invoke();
            }

            public bool IsHelperAlive(int processId, DateTimeOffset birth)
            {
                return this.OnLiveness?.Invoke(processId, birth) ?? this.HelperAlive;
            }
        }
    }
}
