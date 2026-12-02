using GVFS.Common.Tracing;
using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace GVFS.Common
{
    /// <summary>
    /// Shared JsonSerializerOptions for the GVFS codebase.
    /// Uses source-generated GVFSJsonContext for all supported types (trim-safe/AOT-safe).
    /// EventMetadata uses a custom converter that handles Dictionary&lt;string, object&gt;
    /// without reflection, making it NativeAOT compatible.
    /// </summary>
    public static class GVFSJsonOptions
    {
        public static readonly JsonSerializerOptions Default = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new VersionConverter(), new EventMetadataConverter() },
            TypeInfoResolver = GVFSJsonContext.Default,
        };

        public static string Serialize<T>(T value)
        {
            return JsonSerializer.Serialize(value, (JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T)));
        }

        public static string Serialize(object value, Type inputType)
        {
            return JsonSerializer.Serialize(value, Default.GetTypeInfo(inputType));
        }

        public static T Deserialize<T>(string json)
        {
            return JsonSerializer.Deserialize(json, (JsonTypeInfo<T>)Default.GetTypeInfo(typeof(T)));
        }
    }
}
