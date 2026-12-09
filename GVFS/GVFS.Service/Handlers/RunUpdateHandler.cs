using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Service.Updates;
using System;
using System.IO;
using System.Security.Principal;
using System.Text.Json;

namespace GVFS.Service.Handlers
{
    internal sealed class RunUpdateHandler
    {
        private readonly UpdateCoordinator coordinator;

        public RunUpdateHandler(UpdateCoordinator coordinator)
        {
            this.coordinator = coordinator;
        }

        public void Run(ITracer tracer, NamedPipeMessages.Message message, NamedPipeServer.Connection connection)
        {
            NamedPipeMessages.RunUpdateRequest.Response response = new NamedPipeMessages.RunUpdateRequest.Response
            {
                State = NamedPipeMessages.CompletionState.Failure
            };
            bool protectedOperation = false;
            try
            {
                if (message.Body == null || message.Body.Length > 1024)
                {
                    throw new InvalidDataException("The run-update request is missing or too large.");
                }

                NamedPipeMessages.RunUpdateRequest request = NamedPipeMessages.RunUpdateRequest.FromMessage(message);
                Guid id = ParseAttemptId(request?.AttemptId);
                connection.RunAsClient(() =>
                {
                    using (WindowsIdentity caller = WindowsIdentity.GetCurrent(true))
                    {
                        StageUpdateHandler.EnsureLocalCaller(caller?.Groups);
                    }
                });
                protectedOperation = true;
                UpdateAttempt record = this.coordinator.Launch(id);
                response.AttemptId = record.AttemptId.ToString("N");
                response.State = NamedPipeMessages.CompletionState.Success;
            }
            catch (Exception error) when (StageUpdateBroker.IsOperationFailure(error) || error is JsonException)
            {
                response.Retryable = error is GVFS.Platform.Windows.ProtectedStateBusyException;
                response.ErrorMessage = protectedOperation
                    ? "The update helper could not start. Query update status. An administrator can inspect the service log."
                    : error.Message;
                tracer.RelatedWarning(new EventMetadata { { "Exception", error.ToString() } }, "RunUpdate failed.");
            }

            if (!connection.TrySendResponse(response.ToMessage()))
            {
                tracer.RelatedWarning("The run-update response could not reach its caller. Query update status.");
            }
        }

        internal static Guid ParseAttemptId(string text)
        {
            if (!Guid.TryParseExact(text, "N", out Guid id) || id == Guid.Empty || text != id.ToString("N"))
            {
                throw new InvalidDataException("The attempt ID must be a canonical 32-character GUID.");
            }

            return id;
        }
    }
}
