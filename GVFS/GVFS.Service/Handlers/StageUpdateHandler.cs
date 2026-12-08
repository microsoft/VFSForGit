using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using GVFS.Service.Updates;
using System;
using System.IO;
using System.Text.Json;

namespace GVFS.Service.Handlers
{
    public sealed class StageUpdateHandler : MessageHandler
    {
        private readonly StageUpdateBroker broker;

        public StageUpdateHandler(StageUpdateBroker broker)
        {
            ArgumentNullException.ThrowIfNull(broker);
            this.broker = broker;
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
                connection.RunAsClient(() => source = LocalPackageFile.OpenRead(request.InstallerPath));
                UpdateAttempt attempt = this.broker.Stage(version, source, () => !connection.IsConnected);
                response.AttemptId = attempt.AttemptId.ToString("N");
                response.ExpectedVersion = attempt.ExpectedVersion;
                response.State = NamedPipeMessages.CompletionState.Success;
            }
            catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error) || error is JsonException)
            {
                response.ErrorMessage = error.Message;
                response.Retryable = error is ProtectedStateBusyException || error is UpdateConflictException ||
                    error is AuthenticodeVerificationException trust && trust.IsRetryable;
                tracer.RelatedWarning(
                    new EventMetadata { { "Exception", error.ToString() } },
                    "StageUpdate failed: " + error.Message);
            }
            finally
            {
                source?.Dispose();
            }

            this.WriteToClient(response.ToMessage(), connection, tracer);
        }
    }
}
