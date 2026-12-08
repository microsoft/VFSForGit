using GVFS.Platform.Windows;
using System;
using System.ComponentModel;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;

namespace GVFS.Service.Updates
{
    public sealed class StageUpdateBroker
    {
        internal static readonly TimeSpan StagedLifetime = TimeSpan.FromHours(24);
        private readonly string installRoot;
        private readonly UpdateRecordStore records;
        private readonly InstallerVerifier verifier;
        private readonly SecurityIdentifier additionalTrustedOwner;
        private readonly Func<DateTimeOffset> utcNow;

        public StageUpdateBroker()
            : this(SecurePackageStaging.GetCurrentInstallRoot())
        {
        }

        private StageUpdateBroker(string installRoot)
            : this(installRoot, new UpdateRecordStore(installRoot), new InstallerVerifier(installRoot), null, () => DateTimeOffset.UtcNow)
        {
        }

        internal StageUpdateBroker(
            string installRoot,
            UpdateRecordStore records,
            InstallerVerifier verifier,
            SecurityIdentifier additionalTrustedOwner,
            Func<DateTimeOffset> utcNow)
        {
            this.installRoot = installRoot;
            this.records = records;
            this.verifier = verifier;
            this.additionalTrustedOwner = additionalTrustedOwner;
            this.utcNow = utcNow;
        }

        public void Initialize()
        {
            this.verifier.InitializeSecurityFloor();
        }

        internal UpdateAttempt Stage(Version version, FileStream openedAsCaller, Func<bool> isCancelled)
        {
            this.EnsureVersionAbsent(version);
            this.Initialize();
            // This is the record gate, NOT the installer's mutex. Keep it
            // through staging so a new owner can recover Staging after a crash.
            using (UpdateRecordStore.Session session = this.records.Acquire())
            {
                DateTimeOffset now = this.utcNow();
                UpdateAttempt active = session.ReadActive();
                if (active?.State == UpdateAttemptState.Staging ||
                    (active?.State == UpdateAttemptState.Staged && now - active.CreatedUtc >= StagedLifetime))
                {
                    active = session.Transition(
                        active.AttemptId, active.Revision, UpdateAttemptState.Failed, now,
                        active.State == UpdateAttemptState.Staging
                            ? "Staging stopped before it completed."
                            : "The staged update expired after 24 hours without a run request.");
                }

                if (active != null && UpdateRecordStore.IsTerminal(active.State))
                {
                    session.CleanupTerminal(active.AttemptId);
                    active = null;
                }

                if (active != null)
                {
                    throw new UpdateConflictException(
                        $"Update attempt {active.AttemptId:N} for version {active.ExpectedVersion} is active ({active.State}). " +
                        "A second package cannot be staged.");
                }

                ThrowIfCancelled(isCancelled);
                this.EnsureVersionAbsent(version);
                UpdateAttempt attempt = session.Reserve(version, now);
                try
                {
                    using (AuthorizedPackage package = this.verifier.VerifyAndStage(openedAsCaller, version, attempt.PackageId))
                    {
                        ThrowIfCancelled(isCancelled);
                        this.EnsureVersionAbsent(version);
                        package.Retain();
                        return session.Transition(attempt.AttemptId, attempt.Revision, UpdateAttemptState.Staged, this.utcNow());
                    }
                }
                catch (Exception failure) when (IsOperationFailure(failure))
                {
                    try
                    {
                        session.Transition(
                            attempt.AttemptId, attempt.Revision, UpdateAttemptState.Failed, this.utcNow(),
                            "Package staging failed: " + LimitDiagnostic(failure.Message));
                        session.CleanupTerminal(attempt.AttemptId);
                    }
                    catch (Exception cleanupFailure) when (IsOperationFailure(cleanupFailure))
                    {
                        throw new AggregateException("Update staging and terminal cleanup both failed.", failure, cleanupFailure);
                    }

                    throw;
                }
            }
        }

        internal static bool IsOperationFailure(Exception error)
        {
            return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is SecurityException ||
                error is CryptographicException || error is InvalidOperationException || error is Win32Exception ||
                error is AggregateException || error is OperationCanceledException;
        }

        private static string LimitDiagnostic(string text)
        {
            return text.Length <= 4000 ? text : text.Substring(0, 4000);
        }

        private static void ThrowIfCancelled(Func<bool> isCancelled)
        {
            if (isCancelled())
            {
                throw new OperationCanceledException("The update request stopped before staging completed.");
            }
        }

        private void EnsureVersionAbsent(Version version)
        {
            string path = InstallLayout.GetVersionDirectory(this.installRoot, version.ToString());
            ProtectedDirectory.GetCanonicalPath(InstallLayout.GetVersionsDirectory(this.installRoot), this.additionalTrustedOwner);
            try
            {
                File.GetAttributes(path);
            }
            catch (FileNotFoundException)
            {
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }

            throw new InvalidOperationException(
                $"Version {version} already exists in Versions. The update broker cannot overwrite an active or retained payload. " +
                "For a repair, run the installer directly as an administrator.");
        }
    }
}
