using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Principal;
using System.Collections.Generic;

namespace GVFS.Common.NamedPipes
{
    public static class PathInspectionClient
    {
        public const string RequestHeader = "InspectPath";
        public const string ResponseHeader = "InspectPathResponse";

        public static async Task<MountPathInspection> QueryAsync(string pipeName, string relativePath)
        {
            using (CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
            {
                bool connected = false;
                try
                {
                    await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
                    connected = true;
                    if (!GVFSPlatform.Instance.IsPipeServerCurrentUser(pipe, out string identityError))
                    {
                        return new MountPathInspection { Status = InspectionStatus.Unavailable, Error = identityError };
                    }

                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(NamedPipeMessages.GetStatus.Request + "\x03"), timeout.Token).ConfigureAwait(false);
                    NamedPipeMessages.GetStatus.Response status = GVFSJsonOptions.Deserialize<NamedPipeMessages.GetStatus.Response>(
                        await ReadFrameAsync(pipe, timeout.Token).ConfigureAwait(false));
                    if (status == null)
                    {
                        throw new InvalidDataException("The mount returned an empty status response.");
                    }

                    if (status.MountStatus != NamedPipeMessages.GetStatus.Ready &&
                        status.MountStatus != NamedPipeMessages.GetStatus.Mounting &&
                        status.MountStatus != NamedPipeMessages.GetStatus.Unmounting &&
                        status.MountStatus != NamedPipeMessages.GetStatus.MountFailed)
                    {
                        throw new InvalidDataException("The mount returned an unknown state.");
                    }

                    if (status.MountStatus == NamedPipeMessages.GetStatus.MountFailed)
                    {
                        string error = status.MountError ?? "The mount failed.";
                        int end = error.IndexOfAny(new[] { '\r', '\n' });
                        return new MountPathInspection
                        {
                            Status = InspectionStatus.Failed,
                            Error = end < 0 ? error : error.Substring(0, end),
                            DiagnosticDetails = error,
                        };
                    }

                    if (!status.SupportsPathInspection)
                    {
                        return new MountPathInspection { Status = InspectionStatus.Unsupported, Error = "The running mount does not support path inspection." };
                    }

                    if (status.MountStatus != NamedPipeMessages.GetStatus.Ready)
                    {
                        return new MountPathInspection { Status = InspectionStatus.Busy, Error = "The mount is not ready: " + status.MountStatus };
                    }

                    byte[] request = Encoding.UTF8.GetBytes(new NamedPipeMessages.Message(
                        RequestHeader,
                        GVFSJsonOptions.Serialize(new PathInspectionRequest { Path = relativePath })).ToString() + "\x03");
                    await pipe.WriteAsync(request, timeout.Token).ConfigureAwait(false);
                    NamedPipeMessages.Message message = NamedPipeMessages.Message.FromString(
                        await ReadFrameAsync(pipe, timeout.Token).ConfigureAwait(false));
                    if (message.Header != ResponseHeader)
                    {
                        if (message.Header == NamedPipeMessages.MountNotReadyResult)
                        {
                            return new MountPathInspection { Status = InspectionStatus.Busy, Error = "The mount became unavailable during inspection." };
                        }

                        return new MountPathInspection { Status = InspectionStatus.Unavailable, Error = "The mount did not accept path inspection: " + message.Header };
                    }

                    if (string.IsNullOrEmpty(message.Body))
                    {
                        throw new InvalidDataException("The mount returned an inspection response without a body.");
                    }

                    MountPathInspection result = GVFSJsonOptions.Deserialize<MountPathInspection>(message.Body);
                    if (result == null || !IsKnownStatus(result.Status) || result.SchemaVersion != 1 || result.Path != relativePath ||
                        result.Projection == null || result.ModifiedPaths == null ||
                        !IsValidSource(result.Projection, relativePath, projection: true) ||
                        !IsValidSource(result.ModifiedPaths, relativePath, projection: false))
                    {
                        throw new InvalidDataException("The mount returned an invalid inspection response.");
                    }

                    return result;
                }
                catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is OperationCanceledException ||
                    exception is UnauthorizedAccessException || exception is System.Text.Json.JsonException)
                {
                    return new MountPathInspection
                    {
                        Status = exception is OperationCanceledException && connected ? InspectionStatus.TimedOut : InspectionStatus.Unavailable,
                        Error = exception is OperationCanceledException
                            ? (connected ? "The mount did not respond within three seconds." : "No connection to the mount was available within three seconds.")
                            : exception.Message,
                        DiagnosticDetails = exception.ToString(),
                    };
                }
            }
        }

