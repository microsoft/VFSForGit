using System;
using System.IO;
using System.Text;

namespace GVFS.Common.Tracing
{
    public static class LogFileDiscovery
    {
        private const int MaxContextBytes = 4096;

        public static bool TryIsCompleteSegment(string path, out bool complete, out string error)
        {
            complete = false;
            error = null;
            try
            {
                using (FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    complete = IsCompleteSegment(stream);
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool IsCompleteSegment(Stream stream)
        {
            stream.Seek(0, SeekOrigin.Begin);
            long length = stream.Length;
            byte[] prefix = new byte[(int)Math.Min(length, MaxContextBytes)];
            stream.ReadExactly(prefix);
            int headerEnd = Array.IndexOf(prefix, (byte)'\n');
            if (headerEnd < 0 || headerEnd + 1 >= length)
            {
                return false;
            }

            string header = Encoding.UTF8.GetString(prefix, 0, headerEnd);
            if (!header.Contains("] LogSegmentContext ", StringComparison.Ordinal))
            {
                return false;
            }

            // A prepared header alone is not proof that the listener switched writers.
            byte[] newline = Encoding.UTF8.GetBytes(Environment.NewLine);
            if (length < headerEnd + 1 + newline.Length)
            {
                return false;
            }

            stream.Seek(-newline.Length, SeekOrigin.End);
            foreach (byte value in newline)
            {
                if (stream.ReadByte() != value)
                {
                    return false;
                }
            }

            return true;
        }
    }
}
