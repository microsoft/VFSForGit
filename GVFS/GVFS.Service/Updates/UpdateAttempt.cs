using System;
using System.Text.Json.Serialization;

namespace GVFS.Service.Updates
{
    public enum UpdateAttemptState
    {
        Staging = 0,
        Staged = 1,
        Launching = 2,
        Running = 3,
        InstallerExited = 4,
        Succeeded = 5,
        Failed = 6
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed class UpdateAttempt
    {
        internal const int MaximumDiagnosticCharacters = 4096;
        internal const int CurrentSchemaVersion = 1;

        [JsonRequired]
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        [JsonRequired]
        public bool WasStaged { get; set; }
        public Guid AttemptId { get; set; }
        public Guid PackageId { get; set; }
        public long Revision { get; set; }
        public UpdateAttemptState State { get; set; }
        public string ExpectedVersion { get; set; }
        public string StagedInstallerPath { get; set; }
        public string InstallerLogPath { get; set; }
        public DateTimeOffset CreatedUtc { get; set; }
        public DateTimeOffset UpdatedUtc { get; set; }
        public DateTimeOffset? CompletedUtc { get; set; }
        public int? HelperProcessId { get; set; }
        public DateTimeOffset? HelperStartTimeUtc { get; set; }
        public int? InstallerExitCode { get; set; }
        public string ResultMessage { get; set; }
        public bool CleanupComplete { get; set; }
    }

    public sealed class UpdateConflictException : InvalidOperationException
    {
        public UpdateConflictException(string message, UpdateAttempt activeAttempt = null, Exception cause = null)
            : base(message, cause)
        {
            this.ActiveAttempt = activeAttempt;
        }

        public UpdateAttempt ActiveAttempt { get; }
    }
}