        private static bool IsValidSource(InspectionSource source, string requestedPath, bool projection)
        {
            if (source.Entries == null || !IsKnownStatus(source.Status)) { return false; }
            HashSet<string> allowedPaths = new HashSet<string>(InspectionPaths.Ancestors(requestedPath), GVFSPlatform.Instance.Constants.PathComparer);
            foreach (InspectionEntry entry in source.Entries)
            {
                if (entry == null || entry.Path == null || !allowedPaths.Contains(entry.Path.TrimEnd('/')) ||
                    (entry.Sha != null && !SHA1Util.IsValidShaFormat(entry.Sha)) ||
                    (projection ? entry.Kind != "File" && entry.Kind != "Folder" : entry.Kind != "File" && entry.Kind != "RecursiveFolder") ||
                    (projection && entry.Kind == "File" && entry.Sha == null) ||
                    (!projection && entry.Kind == "File" && !entry.Path.Equals(requestedPath, GVFSPlatform.Instance.Constants.PathComparison)) ||
                    (!projection && entry.Kind == "RecursiveFolder" &&
                        (!entry.Path.EndsWith("/", StringComparison.Ordinal) || entry.Path.EndsWith("//", StringComparison.Ordinal))))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsKnownStatus(string status)
        {
            return status == InspectionStatus.Complete || status == InspectionStatus.Partial ||
                status == InspectionStatus.Failed || status == InspectionStatus.Unavailable ||
                status == InspectionStatus.Unsupported || status == InspectionStatus.Busy || status == InspectionStatus.TimedOut;
        }

        private static async Task<string> ReadFrameAsync(Stream pipe, CancellationToken cancellationToken)
        {
            using (MemoryStream response = new MemoryStream())
            {
                byte[] buffer = new byte[4096];
                while (response.Length <= MountPathInspection.MaximumResponseBytes)
                {
                    int count = await pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new IOException("The mount closed the inspection response.");
                    }

                    int end = Array.IndexOf(buffer, (byte)3, 0, count);
                    if (response.Length + (end < 0 ? count : end) > MountPathInspection.MaximumResponseBytes)
                    {
                        throw new InvalidDataException("The mount inspection response exceeded one megabyte.");
                    }

                    response.Write(buffer, 0, end < 0 ? count : end);
                    if (end >= 0)
                    {
                        return Encoding.UTF8.GetString(response.ToArray());
                    }
                }

                throw new InvalidDataException("The mount inspection response exceeded one megabyte.");
            }
        }
    }

    public class PathInspectionRequest
    {
        public int SchemaVersion { get; set; } = 1;
        public string Path { get; set; }

        public bool IsValid()
        {
            if (this.SchemaVersion != 1 || this.Path == null || this.Path.Length > 32767 ||
                !InspectionPaths.IsWithinWorkLimit(this.Path) || System.IO.Path.IsPathRooted(this.Path))
            {
                return false;
            }

            if (this.Path.Length == 0)
            {
                return true;
            }

            foreach (string part in this.Path.Split('/'))
            {
                if (part.Length == 0 || part.Length > 255 || part == "." || part == ".." ||
                    part.IndexOfAny(new[] { '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                {
                    return false;
                }

                foreach (char character in part)
                {
                    if (character < 32)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }
}
