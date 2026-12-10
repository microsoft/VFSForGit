using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using GVFS.Service.Updates;
using System;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text.Json;

namespace GVFS.Service.Handlers
{
    public sealed class StageUpdateHandler
    {
        private static readonly SecurityIdentifier NetworkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        private readonly StageUpdateBroker broker;
        private readonly Func<string, FileStream> openSource;
        private readonly Func<IdentityReferenceCollection> callerGroups;

        public StageUpdateHandler(StageUpdateBroker broker)
            : this(broker, LocalPackageFile.OpenRead)
        {
        }

        internal StageUpdateHandler(StageUpdateBroker broker, Func<string, FileStream> openSource)
            : this(broker, openSource, GetCallerGroups)
        {
        }

        internal StageUpdateHandler(
            StageUpdateBroker broker, Func<string, FileStream> openSource, Func<IdentityReferenceCollection> callerGroups)
        {
            ArgumentNullException.ThrowIfNull(broker);
            ArgumentNullException.ThrowIfNull(openSource);
            ArgumentNullException.ThrowIfNull(callerGroups);
            this.broker = broker;
            this.openSource = openSource;
            this.callerGroups = callerGroups;
        }

        public void Run(ITracer tracer, NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.StageUpdateRequest.Response response = new NamedPipeMessages.StageUpdateRequest.Response
            {
                State = NamedPipeMessages.CompletionState.Failure
            };
            FileStream source = null;
            try
            {
                if (message.Body == null || message.Body.Length > 40000)
                {
                    throw new InvalidDataException("The StageUpdate request is missing or too large.");
                }

                NamedPipeMessages.StageUpdateRequest request = NamedPipeMessages.StageUpdateRequest.FromMessage(message);
                if (request == null || !LocalPackageFile.IsLocalPathSyntax(request.InstallerPath))
                {
                    throw new InvalidDataException("The installer path must name a file on a fixed local drive.");
                }

                Version version = UpdateRecordStore.ParseVersion(request.ExpectedVersion);
                // Only the source open uses the caller's token. Copy, trust,
                // and protected-state access run after RunAsClient reverts.
                connection.RunAsClient(() =>
                {
                    EnsureLocalCaller(this.callerGroups());
                    source = this.openSource(request.InstallerPath);
                });
                // An accepted stage survives caller disconnect. Only service
                // shutdown cancels work between copy/verification phases.
                UpdateAttempt attempt = this.broker.Stage(version, source, () => connection.IsStopping, tracer);
                response.AttemptId = attempt.AttemptId.ToString("N");
                response.ExpectedVersion = attempt.ExpectedVersion;
                response.AttemptState = attempt.State.ToString();
                response.State = NamedPipeMessages.CompletionState.Success;
            }
            catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error) || error is JsonException)
            {
                response.ErrorMessage = error.Message;
                response.Retryable = IsRetryable(error);
                if (error is UpdateConflictException conflict && conflict.ActiveAttempt != null)
                {
                    response.AttemptId = conflict.ActiveAttempt.AttemptId.ToString("N");
                    response.ExpectedVersion = conflict.ActiveAttempt.ExpectedVersion;
                    response.AttemptState = conflict.ActiveAttempt.State.ToString();
                    response.AttemptError = GetPublicError(conflict.ActiveAttempt);
                    response.ErrorMessage = $"Update attempt {response.AttemptId} for version {response.ExpectedVersion} " +
                        $"is {response.AttemptState}. {response.AttemptError}";
                }

                tracer.RelatedWarning(
                    new EventMetadata { { "Exception", error.ToString() } },
                    "StageUpdate failed: " + error.Message);
            }
            finally
            {
                source?.Dispose();
            }

