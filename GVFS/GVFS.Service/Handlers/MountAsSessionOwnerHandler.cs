using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using GVFS.Platform.Windows;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;

namespace GVFS.Service.Handlers
{
    public class MountAsSessionOwnerHandler : MessageHandler
    {
        private readonly ITracer tracer;
        private readonly IRepoRegistry registry;
        private readonly NamedPipeServer.Connection connection;

        public MountAsSessionOwnerHandler(ITracer tracer, IRepoRegistry registry, NamedPipeServer.Connection connection)
        {
            this.tracer = tracer;
            this.registry = registry;
            this.connection = connection;
        }

        public void Run(NamedPipeMessages.Message message)
        {
            NamedPipeMessages.MountAsSessionOwnerRequest.Response response;
            try
            {
                response = this.Mount(NamedPipeMessages.MountAsSessionOwnerRequest.FromMessage(message));
            }
            catch (JsonException e)
            {
                this.tracer.RelatedWarning(new EventMetadata { { "Exception", e.ToString() } }, "Invalid current-session owner mount request.");
                response = new NamedPipeMessages.MountAsSessionOwnerRequest.Response
                {
                    State = NamedPipeMessages.CompletionState.Failure,
                    ErrorMessage = "The current-session owner mount request is invalid.",
                };
            }

            this.WriteToClient(response.ToMessage(), this.connection, this.tracer);
        }

        public NamedPipeMessages.MountAsSessionOwnerRequest.Response Mount(NamedPipeMessages.MountAsSessionOwnerRequest request)
        {
            NamedPipeMessages.MountAsSessionOwnerRequest.Response response = new NamedPipeMessages.MountAsSessionOwnerRequest.Response
            {
                State = NamedPipeMessages.CompletionState.Failure,
            };

            if (!this.TryGetCaller(out PipeClientIdentity caller))
            {
                response.ErrorMessage = "Could not authenticate the mount caller.";
                return response;
            }

            if (!caller.IsAdministrator)
            {
                return NotApplicable("Owner dispatch requires an elevated administrator.");
            }

            if (caller.SessionId <= 0 || !this.IsActiveSession(caller.SessionId))
            {
                return NotApplicable("The caller has no active interactive session.");
            }

            if (string.IsNullOrWhiteSpace(request?.EnlistmentRoot) || !Path.IsPathFullyQualified(request.EnlistmentRoot))
            {
                response.ErrorMessage = "The owner mount request requires an absolute registered enlistment path.";
                return response;
            }

            if (!this.registry.TryGetActiveRepos(out List<RepoRegistration> repos, out string error))
            {
                this.tracer.RelatedWarning(new EventMetadata { { "Error", error } }, "Could not read the repo registry for an owner mount.");
                response.ErrorMessage = "The repo registry is unavailable. Read the GVFS service log.";
                return response;
            }

            List<RepoRegistration> matches = repos.Where(
                repo => string.Equals(repo.EnlistmentRoot, request.EnlistmentRoot, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1 || string.IsNullOrEmpty(matches[0].OwnerSID))
            {
                return NotApplicable("The path has no unique active owner registration.");
            }

            RepoRegistration registration = matches[0];
            try
            {
                using (ISessionOwnerMount session = this.OpenSession(caller.SessionId))
                {
                    if (string.IsNullOrEmpty(session.UserSid))
                    {
                        return NotApplicable("The caller's session has no available user token.");
                    }

                    if (string.Equals(session.UserSid, caller.UserSid, StringComparison.Ordinal))
                    {
                        return NotApplicable("The caller already matches the session user.");
                    }

                    if (!string.Equals(session.UserSid, registration.OwnerSID, StringComparison.Ordinal))
                    {
                        return NotApplicable("The registered owner is not the caller's session user.");
                    }

                    if (!session.OwnsRepository(registration.EnlistmentRoot))
                    {
                        return NotApplicable("The enlistment is missing, has a different filesystem owner, or uses a worktree or reparse path.");
                    }

                    this.tracer.RelatedInfo("Mounting a registered repo as its owner in the caller's interactive session.");
                    if (!session.MountRepository(registration.EnlistmentRoot))
                    {
                        response.ErrorMessage = "The current-session owner mount failed. Read the GVFS service and mount logs.";
                        return response;
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is SecurityException || e is ArgumentException)
            {
                this.tracer.RelatedWarning(new EventMetadata { { "Exception", e.ToString() } }, "Could not validate or mount the current-session owner's repo.");
                response.ErrorMessage = "Could not validate or mount the current-session owner's repo. Read the GVFS service log.";
                return response;
            }

            response.State = NamedPipeMessages.CompletionState.Success;
            response.Outcome = NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.Mounted;
            return response;
        }

        protected virtual bool TryGetCaller(out PipeClientIdentity caller)
        {
            return PipeClientIdentity.TryGet(this.connection, this.tracer, out caller);
        }

        protected virtual bool IsActiveSession(int sessionId)
        {
            return CurrentUser.IsActiveSession(this.tracer, sessionId);
        }

        protected virtual ISessionOwnerMount OpenSession(int sessionId)
        {
            return new SessionOwnerMount(this.tracer, sessionId);
        }

        private static NamedPipeMessages.MountAsSessionOwnerRequest.Response NotApplicable(string reason)
        {
            return new NamedPipeMessages.MountAsSessionOwnerRequest.Response
            {
                State = NamedPipeMessages.CompletionState.NotCompleted,
                Outcome = NamedPipeMessages.MountAsSessionOwnerRequest.MountOutcome.NotApplicable,
                NotApplicableReason = reason,
            };
        }
    }
}
