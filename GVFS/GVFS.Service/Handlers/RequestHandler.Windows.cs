using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Service.Handlers;
using GVFS.Service.Updates;
using System;
using System.Runtime.Serialization;

namespace GVFS.Service.Handlers
{
    public class WindowsRequestHandler : RequestHandler
    {
        private readonly StageUpdateBroker updateBroker;

        public WindowsRequestHandler(
            ITracer tracer,
            string etwArea,
            RepoRegistry repoRegistry) : base(tracer, etwArea, repoRegistry)
        {
            this.updateBroker = new StageUpdateBroker();
        }

        public void InitializeUpdateBroker()
        {
            this.updateBroker.Initialize();
        }

        public void StopUpdateBroker(Action<TimeSpan> reportPending = null)
        {
            this.updateBroker.Stop(reportPending);
        }

        protected override void HandleMessage(
            ITracer tracer,
            NamedPipeMessages.Message message,
            NamedPipeServer.Connection connection)
        {
            if (message.Header == NamedPipeMessages.StageUpdateRequest.Header)
            {
                new StageUpdateHandler(this.updateBroker).Run(tracer, message, connection);
            }
            else if (message.Header == NamedPipeMessages.GetUpdateStatusRequest.Header)
            {
                new StageUpdateHandler(this.updateBroker).ReadStatus(tracer, message, connection);
            }
            else if (message.Header == NamedPipeMessages.EnableAndAttachProjFSRequest.Header)
            {
                this.requestDescription = EnableProjFSRequestDescription;
                NamedPipeMessages.EnableAndAttachProjFSRequest attachRequest = NamedPipeMessages.EnableAndAttachProjFSRequest.FromMessage(message);
                EnableAndAttachProjFSHandler attachHandler = new EnableAndAttachProjFSHandler(tracer, connection, attachRequest);
                attachHandler.Run();
            }
            else
            {
                base.HandleMessage(tracer, message, connection);
            }
        }
    }
}
