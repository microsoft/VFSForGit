using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.Common.NamedPipes
{
    public static class PathInspectionClient
    {
        public const string RequestHeader = "InspectPath";
        public const string ResponseHeader = "InspectPathResponse";

        public static async Task<MountPathInspection> QueryAsync(string pipeName, string relativePath)
        {
            using (CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                bool connected = false;
                try
                {
                    await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
                    connected = true;
                    await pipe.WriteAsync(Encoding.UTF8.GetBytes(NamedPipeMessages.GetStatus.Request + "\x03"), timeout.Token).ConfigureAwait(false);
                    NamedPipeMessages.GetStatus.Response status = GVFSJsonOptions.Deserialize<NamedPipeMessages.GetStatus.Response>(
                        await ReadFrameAsync(pipe, timeout.Token).ConfigureAwait(false));
                    if (status == null)
                    {
                        throw new InvalidDataException("The mount returned an empty status response.");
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
                        return new MountPathInspection { Status = InspectionStatus.Unavailable, Error = "The mount did not accept path inspection: " + message.Header };
                    }

                    MountPathInspection result = GVFSJsonOptions.Deserialize<MountPathInspection>(message.Body);
                    if (result == null || result.SchemaVersion != 1 || result.Path != relativePath ||
                        result.Projection == null || result.ModifiedPaths == null ||
                        result.Projection.Entries == null || result.ModifiedPaths.Entries == null)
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
                        Status = exception is OperationCanceledException && connected ? "TimedOut" : "Unavailable",
                        Error = exception is OperationCanceledException
                            ? (connected ? "The mount did not respond within three seconds." : "No connection to the mount was available within three seconds.")
                            : exception.Message,
                        DiagnosticDetails = exception.ToString(),
                    };
                }
            }
        }

        private static async Task<string> ReadFrameAsync(Stream pipe, CancellationToken cancellationToken)
        {
            using (MemoryStream response = new MemoryStream())
            {
                byte[] buffer = new byte[4096];
                while (response.Length <= 1024 * 1024)
                {
                    int count = await pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new IOException("The mount closed the inspection response.");
                    }

                    int end = Array.IndexOf(buffer, (byte)3, 0, count);
                    if (response.Length + (end < 0 ? count : end) > 1024 * 1024)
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
            if (this.SchemaVersion != 1 || this.Path == null || this.Path.Length > 32767 || System.IO.Path.IsPathRooted(this.Path))
            {
                return false;
            }

            if (this.Path.Length == 0)
            {
                return true;
            }

            foreach (string part in this.Path.Split('/'))
            {
                if (part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(new[] { '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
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
