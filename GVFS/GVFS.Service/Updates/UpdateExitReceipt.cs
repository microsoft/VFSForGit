using System;
using System.Text.Json.Serialization;

namespace GVFS.Service.Updates
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed class UpdateExitReceipt
    {
        [JsonRequired]
        public int SchemaVersion { get; set; }
        [JsonRequired]
        public Guid AttemptId { get; set; }
        [JsonRequired]
        public Guid PackageId { get; set; }
        [JsonRequired]
        public string ExpectedVersion { get; set; }
        [JsonRequired]
        public int HelperProcessId { get; set; }
        [JsonRequired]
        public DateTimeOffset HelperStartTimeUtc { get; set; }
        [JsonRequired]
        public int InstallerExitCode { get; set; }

        internal bool Matches(UpdateAttempt attempt)
        {
            return this.SchemaVersion == 1 && this.AttemptId == attempt.AttemptId &&
                this.PackageId == attempt.PackageId && this.ExpectedVersion == attempt.ExpectedVersion &&
                this.HelperProcessId > 0 && this.HelperProcessId == attempt.HelperProcessId &&
                this.HelperStartTimeUtc.Offset == TimeSpan.Zero &&
                this.HelperStartTimeUtc == attempt.HelperStartTimeUtc;
        }
    }
}
