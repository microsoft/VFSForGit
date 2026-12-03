using System;
using System.Linq;

namespace GVFS.Tracepoints
{
    internal static class TracepointSchema
    {
        internal static ReadOnlySpan<byte> AttributeSignature => new byte[] { 0x20, 0x05, 0x01, 0x08, 0x0E, 0x08, 0x08, 0x0E };

        internal static string GetManifestNamespace(string assemblyName)
        {
            return "GVFS.Tracepoints.Generated.A_" + new string((assemblyName ?? string.Empty)
                .Select(character => char.IsLetterOrDigit(character) || character == '_' ? character : '_').ToArray());
        }

        internal static bool IsRepositoryPath(string path)
        {
            return !string.IsNullOrWhiteSpace(path) &&
                path.All(character => !char.IsControl(character) && ":\"<>|?*".IndexOf(character) < 0) &&
                path.Replace('/', '\\').Split('\\').All(segment =>
                    segment.Length != 0 && segment == segment.Trim() &&
                    segment != "." && segment != ".." && !segment.EndsWith(".", StringComparison.Ordinal));
        }
    }
}
