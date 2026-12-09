using GVFS.Platform.Windows;
using GVFS.Service.Handlers;
using GVFS.Service.Updates;
using GVFS.UnitTests.Mock.Common;
using NUnit.Framework;
using System;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Security.Principal;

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
            Assert.Throws<Win32Exception>(() => this.coordinator.Launch(this.staged.AttemptId));
            Assert.That(this.Read().State, Is.EqualTo(UpdateAttemptState.Failed));
            Assert.That(this.Read().ResultMessage, Does.Contain("BREAKAWAY"));
            Assert.That(this.operations.Installs, Is.Zero);
            this.coordinator.CheckCompletion();
            Assert.That(this.Read().CleanupComplete, Is.True);
        }

        [TestCase(0)]
        [TestCase(18)]
        [TestCase(19)]
        [TestCase(3010)]
        public void HelperRecordsExactExitAndNeverClaimsSuccess(int exit)
        {
            this.operations.ExitCode = exit;
            this.Run();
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

        private void Run()
        {
            this.coordinator.Launch(this.staged.AttemptId);
            this.coordinator.RunHelper(this.staged.AttemptId);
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
