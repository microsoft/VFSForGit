using GVFS.Common.NamedPipes;
using GVFS.Common.Tracing;
using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;

namespace GVFS.Platform.Windows
{
    public class PipeClientIdentity
    {
        private const int TokenSessionId = 12;

        public string UserSid { get; set; }
        public int SessionId { get; set; }
        public bool IsAdministrator { get; set; }

        public static bool TryGet(NamedPipeServer.Connection connection, ITracer tracer, out PipeClientIdentity caller)
        {
            PipeClientIdentity identity = null;
            try
            {
                connection.RunAsClient(() =>
                {
                    using (WindowsIdentity client = WindowsIdentity.GetCurrent(ifImpersonating: true))
                    {
                        if (client?.User == null || !client.IsAuthenticated || client.Groups == null ||
                            client.Groups.Contains(new SecurityIdentifier(WellKnownSidType.NetworkSid, null)))
                        {
                            return;
                        }

                        if (!GetTokenInformation(client.AccessToken, TokenSessionId, out int sessionId, sizeof(int), out _))
                        {
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        }

                        identity = new PipeClientIdentity
                        {
                            UserSid = client.User.Value,
                            SessionId = sessionId,
                            IsAdministrator = new WindowsPrincipal(client).IsInRole(WindowsBuiltInRole.Administrator),
                        };
                    }
                });
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is SecurityException || e is Win32Exception)
            {
                tracer.RelatedWarning(new EventMetadata { { "Exception", e.ToString() } }, "Could not authenticate the pipe client.");
                caller = null;
                return false;
            }

            caller = identity;
            return caller != null;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(
            SafeAccessTokenHandle token,
            int informationClass,
            out int information,
            int informationLength,
            out int returnLength);
    }
}
