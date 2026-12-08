using GVFS.Platform.Windows;
using System;
using System.IO;
using System.Security.Principal;
using System.Text.Json;

namespace GVFS.Service.Updates
{
    public sealed class UpdateRecordStore
    {
        internal const string ActiveFileName = "active-update.json";
        internal const string GateFileName = "update-record.lock";
        private const int MaximumRecordBytes = 32768;
        private readonly string rootPath;
        private readonly string installRoot;
        private readonly SecurityIdentifier additionalTrustedOwner;
        private readonly SecurePackageStaging staging;

        public UpdateRecordStore(string installRoot)
            : this(SecurePackageStaging.MachineRootPath, null, installRoot)
        {
        }

        internal UpdateRecordStore(string rootPath, SecurityIdentifier additionalTrustedOwner, string installRoot)
        {
            this.rootPath = rootPath;
            this.installRoot = installRoot;
            this.additionalTrustedOwner = additionalTrustedOwner;
            this.staging = new SecurePackageStaging(rootPath, additionalTrustedOwner, installRoot);
        }

        public UpdateAttempt Read(Guid attemptId)
        {
            ValidateId(attemptId);
            using (Session session = this.Acquire())
            {
                return session.Read(attemptId);
            }
        }

        public UpdateAttempt Transition(
            Guid attemptId,
            long expectedRevision,
            UpdateAttemptState nextState,
            string resultMessage = null,
            int? helperProcessId = null,
            DateTimeOffset? helperStartTimeUtc = null,
            int? installerExitCode = null)
        {
            using (Session session = this.Acquire())
            {
                return session.Transition(
                    attemptId, expectedRevision, nextState, DateTimeOffset.UtcNow,
                    resultMessage, helperProcessId, helperStartTimeUtc, installerExitCode);
            }
        }

        public UpdateAttempt CleanupTerminal(Guid attemptId)
        {
            using (Session session = this.Acquire())
            {
                return session.CleanupTerminal(attemptId);
            }
        }

