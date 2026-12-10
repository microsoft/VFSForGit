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
        internal const string LastFailureFileName = "last-stage-failure.json";
        internal const string LatestFileName = "latest-update.json";
        private const int MaximumRecordBytes = 32768;
        private readonly string rootPath;
        private readonly string installRoot;
        private readonly SecurityIdentifier additionalTrustedOwner;
        private readonly SecurePackageStaging staging;
        private readonly Action afterSnapshotOpen;

        public UpdateRecordStore(string installRoot)
            : this(SecurePackageStaging.MachineRootPath, null, installRoot)
        {
        }

        internal UpdateRecordStore(
            string rootPath, SecurityIdentifier additionalTrustedOwner, string installRoot, Action afterSnapshotOpen = null)
        {
            this.rootPath = rootPath;
            this.installRoot = installRoot;
            this.additionalTrustedOwner = additionalTrustedOwner;
            this.staging = new SecurePackageStaging(rootPath, additionalTrustedOwner, installRoot);
            this.afterSnapshotOpen = afterSnapshotOpen;
        }

        public UpdateAttempt Read(Guid attemptId)
        {
            ValidateId(attemptId);
            using (Session session = this.OpenSnapshot())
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
            if (nextState == UpdateAttemptState.Staged || nextState == UpdateAttemptState.Staging)
            {
                throw new UpdateConflictException("Only verified broker staging can publish a Staged attempt.");
            }

            using (Session session = this.Acquire())
            {
                return session.Transition(
                    attemptId, expectedRevision, nextState, DateTimeOffset.UtcNow,
                    resultMessage, helperProcessId, helperStartTimeUtc, installerExitCode);
            }
        }

        public UpdateAttempt ReadCurrent()
        {
            using (Session session = this.OpenSnapshot())
            {
                return session.ReadActive() ?? session.ReadLatest() ?? session.ReadLastFailure();
            }
        }

        internal UpdateAttempt ReadActiveSnapshot()
        {
            using (Session session = this.OpenSnapshot())
            {
                return session.ReadActive();
            }
        }

        public UpdateAttempt CleanupTerminal(Guid attemptId)
        {
            using (Session session = this.Acquire())
            {
                return session.CleanupTerminal(attemptId);
            }
        }

        internal UpdateAttempt Recommit(Guid attemptId, long revision)
        {
            using (Session session = this.Acquire())
            {
                return session.Recommit(attemptId, revision);
            }
        }

        internal void WriteInstallerExit(UpdateAttempt attempt, int exitCode)
        {
            using (Session session = this.Acquire())
            {
                session.WriteInstallerExit(attempt, exitCode);
            }
        }

        internal int? ReadInstallerExit(UpdateAttempt attempt, out string diagnostic)
        {
            using (Session session = this.OpenSnapshot())
            {
                return session.ReadInstallerExit(attempt, out diagnostic);
            }
        }

        internal static string GetExitReceiptName(Guid id)
        {
            ValidateId(id);
            return "attempt-" + id.ToString("N") + ".exit.log";
        }

        internal Session Acquire()
        {
            ProtectedDirectory root = this.OpenRoot();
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

        private Session OpenSnapshot()
        {
            return new Session(this, this.OpenRoot(), null);
        }

        private ProtectedDirectory OpenRoot()
        {
            SecurePackageStaging.ValidateRootForInstall(this.rootPath, this.installRoot, this.additionalTrustedOwner);
            return ProtectedDirectory.OpenOrCreate(this.rootPath, this.additionalTrustedOwner);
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
            if (record == null || record.SchemaVersion != UpdateAttempt.CurrentSchemaVersion || record.AttemptId == Guid.Empty ||
                record.PackageId == Guid.Empty || record.Revision < 1 || record.Revision == long.MaxValue || !Enum.IsDefined(record.State) ||
                record.CreatedUtc == default || record.CreatedUtc.Offset != TimeSpan.Zero ||
                record.UpdatedUtc < record.CreatedUtc || record.UpdatedUtc.Offset != TimeSpan.Zero ||
                (IsTerminal(record.State) != record.CompletedUtc.HasValue) ||
                (record.State != UpdateAttemptState.Staging && record.State != UpdateAttemptState.Failed && !record.WasStaged) ||
                (record.State == UpdateAttemptState.Staging && record.WasStaged) ||
                (record.CompletedUtc.HasValue && (record.CompletedUtc.Value.Offset != TimeSpan.Zero || record.CompletedUtc.Value < record.CreatedUtc)) ||
                (record.HelperStartTimeUtc.HasValue && (record.HelperStartTimeUtc.Value.Offset != TimeSpan.Zero || record.HelperStartTimeUtc.Value == default)) ||
                (record.CleanupComplete && !IsTerminal(record.State)) ||
                (record.HelperProcessId.HasValue != record.HelperStartTimeUtc.HasValue) ||
                record.HelperProcessId <= 0 ||
                record.ResultMessage?.Length > UpdateAttempt.MaximumDiagnosticCharacters ||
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
                this.gate?.Dispose();
                this.root.Dispose();
            }

            internal UpdateAttempt ReadActive()
            {
                return this.ReadFile(ActiveFileName, true);
            }

            internal UpdateAttempt ReadLastFailure()
            {
                UpdateAttempt record = this.ReadFile(LastFailureFileName, true);
                if (record != null && (record.WasStaged || record.State != UpdateAttemptState.Failed || !record.CleanupComplete))
                {
                    throw new InvalidDataException(
                        $"Protected record '{this.root.GetChildPath(LastFailureFileName)}' is not a completed staging failure.");
                }

                return record;
            }

            internal UpdateAttempt ReadLatest()
            {
                UpdateAttempt record = this.ReadFile(LatestFileName, true);
                if (record != null && (!IsTerminal(record.State) || !record.CleanupComplete))
                {
                    throw new InvalidDataException(
                        $"Protected record '{this.root.GetChildPath(LatestFileName)}' is not a completed update.");
                }

                return record;
            }

            internal UpdateAttempt Read(Guid id)
            {
                ValidateId(id);
                UpdateAttempt active = this.ReadActive();
                if (active?.AttemptId == id)
                {
                    return active;
                }

                UpdateAttempt archived = this.ReadFile(GetArchiveName(id), true);
                if (archived == null)
                {
                    archived = this.ReadLastFailure();
                    if (archived?.AttemptId != id)
                    {
                        throw new FileNotFoundException($"Update attempt {id:N} was not found.");
                    }
                }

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
                    (UpdateAttemptState.Launching, UpdateAttemptState.Launching) => helperProcessId > 0 && helperStartTimeUtc.HasValue,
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
                record.WasStaged |= next == UpdateAttemptState.Staged;
                record.Revision = checked(record.Revision + 1);
                record.UpdatedUtc = now > record.UpdatedUtc ? now : record.UpdatedUtc;
                const string TruncatedSuffix = " [truncated]";
                record.ResultMessage = message?.Length > UpdateAttempt.MaximumDiagnosticCharacters
                    ? message.Substring(0, UpdateAttempt.MaximumDiagnosticCharacters - TruncatedSuffix.Length) + TruncatedSuffix
                    : message;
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

                UpdateAttempt active = this.ReadActive();
                if (active?.AttemptId != id)
                {
                    return record;
                }

                // A reader can see a terminal rename whose final flush failed.
                // Confirm durability under this gate before deleting its input.
                this.WriteFile(ActiveFileName, record);
                this.store.staging.Discard(record.PackageId);
                if (!record.CleanupComplete)
                {
                    record.CleanupComplete = true;
                    record.Revision = checked(record.Revision + 1);
                    this.WriteFile(ActiveFileName, record);
                }

                // Archive before release. A crash at any earlier point leaves
                // the active record as a retryable cleanup journal.
                this.WriteFile(record.WasStaged ? GetArchiveName(id) : LastFailureFileName, record);
                active = this.ReadActive();
                if (active?.AttemptId == id)
                {
                    this.WriteFile(LatestFileName, record);
                    this.root.DeleteFileWithReaders(ActiveFileName);
                }

                return record;
            }

            internal UpdateAttempt Recommit(Guid id, long revision)
            {
                UpdateAttempt active = this.ReadActive();
                if (active?.AttemptId != id || active.Revision != revision)
                {
                    throw new UpdateConflictException("The update changed before its durable write was confirmed.");
                }

                this.WriteFile(ActiveFileName, active);
                return active;
            }

            internal void WriteInstallerExit(UpdateAttempt attempt, int exitCode)
            {
                UpdateAttempt active = this.ReadActive();
                if (active?.AttemptId != attempt.AttemptId || active.State != UpdateAttemptState.Running ||
                    !active.HelperProcessId.HasValue || !active.HelperStartTimeUtc.HasValue ||
                    active.PackageId != attempt.PackageId || active.HelperProcessId != attempt.HelperProcessId ||
                    active.HelperStartTimeUtc != attempt.HelperStartTimeUtc)
                {
                    throw new UpdateConflictException("The update no longer belongs to this installer helper.");
                }

                UpdateExitReceipt receipt = new UpdateExitReceipt
                {
                    SchemaVersion = 1,
                    AttemptId = active.AttemptId,
                    PackageId = active.PackageId,
                    ExpectedVersion = active.ExpectedVersion,
                    HelperProcessId = active.HelperProcessId.Value,
                    HelperStartTimeUtc = active.HelperStartTimeUtc.Value,
                    InstallerExitCode = exitCode
                };
                const string temporaryName = "update-exit.tmp";
                using (FileStream file = this.root.OpenFile(temporaryName, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    file.SetLength(0);
                    JsonSerializer.Serialize(file, receipt, ServiceJsonContext.Default.UpdateExitReceipt);
                    file.Flush(true);
                }

                this.root.CommitFileWithReaders(temporaryName, GetExitReceiptName(active.AttemptId));
            }

            internal int? ReadInstallerExit(UpdateAttempt attempt, out string diagnostic)
            {
                diagnostic = null;
                try
                {
                    using (FileStream file = this.root.OpenFile(
                        GetExitReceiptName(attempt.AttemptId), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        if (file.Length > 4096)
                        {
                            diagnostic = "The protected exit receipt exceeds its maximum size.";
                            return null;
                        }

                        UpdateExitReceipt receipt = JsonSerializer.Deserialize(file, ServiceJsonContext.Default.UpdateExitReceipt);
                        if (receipt == null || !receipt.Matches(attempt))
                        {
                            diagnostic = "The protected exit receipt does not match the attempt and helper identity.";
                            return null;
                        }

                        return receipt.InstallerExitCode;
                    }
                }
                catch (FileNotFoundException)
                {
                    diagnostic = "No protected exit receipt exists.";
                    return null;
                }
                catch (JsonException error)
                {
                    diagnostic = "The protected exit receipt is corrupt: " + error.Message;
                    return null;
                }
                catch (ProtectedStateBusyException)
                {
                    throw;
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidDataException)
                {
                    diagnostic = "The exit receipt is untrusted and cannot establish an installer result: " + error.Message;
                    return null;
                }
            }

            private static string GetArchiveName(Guid id)
            {
                return "attempt-" + id.ToString("N") + ".json";
            }

            private UpdateAttempt ReadFile(string name, bool allowMissing)
            {
                try
                {
                    using (FileStream file = this.root.OpenFile(name, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        if (this.gate == null)
                        {
                            this.store.afterSnapshotOpen?.Invoke();
                        }

                        if (file.Length > MaximumRecordBytes)
                        {
                            throw new InvalidDataException(
                                $"Protected update record '{this.root.GetChildPath(name)}' exceeds this broker's supported size. " +
                                "An administrator must inspect it with the matching broker.");
                        }

                        try
                        {
                            using JsonDocument document = JsonDocument.Parse(file);
                            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                                document.RootElement.TryGetProperty(nameof(UpdateAttempt.SchemaVersion), out JsonElement schema) &&
                                schema.ValueKind == JsonValueKind.Number &&
                                schema.TryGetInt32(out int version) && version > UpdateAttempt.CurrentSchemaVersion)
                            {
                                throw new UpdateConflictException(
                                    $"Protected update record '{this.root.GetChildPath(name)}' requires broker schema {version}. " +
                                    "An administrator must use the matching broker to read or recover this record.");
                            }

                            UpdateAttempt record = JsonSerializer.Deserialize(document.RootElement, ServiceJsonContext.Default.UpdateAttempt);
                            this.store.Validate(record);
                            return record;
                        }
                        catch (Exception error) when (error is JsonException || error is InvalidDataException)
                        {
                            throw new InvalidDataException(
                                $"Protected update record '{this.root.GetChildPath(name)}' cannot be read: {error.Message} " +
                                "An administrator must use the matching broker to read or recover this record.",
                                error);
                        }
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

                this.root.CommitFileWithReaders(TemporaryName, name);
            }
        }
    }
}
