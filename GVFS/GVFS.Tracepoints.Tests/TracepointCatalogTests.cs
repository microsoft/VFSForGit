using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using GVFS.Tracepoints;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using CatalogProgram = GVFS.TracepointCatalog.Program;

namespace GVFS.Tracepoints.Tests
{
    [TestFixture]
    public class TracepointCatalogTests
    {
        private string directory;

        [SetUp]
        public void CreateDirectory()
        {
            this.directory = Path.Combine(TestContext.CurrentContext.WorkDirectory, "TracepointCatalogTests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(this.directory);
        }

        [TearDown]
        public void DeleteDirectory()
        {
            Directory.Delete(this.directory, recursive: true);
        }

        [TestCase]
        public void CompiledManifestExportsMergesAndRetainsAdjacentInt32Ids()
        {
            const string source = @"using GVFS.Common.Tracing;
                class Source {
                    static void Emit([TracepointId] int id) {}
                    void Run() { Emit(2147483646); Emit(2147483647); }
                }";
            string assembly = this.Emit(source, generate: true);
            string manifest = Path.Combine(this.directory, "manifest.json");
            string merged = Path.Combine(this.directory, "merged.json");
            Assert.That(CatalogProgram.Main(new[] { manifest, assembly, assembly }), Is.Zero);
            Assert.That(CatalogProgram.Main(new[] { "--merge", merged, manifest, manifest }), Is.Zero);
            Assert.That(File.ReadAllText(merged), Is.EqualTo(File.ReadAllText(manifest)));
            using (JsonDocument json = JsonDocument.Parse(File.ReadAllText(merged)))
            {
                Assert.That(json.RootElement.EnumerateArray().Select(site => site.GetProperty("Id").GetInt32()),
                    Is.EqualTo(new[] { 2147483646, 2147483647 }));
                Assert.That(json.RootElement.EnumerateArray().Select(site => site.GetProperty("Path").GetString()),
                    Is.All.EqualTo("Source.cs"));
            }

            string conflict = Path.Combine(this.directory, "conflict.json");
            File.WriteAllText(conflict, File.ReadAllText(manifest).Replace("Source.cs", "Other.cs", StringComparison.Ordinal));
            Assert.That(CatalogProgram.Main(new[] { "--merge", merged, manifest, conflict }), Is.EqualTo(1));
            Assert.That(File.ReadAllText(merged), Is.EqualTo(File.ReadAllText(manifest)), "Rejected input must not replace the output.");
        }

        [TestCase]
        public void GeneratedModuleInitializerRegistersItsSemanticCallsites()
        {
            const string source = @"using GVFS.Common.Tracing;
                namespace GVFS.Common.Tracing {
                    public static class TracepointCatalog {
                        public static int[] Registered { get; private set; }
                        public static void RegisterGeneratedIds(int[] ids) { Registered = ids; }
                    }
                }
                class Source {
                    static void Emit([TracepointId] int id) {}
                    void Run() { Emit(12); Emit(13); }
                }";
            string path = this.Emit(source, generate: true);
            Assembly assembly = Assembly.Load(File.ReadAllBytes(path));
            int[] ids = (int[])assembly.GetType("GVFS.Common.Tracing.TracepointCatalog").GetProperty("Registered").GetValue(null);
            Assert.That(ids, Is.EqualTo(new[] { 12, 13 }));
        }

        [TestCase("[{},{}]")]
        [TestCase("[null]")]
        [TestCase("[]")]
        [TestCase("null")]
        [TestCase("[{\"id\":12,\"Path\":\"Source.cs\",\"Line\":1,\"Column\":1,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":0,\"Path\":\"Source.cs\",\"Line\":1,\"Column\":1,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":-1,\"Path\":\"Source.cs\",\"Line\":1,\"Column\":1,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":2147483648,\"Path\":\"Source.cs\",\"Line\":1,\"Column\":1,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":12,\"Path\":\" C:\\\\Users\\\\build\\\\Source.cs\",\"Line\":1,\"Column\":1,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":12,\"Path\":\"../Source.cs\",\"Line\":1,\"Column\":1,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":12,\"Path\":\"Source.cs\",\"Line\":0,\"Column\":1,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":12,\"Path\":\"Source.cs\",\"Line\":1,\"Column\":0,\"Symbol\":\"Source.Run()\"}]")]
        [TestCase("[{\"Id\":12,\"Path\":\"Source.cs\",\"Line\":1,\"Column\":1,\"Symbol\":null}]")]
        public void InvalidJsonManifestsFailWithoutPublishingOutput(string contents)
        {
            string input = Path.Combine(this.directory, "input.json");
            string output = Path.Combine(this.directory, "output.json");
            File.WriteAllText(input, contents);
            Assert.That(CatalogProgram.Main(new[] { "--merge", output, input }), Is.EqualTo(1));
            Assert.That(File.Exists(output), Is.False);
        }

        [TestCase("int id", "12", false)]
        [TestCase("long id, string path, int line, int column, string symbol", "12, \"Source.cs\", 1, 1, \"Source.Run()\"", false)]
        [TestCase("int id, string path, int line, int column, string symbol", "12, @\"C:\\Users\\build\\Source.cs\", 1, 1, \"Source.Run()\"", false)]
        [TestCase("int id, string path, int line, int column, string symbol", "12, \"Source.cs\", 1, 1, \"Source.Run()\", Extra = 5", false)]
        [TestCase("int id, string path, int line, int column, string symbol", "12, \"Source.cs\", 1, 1, \"Source.Run()\"", true)]
        public void InvalidAttributeMetadataFailsWithoutPublishingOutput(string parameters, string arguments, bool corruptProlog)
        {
            string source = @"[assembly: GVFS.Tracepoints.Generated.A_CatalogFixture.TracepointSite(" + arguments + @")]
                namespace GVFS.Tracepoints.Generated.A_CatalogFixture {
                    [System.AttributeUsage(System.AttributeTargets.Assembly)]
                    internal sealed class TracepointSiteAttribute : System.Attribute {
                        public TracepointSiteAttribute(" + parameters + @") {}
                        public int Extra { get; set; }
                    }
                }";
            string assembly = this.Emit(source, generate: false);
            if (corruptProlog)
            {
                byte[] image = File.ReadAllBytes(assembly);
                using MemoryStream stream = new MemoryStream(image, writable: false);
                using PEReader pe = new PEReader(stream);
                MetadataReader metadata = pe.GetMetadataReader();
                CustomAttribute attribute = metadata.GetCustomAttribute(metadata.GetAssemblyDefinition().GetCustomAttributes()
                    .Single(handle => metadata.GetCustomAttribute(handle).Constructor.Kind == HandleKind.MethodDefinition));
                byte[] blob = metadata.GetBlobBytes(attribute.Value);
                int offset = image.AsSpan().IndexOf(blob);
                Assert.That(offset, Is.GreaterThanOrEqualTo(0));
                image[offset] = 0;
                File.WriteAllBytes(assembly, image);
            }

            string output = Path.Combine(this.directory, "output.json");
            Assert.That(CatalogProgram.Main(new[] { output, assembly }), Is.EqualTo(1));
            Assert.That(File.Exists(output), Is.False);
        }

        [TestCase]
        public void AnAssemblyWithoutInstrumentationCannotProduceASuccessfulCatalog()
        {
            string assembly = this.Emit("class Source {}", generate: false);
            string output = Path.Combine(this.directory, "empty.json");
            Assert.That(CatalogProgram.Main(new[] { output, assembly }), Is.EqualTo(1));
            Assert.That(File.Exists(output), Is.False);
        }

        [TestCase(false, 1)]
        [TestCase(true, 0)]
        public void EveryBatchInputRequiresAGeneratedManifest(bool generateEmpty, int expected)
        {
            string first = this.Emit("using GVFS.Common.Tracing; class Source { static void Emit([TracepointId] int id) {} void Run() { Emit(12); } }", generate: true);
            string instrumented = Path.Combine(this.directory, "instrumented.dll");
            File.Move(first, instrumented);
            string empty = this.Emit("class Empty {}", generate: generateEmpty);
            string output = Path.Combine(this.directory, "batch.json");
            Assert.That(CatalogProgram.Main(new[] { output, instrumented, empty }), Is.EqualTo(expected));
            Assert.That(File.Exists(output), Is.EqualTo(expected == 0));
        }

        [TestCase]
        public void NetmodulesCannotMasqueradeAsAnAssemblyInventory()
        {
            string module = this.Emit("class Source {}", generate: false, kind: OutputKind.NetModule);
            string output = Path.Combine(this.directory, "module.json");
            Assert.That(CatalogProgram.Main(new[] { output, module }), Is.EqualTo(1));
            Assert.That(File.Exists(output), Is.False);
        }

        private string Emit(string source, bool generate, OutputKind kind = OutputKind.DynamicallyLinkedLibrary)
        {
            IEnumerable<MetadataReference> references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
                .Split(Path.PathSeparator)
                .Append(typeof(GVFS.Common.Tracing.TracepointIdAttribute).Assembly.Location)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => MetadataReference.CreateFromFile(path));
            Compilation compilation = CSharpCompilation.Create("CatalogFixture",
                new[] { CSharpSyntaxTree.ParseText(source, path: @"C:\tracepoint-tests\Source.cs") }, references,
                new CSharpCompilationOptions(kind));
            if (generate)
            {
                GeneratorDriver driver = CSharpGeneratorDriver.Create(new[] { new TracepointGenerator() }, new[] { new RetiredLedgerFile() });
                driver.RunGeneratorsAndUpdateCompilation(compilation, out compilation, out _);
            }

            string path = Path.Combine(this.directory, "fixture.dll");
            Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(path);
            Assert.That(result.Success, Is.True, string.Join(Environment.NewLine, result.Diagnostics));
            return path;
        }

        private sealed class RetiredLedgerFile : AdditionalText
        {
            public override string Path => @"C:\tracepoint-tests\RetiredTracepointIds.txt";
            public override SourceText GetText(System.Threading.CancellationToken cancellationToken = default)
                => SourceText.From(string.Empty);
        }
    }
}
