using System.Linq;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace GVFS.Tracepoints.Tests
{
    public partial class TracepointGeneratorTests
    {
        private const string Sink = "using GVFS.Common.Tracing; public static class Sink { public static void Emit([TracepointId] int id) {} } ";
        private const string RegistrationStub = "namespace GVFS.Common.Tracing { public static class TracepointCatalog { public static void RegisterGeneratedIds(int[] ids) {} } } ";

        [TestCase("static class E { public static void Log([TracepointId] this int id) => Sink.Emit(id); } class C { void Run() { System.Environment.TickCount.Log(); } }")]
        [TestCase("class C { public static implicit operator C([TracepointId] int id) { Sink.Emit(id); return new C(); } void Run() { C value = System.Environment.TickCount; } }")]
        [TestCase("class C { public static C operator +(C value, [TracepointId] int id) { Sink.Emit(id); return value; } void Run() { C value = new C(); _ = value + System.Environment.TickCount; } }")]
        [TestCase("class C : System.Collections.IEnumerable { public void Add([TracepointId] int id) => Sink.Emit(id); public System.Collections.IEnumerator GetEnumerator() => System.Array.Empty<int>().GetEnumerator(); void Run() { var c = new C { System.Environment.TickCount }; } }")]
        [TestCase("class C { public int Length => 1; public int this[int index] => 0; public C Slice([TracepointId] int start, int count) { Sink.Emit(start); return this; } void Run() { var c = this[..]; } }")]
        [TestCase("[System.Runtime.CompilerServices.InterpolatedStringHandler] public struct H { public H(int literalLength, int formattedCount) {} public void AppendLiteral(string s) {} public void AppendFormatted([TracepointId] int id) { Sink.Emit(id); } } class C { static void Log(H h) {} void Run() { Log($\"{System.Environment.TickCount}\"); } }")]
        [TestCase("class C : System.Attribute { public C([TracepointId] int id) { Sink.Emit(id); } } [C(12)] class D {}")]
        public void CompilerBoundParametersCannotHideIntroductions(string source)
        {
            AnalysisResult result = Run(Sink + source, string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase]
        public void ExtensionMethodsCanForwardExplicitNonReceiverIds()
        {
            AnalysisResult result = Run(Sink +
                "class C {} static class E { public static void Log(this C receiver, [TracepointId] int id) => Sink.Emit(id); } " +
                "class Caller { void Run() { new C().Log(12); } }",
                string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics, Is.Empty);
        }

        [TestCase("interface ILog { void Log(int id); } class C : ILog { public void Log([TracepointId] int id) => Sink.Emit(id); void Run() { ((ILog)this).Log(System.Environment.TickCount); } }")]
        [TestCase("interface ILog { void Log(int id); } class C : ILog { void ILog.Log([TracepointId] int id) => Sink.Emit(id); void Run() { ((ILog)this).Log(System.Environment.TickCount); } }")]
        [TestCase("class B { public virtual void Log(int id) {} } class C : B { public override void Log([TracepointId] int id) => Sink.Emit(id); void Run() { ((B)this).Log(System.Environment.TickCount); } }")]
        public void ImplementationsCannotStrengthenUnmarkedDispatchContracts(string source)
        {
            AnalysisResult result = Run(Sink + source, string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase("class C { public C([TracepointId] int id) {} void Run() { _ = new C(0); } }", "", "VFSTP001")]
        [TestCase("class C { public C([TracepointId] int id) {} void Run() { _ = new C(12); _ = new C(12); } }", "", "VFSTP002")]
        [TestCase("class C { C() : this(0) {} C([TracepointId] int id) {} }", "", "VFSTP001")]
        [TestCase("class C { public C([TracepointId] int id) {} void Run() { _ = new C(12); } }", "12", "VFSTP003")]
        public void ConstructorArgumentsReceiveSemanticChecks(string source, string retired, string expected)
        {
            AnalysisResult result = Run("using GVFS.Common.Tracing; " + source, retired, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain(expected));
        }

        [TestCase("TracepointManifest.g.cs")]
        [TestCase("Evil.TracepointManifest.g.cs")]
        public void HandwrittenGeneratedFileNamesCannotRegisterIds(string fileName)
        {
            AnalysisResult result = Run(RegistrationStub + "class C { void Run() { GVFS.Common.Tracing.TracepointCatalog.RegisterGeneratedIds(new[] { 99999 }); } }",
                string.Empty, out _, sourcePath: @"C:\tracepoint-tests\src\" + fileName);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase]
        public void RegistrationMethodGroupsCannotEraseTheRestriction()
        {
            AnalysisResult result = Run(RegistrationStub +
                "class C { void Run() { System.Action<int[]> register = GVFS.Common.Tracing.TracepointCatalog.RegisterGeneratedIds; register(new[] { 99999 }); } }",
                string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase]
        public void OtherGeneratorsCannotRegisterAnUnmanifestedInventory()
        {
            AnalysisResult result = Run(RegistrationStub, string.Empty, out _, new ForeignRegistrationGenerator());
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        private sealed class ForeignRegistrationGenerator : ISourceGenerator
        {
            public void Initialize(GeneratorInitializationContext context)
            {
            }

            public void Execute(GeneratorExecutionContext context)
            {
                context.AddSource("TracepointManifest.g.cs",
                    "class Foreign { void Register() { GVFS.Common.Tracing.TracepointCatalog.RegisterGeneratedIds(new[] { 99999 }); } }");
            }
        }
    }
}
