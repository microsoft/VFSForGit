using System.Text.Json.Serialization;

namespace GVFS.Service
{
    /// <summary>
    /// Source-generated JSON context for GVFS.Service types that cannot be registered
    /// in GVFSJsonContext (GVFS.Common) due to assembly dependency direction.
    /// Supplies generated metadata that the shared JSON context cannot include.
    /// </summary>
    [JsonSerializable(typeof(RepoRegistration))]
    internal partial class ServiceJsonContext : JsonSerializerContext
    {
    }
}
