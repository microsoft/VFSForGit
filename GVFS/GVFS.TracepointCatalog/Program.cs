using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using GVFS.Tracepoints;
using Site = GVFS.TracepointCatalog.TracepointManifest.Site;

namespace GVFS.TracepointCatalog
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            try
            {
                return Export(args);
            }
            catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is UnauthorizedAccessException ||
                exception is JsonException || exception is BadImageFormatException)
            {
                Console.Error.WriteLine(exception.Message);
                return 1;
            }
        }

        private static int Export(string[] args)
        {
            bool merge = args.Length > 0 && args[0] == "--merge";
            if (merge)
            {
                args = args.Skip(1).ToArray();
            }

            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: GVFS.TracepointCatalog [--merge] <output.json> <assembly.dll|manifest.json> [...]");
                return 1;
            }

            Dictionary<int, Site> sites = new Dictionary<int, Site>();
            foreach (string assembly in args.Skip(1))
            {
                if (merge)
                {
                    Site[] input = JsonSerializer.Deserialize<Site[]>(File.ReadAllText(assembly), new JsonSerializerOptions
                    {
                        RespectRequiredConstructorParameters = true,
                    });
                    if (input == null || input.Length == 0)
                    {
                        throw new InvalidDataException("The tracepoint manifest is empty: " + assembly);
                    }

                    foreach (Site site in input)
                    {
                        if (!TracepointManifest.AddSite(sites, site))
                        {
                            Console.Error.WriteLine($"Duplicate tracepoint ID {site.Id}: {sites[site.Id]} and {site}");
                            return 1;
                        }
                    }

                    continue;
                }

                using FileStream stream = File.OpenRead(assembly);
                using PEReader pe = new PEReader(stream);
                if (!pe.HasMetadata)
                {
                    Console.Error.WriteLine("The input has no managed metadata: " + assembly);
                    return 1;
                }

                MetadataReader metadata = pe.GetMetadataReader();
                if (!metadata.IsAssembly)
                {
                    throw new InvalidDataException("The input must be a managed assembly: " + assembly);
                }

                string manifestNamespace = TracepointSchema.GetManifestNamespace(metadata.GetString(metadata.GetAssemblyDefinition().Name));
                bool hasManifest = metadata.TypeDefinitions.Any(handle =>
                {
                    TypeDefinition type = metadata.GetTypeDefinition(handle);
                    return metadata.GetString(type.Namespace) == manifestNamespace &&
                        metadata.GetString(type.Name) == "TracepointSiteAttribute" &&
                        type.GetMethods().Any(methodHandle =>
                        {
                            MethodDefinition constructor = metadata.GetMethodDefinition(methodHandle);
                            return metadata.GetString(constructor.Name) == ".ctor" &&
                                metadata.GetBlobBytes(constructor.Signature).AsSpan().SequenceEqual(TracepointSchema.AttributeSignature);
                        });
                });
                if (!hasManifest)
                {
                    throw new InvalidDataException("Build every input assembly with the tracepoint compiler generator: " + assembly);
                }

                foreach (CustomAttributeHandle handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
                {
                    CustomAttribute attribute = metadata.GetCustomAttribute(handle);
                    if (attribute.Constructor.Kind != HandleKind.MethodDefinition)
                    {
                        continue;
                    }

                    MethodDefinition constructor = metadata.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
                    TypeDefinition type = metadata.GetTypeDefinition(constructor.GetDeclaringType());
                    if (!metadata.GetString(type.Namespace).StartsWith("GVFS.Tracepoints.Generated.", StringComparison.Ordinal) || metadata.GetString(type.Name) != "TracepointSiteAttribute")
                    {
                        continue;
                    }

                    if (metadata.GetString(type.Namespace) != manifestNamespace ||
                        metadata.GetString(constructor.Name) != ".ctor" ||
                        !metadata.GetBlobBytes(constructor.Signature).AsSpan().SequenceEqual(TracepointSchema.AttributeSignature))
                    {
                        throw new InvalidDataException("Invalid tracepoint manifest attribute signature.");
                    }

                    BlobReader blob = metadata.GetBlobReader(attribute.Value);
                    if (blob.ReadUInt16() != 1)
                    {
                        throw new InvalidDataException("Invalid tracepoint manifest attribute.");
                    }

                    Site site = new Site(blob.ReadInt32(), blob.ReadSerializedString(), blob.ReadInt32(), blob.ReadInt32(), blob.ReadSerializedString());
                    if (blob.ReadUInt16() != 0 || blob.RemainingBytes != 0)
                    {
                        throw new InvalidDataException("Invalid tracepoint manifest attribute payload.");
                    }

                    if (!TracepointManifest.AddSite(sites, site))
                    {
                        Console.Error.WriteLine($"Duplicate tracepoint ID {site.Id}: {sites[site.Id]} and {site}");
                        return 1;
                    }
                }
            }

            if (sites.Count == 0)
            {
                Console.Error.WriteLine("No tracepoint sites found. Build with the tracepoint compiler checker before export.");
                return 1;
            }

            string json = JsonSerializer.Serialize(sites.Values.OrderBy(site => site.Id), new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(args[0], json + Environment.NewLine);
            Console.WriteLine($"Exported {sites.Count} unique tracepoints to {args[0]}.");
            return 0;
        }
    }
}