            WriteResponse(response.ToMessage(), connection, tracer);
        }

        public void ReadStatus(ITracer tracer, NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.GetUpdateStatusRequest.Response response = new NamedPipeMessages.GetUpdateStatusRequest.Response
            {
                State = NamedPipeMessages.CompletionState.Failure
            };
            bool readingProtectedState = false;
            try
            {
                if (message.Body == null || message.Body.Length > 40000)
                {
                    throw new InvalidDataException("The update status request is missing or too large.");
                }

                NamedPipeMessages.GetUpdateStatusRequest request = NamedPipeMessages.GetUpdateStatusRequest.FromMessage(message);
                if (request == null)
                {
                    throw new InvalidDataException("An update status request is required.");
                }

                Guid? id = null;
                if (request.AttemptId != null)
                {
                    if (!Guid.TryParseExact(request.AttemptId, "N", out Guid parsed) || parsed == Guid.Empty ||
                        request.AttemptId != parsed.ToString("N"))
                    {
                        throw new InvalidDataException("The attempt ID must be a canonical 32-character GUID.");
                    }

                    id = parsed;
                }

                connection.RunAsClient(() => EnsureLocalCaller(this.callerGroups()));
                readingProtectedState = true;
                UpdateAttempt record = this.broker.ReadStatus(id);
                response.AttemptId = record?.AttemptId.ToString("N");
                response.ExpectedVersion = record?.ExpectedVersion;
                response.AttemptState = record?.State.ToString() ?? "None";
                response.AttemptError = record == null ? null : GetPublicError(record);
                response.InstallerExitCode = record?.InstallerExitCode;
                response.CleanupComplete = record?.CleanupComplete ?? false;
                response.State = NamedPipeMessages.CompletionState.Success;
            }
            catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error) || error is JsonException)
            {
                response.ErrorMessage = !readingProtectedState ? error.Message : error switch
                {
                    FileNotFoundException => "The requested update attempt was not found.",
                    ProtectedStateBusyException => "The update broker is busy. Retry the status request.",
                    UpdateConflictException => "The update record requires the matching broker. An administrator must inspect the service log.",
                    _ => "The update status could not be read. An administrator must inspect the service log."
                };
                response.Retryable = IsRetryable(error);
                tracer.RelatedWarning(
                    new EventMetadata { { "Exception", error.ToString() } },
                    "GetUpdateStatus failed: " + error.Message);
            }

            WriteResponse(response.ToMessage(), connection, tracer);
        }

        internal static void EnsureLocalCaller(IdentityReferenceCollection groups)
        {
            if (groups == null || groups.Contains(NetworkSid))
            {
                throw new UnauthorizedAccessException("Update requests require a local Windows caller. Network logons are not allowed.");
            }
        }

        private static IdentityReferenceCollection GetCallerGroups()
        {
            using (WindowsIdentity caller = WindowsIdentity.GetCurrent(true))
            {
                return caller?.Groups;
            }
        }

        private static bool IsRetryable(Exception error)
        {
            return error is ProtectedStateBusyException || error is OperationCanceledException ||
                (error is AuthenticodeVerificationException trust && trust.IsRetryable) ||
                (error is AggregateException aggregate && aggregate.InnerExceptions.Any(IsRetryable)) ||
                (error is UpdateConflictException conflict && conflict.InnerException != null && IsRetryable(conflict.InnerException));
        }

        private static string GetPublicError(UpdateAttempt record)
        {
            if (record.State != UpdateAttemptState.Failed)
            {
                return null;
            }

            string summary = !record.WasStaged
                ? "Package staging failed."
                : record.InstallerExitCode.HasValue
                    ? $"The update failed after installer exit code {record.InstallerExitCode.Value}."
                    : "The update failed without a confirmed installer outcome. No installer exit code is available.";
            return summary + $" An administrator can inspect attempt {record.AttemptId:N} in the service log.";
        }

        private static void WriteResponse(NamedPipeMessages.Message message, NamedPipeServer.Connection connection, ITracer tracer)
        {
            if (!connection.TrySendResponse(message))
            {
                tracer.RelatedWarning(
                    new EventMetadata { { "Header", message.Header } },
                    "The update response could not reach its caller. The caller can query update status.");
            }
        }
    }
}