        internal Session Acquire()
        {
            SecurePackageStaging.ValidateRootForInstall(this.rootPath, this.installRoot, this.additionalTrustedOwner);
            ProtectedDirectory root = ProtectedDirectory.OpenOrCreate(this.rootPath, this.additionalTrustedOwner);
            try
            {
                return new Session(this, root, root.OpenFile(GateFileName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch
            {
                root.Dispose();
                throw;
            }
        }

        internal static bool IsTerminal(UpdateAttemptState state)
        {
            return state == UpdateAttemptState.Succeeded || state == UpdateAttemptState.Failed;
        }

        internal static Version ParseVersion(string text)
        {
            if (!InstallLayout.IsValidVersionDirectoryName(text) ||
                !Version.TryParse(text, out Version version) ||
                !PackageAuthorizationPolicy.IsPackageVersion(version) ||
                !string.Equals(text, version.ToString(), StringComparison.Ordinal))
            {
                throw new InvalidDataException("The expected version must be a canonical four-part PE version.");
            }

            return version;
        }

        private static void ValidateId(Guid id)
        {
            if (id == Guid.Empty)
            {
                throw new InvalidDataException("An update attempt ID is required.");
            }
        }

        private void Validate(UpdateAttempt record)
        {
            if (record == null || record.SchemaVersion != 1 || record.AttemptId == Guid.Empty ||
                record.PackageId == Guid.Empty || record.Revision < 1 || !Enum.IsDefined(record.State) ||
                record.CreatedUtc == default || record.CreatedUtc.Offset != TimeSpan.Zero ||
                record.UpdatedUtc < record.CreatedUtc || record.UpdatedUtc.Offset != TimeSpan.Zero ||
                (IsTerminal(record.State) != record.CompletedUtc.HasValue) ||
                (record.CleanupComplete && !IsTerminal(record.State)) ||
                (record.HelperProcessId.HasValue != record.HelperStartTimeUtc.HasValue) ||
                record.HelperProcessId <= 0 ||
                record.ResultMessage?.Length > 4096 ||
                !string.Equals(record.StagedInstallerPath, this.staging.GetInstallerPath(record.PackageId), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(record.InstallerLogPath, this.GetLogPath(record.AttemptId), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The protected update record is corrupt or has an unsupported schema.");
            }

            ParseVersion(record.ExpectedVersion);
        }

        private string GetLogPath(Guid id)
        {
            return Path.Combine(this.rootPath, "attempt-" + id.ToString("N") + ".log");
        }

        internal sealed class Session : IDisposable
        {
            private readonly UpdateRecordStore store;
            private readonly ProtectedDirectory root;
            private readonly FileStream gate;

            internal Session(UpdateRecordStore store, ProtectedDirectory root, FileStream gate)
            {
                this.store = store;
                this.root = root;
                this.gate = gate;
            }

            public void Dispose()
            {
                this.gate.Dispose();
                this.root.Dispose();
            }

            internal UpdateAttempt ReadActive()
            {
                return this.ReadFile(ActiveFileName, true);
            }

            internal UpdateAttempt Read(Guid id)
            {
                ValidateId(id);
                UpdateAttempt active = this.ReadActive();
                if (active?.AttemptId == id)
                {
                    return active;
                }

                UpdateAttempt archived = this.ReadFile(GetArchiveName(id), false);
                if (archived.AttemptId != id || !archived.CleanupComplete)
                {
                    throw new InvalidDataException("The archived update record does not match the requested attempt.");
                }

                return archived;
            }

            internal UpdateAttempt Reserve(Version version, DateTimeOffset now)
            {
                if (this.ReadActive() != null)
                {
                    throw new UpdateConflictException("Another update attempt is active. Query its result or retry after it ends.");
                }

                Guid attemptId = Guid.NewGuid();
                Guid packageId = Guid.NewGuid();
                UpdateAttempt record = new UpdateAttempt
                {
                    AttemptId = attemptId,
                    PackageId = packageId,
                    Revision = 1,
                    State = UpdateAttemptState.Staging,
                    ExpectedVersion = version.ToString(),
                    StagedInstallerPath = this.store.staging.GetInstallerPath(packageId),
                    InstallerLogPath = this.store.GetLogPath(attemptId),
                    CreatedUtc = now,
                    UpdatedUtc = now
                };
                this.WriteFile(ActiveFileName, record);
                return record;
            }

            internal UpdateAttempt Transition(
                Guid id,
                long revision,
                UpdateAttemptState next,
                DateTimeOffset now,
                string message = null,
                int? helperProcessId = null,
                DateTimeOffset? helperStartTimeUtc = null,
                int? installerExitCode = null)
            {
                UpdateAttempt record = this.ReadActive();
                if (record?.AttemptId != id || record.Revision != revision)
                {
                    throw new UpdateConflictException("The update attempt changed. Read its current state before retry.");
                }

                bool allowed = next == UpdateAttemptState.Failed && !IsTerminal(record.State);
                allowed |= (record.State, next) switch
                {
                    (UpdateAttemptState.Staging, UpdateAttemptState.Staged) => true,
                    (UpdateAttemptState.Staged, UpdateAttemptState.Launching) => true,
                    (UpdateAttemptState.Launching, UpdateAttemptState.Running) => true,
                    (UpdateAttemptState.Running, UpdateAttemptState.InstallerExited) => true,
                    (UpdateAttemptState.InstallerExited, UpdateAttemptState.Succeeded) => true,
                    _ => false
                };
                if (!allowed)
                {
                    throw new UpdateConflictException($"The update cannot change from {record.State} to {next}.");
                }

                record.State = next;
                record.Revision = checked(record.Revision + 1);
                record.UpdatedUtc = now > record.UpdatedUtc ? now : record.UpdatedUtc;
                record.ResultMessage = message;
                record.HelperProcessId = helperProcessId ?? record.HelperProcessId;
                record.HelperStartTimeUtc = helperStartTimeUtc ?? record.HelperStartTimeUtc;
                record.InstallerExitCode = installerExitCode ?? record.InstallerExitCode;
                if (IsTerminal(next))
                {
                    record.CompletedUtc = record.UpdatedUtc;
                }

                this.WriteFile(ActiveFileName, record);
                return record;
            }

            internal UpdateAttempt CleanupTerminal(Guid id)
            {
                UpdateAttempt record = this.Read(id);
                if (!IsTerminal(record.State))
                {
                    throw new UpdateConflictException("The update must have a durable terminal result before package cleanup.");
                }

                this.store.staging.Discard(record.PackageId);
                if (!record.CleanupComplete)
                {
                    record.CleanupComplete = true;
                    record.Revision = checked(record.Revision + 1);
                    this.WriteFile(ActiveFileName, record);
                }

                // Archive before release. A crash at any earlier point leaves
                // the active record as a retryable cleanup journal.
                this.WriteFile(GetArchiveName(id), record);
                UpdateAttempt active = this.ReadActive();
                if (active?.AttemptId == id)
                {
                    File.Delete(this.root.GetChildPath(ActiveFileName));
                }

                return record;
            }

            private static string GetArchiveName(Guid id)
            {
                return "attempt-" + id.ToString("N") + ".json";
            }

            private UpdateAttempt ReadFile(string name, bool allowMissing)
            {
                try
                {
                    using (FileStream file = this.root.OpenFile(name, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (file.Length > MaximumRecordBytes)
                        {
                            throw new InvalidDataException("The protected update record is too large.");
                        }

                        UpdateAttempt record = JsonSerializer.Deserialize(file, ServiceJsonContext.Default.UpdateAttempt);
                        this.store.Validate(record);
                        return record;
                    }
                }
                catch (FileNotFoundException) when (allowMissing)
                {
                    return null;
                }
            }

            private void WriteFile(string name, UpdateAttempt record)
            {
                this.store.Validate(record);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, ServiceJsonContext.Default.UpdateAttempt);
                if (bytes.Length > MaximumRecordBytes)
                {
                    throw new InvalidDataException("The protected update record is too large.");
                }

                const string TemporaryName = "update-record.tmp";
                // A fixed protected scratch file cannot accumulate after crashes.
                using (FileStream file = this.root.OpenFile(TemporaryName, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    file.SetLength(0);
                    file.Write(bytes);
                    file.Flush(true);
                }

                this.root.CommitFile(TemporaryName, name);
            }
        }
    }
}
