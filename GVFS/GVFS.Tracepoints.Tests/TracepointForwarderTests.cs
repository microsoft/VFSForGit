using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace GVFS.Tracepoints.Tests
{
    public partial class TracepointGeneratorTests
    {
        [TestCase("id = 12;")]
        [TestCase("id += 1;")]
        [TestCase("id++;")]
        [TestCase("(id, _) = (12, 0);")]
        [TestCase("int.TryParse(\"12\", out id);")]
        [TestCase("Rewrite(ref id);")]
        [TestCase("ref int alias = ref id;")]
        [TestCase("System.Runtime.CompilerServices.Unsafe.AsRef(in id) = 12;")]
        [TestCase("System.Runtime.CompilerServices.Unsafe.AsRef(id) = 12;")]
        public void MarkedParametersCannotChangeOrEscape(string mutation)
        {
            AnalysisResult result = Run(Prefix +
                "static void Rewrite(ref int value) {} void Forward([TracepointId] int id) { " + mutation + " Emit(id); } }",
                string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase("captured = 12;")]
        [TestCase("captured += 1;")]
        [TestCase("captured++;")]
        [TestCase("(captured, _) = (12, 0);")]
        [TestCase("int.TryParse(\"12\", out captured);")]
        [TestCase("ref int alias = ref captured;")]
        public void CapturedMembersRejectMutationAndUncheckedInitialization(string mutation)
        {
            AnalysisResult result = Run(Prefix +
                "[TracepointId] readonly int captured; Source([TracepointId] int id) { captured = id; " +
                mutation + " } void Run() { Emit(captured); } }", string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id, bool assign) { if (assign) captured = id; }")]
        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id, bool skip) { if (skip) return; captured = id; }")]
        [TestCase("[TracepointId] int Id { get; }")]
        [TestCase("[TracepointId] int Id { get; } = 12;")]
        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id) { Emit(captured); captured = id; }")]
        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id) { captured = id; } Source() {}")]
        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id) { Log(); captured = id; } void Log() { Emit(captured); }")]
        public void CapturesRequireInitializationOnEveryNormalPath(string body)
        {
            AnalysisResult result = Run(Prefix + body + "}", string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id, bool branch) { if (branch) captured = id; else captured = id; }")]
        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id, bool fail) { if (fail) throw new System.Exception(); captured = id; }")]
        [TestCase("[TracepointId] readonly int captured; Source([TracepointId] int id) { captured = id; } Source([TracepointId] int id, bool unused) : this(id) {}")]
        [TestCase("[TracepointId] int Id { get; } Source([TracepointId] int id) => Id = id;")]
        public void ConditionalThrowingAndDelegatingConstructorsPreserveCaptures(string body)
        {
            AnalysisResult result = Run(Prefix + body + "}", string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics, Is.Empty);
        }

        [TestCase("captured = id; try { Maybe(); } catch (System.InvalidOperationException) {}")]
        [TestCase("captured = id; try { Maybe(); } catch (System.InvalidOperationException) { Emit(captured); }")]
        [TestCase("captured = id; try { Maybe(); } finally { Emit(captured); }")]
        [TestCase("captured = id; try { Maybe(); } catch (System.InvalidOperationException) { Emit(captured); } finally { Emit(captured); }")]
        [TestCase("captured = id; try { Maybe(); } catch (System.InvalidOperationException) when (Accept(captured)) { Emit(captured); }")]
        [TestCase("captured = id; try { try { Maybe(); } finally { Emit(captured); } } catch (System.InvalidOperationException) { Emit(captured); }")]
        [TestCase("captured = id; try { Maybe(); } catch (System.InvalidOperationException) { throw; }")]
        public void ExceptionRegionsRetainCapturesAssignedBeforeTheTry(string body)
        {
            AnalysisResult result = Run(Prefix +
                "[TracepointId] readonly int captured; static void Maybe() {} static bool Accept(int value) => true; Source([TracepointId] int id) { " +
                body + " } }", string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics, Is.Empty);
        }

        [TestCase("try { Maybe(); captured = id; } catch (System.InvalidOperationException) {}")]
        [TestCase("try { Maybe(); captured = id; } catch (System.InvalidOperationException) { Emit(captured); }")]
        [TestCase("try { Maybe(); captured = id; } finally { Emit(captured); }")]
        [TestCase("try { Maybe(); captured = id; } catch (System.InvalidOperationException) when (Accept(captured)) {}")]
        [TestCase("if (assign) captured = id; try { Maybe(); } catch (System.InvalidOperationException) { Emit(captured); }")]
        [TestCase("try { try { Maybe(); captured = id; } catch (System.InvalidOperationException) {} } finally { Emit(captured); }")]
        public void ExceptionRegionsDoNotAssumeTryAssignmentsCompleted(string body)
        {
            AnalysisResult result = Run(Prefix +
                "[TracepointId] readonly int captured; static void Maybe() {} static bool Accept(int value) => true; Source([TracepointId] int id, bool assign) { " +
                body + " } }", string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase("interface Source { [TracepointId] int Id { get; } }")]
        [TestCase("abstract class Source { [TracepointId] public abstract int Id { get; } }")]
        [TestCase("class Source { [TracepointId] public virtual int Id { get; } }")]
        [TestCase("class Source { [TracepointId] public int this[int id] => id; }")]
        [TestCase("record Source([property: TracepointId] int Id);")]
        [TestCase("readonly struct Source { [TracepointId] readonly int id; Source([TracepointId] int value) { id = value; } }")]
        [TestCase("class Source { [TracepointId] static readonly int id; }")]
        public void UnsupportedCapturesCannotHideUncheckedValues(string declaration)
        {
            AnalysisResult result = Run("using GVFS.Common.Tracing; " + declaration, string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase]
        public void ExplicitInterfaceParametersInheritTheForwardingContract()
        {
            AnalysisResult result = Run(@"using GVFS.Common.Tracing;
                interface ITrace { void Forward([TracepointId] int id); }
                class Source : ITrace {
                    static void Emit([TracepointId] int id) {}
                    void ITrace.Forward(int id) { Emit(id); }
                }", string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics, Is.Empty);
        }

        [TestCase("System.Action<int> forward = ([TracepointId] int id) => Emit(id);")]
        [TestCase("System.Action<int, int> forward = Generic<int>;")]
        public void AnonymousFunctionsAndGenericMethodGroupsCannotEraseContracts(string body)
        {
            AnalysisResult result = Run(Prefix + "static void Generic<T>([TracepointId] int id, T value) {} void Run() { " + body + " } }", string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase("0")]
        [TestCase("-1")]
        [TestCase("2147483648")]
        [TestCase("12,Source.cs")]
        [TestCase(" 12")]
        [TestCase("12 ")]
        [TestCase("abc")]
        public void MalformedRetiredLedgerEntriesFailClosed(string retiredLedger)
        {
            AnalysisResult result = Run(Prefix + "}", retiredLedger, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP001"));
        }

        [TestCase]
        public void HandwrittenCodeCannotRegisterArbitraryActiveIds()
        {
            const string source = @"namespace GVFS.Common.Tracing {
                    public static class TracepointCatalog { public static void RegisterGeneratedIds(int[] ids) {} }
                }
                class Source {
                    void Run() { GVFS.Common.Tracing.TracepointCatalog.RegisterGeneratedIds(new[] { 12 }); }
                }";
            AnalysisResult result = Run(source, string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP004"));
        }

        [TestCase]
        public void QuotedMoqSpecificationsKeepMatchersWithoutExemptingRealCalls()
        {
            const string source = @"using Moq; using GVFS.Common.Tracing;
                public interface ITrace { void Emit([TracepointId] int id); }
                class Source { void Run() { Mock<ITrace> mock = new Mock<ITrace>();
                    mock.Setup(trace => trace.Emit(It.IsAny<int>()));
                    mock.Verify(trace => trace.Emit(It.IsAny<int>()));
                } }";
            AnalysisResult result = Run(source, string.Empty, out Compilation compilation);
            Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
            Assert.That(result.Diagnostics, Is.Empty);
        }

        [TestCase]
        public void MarkedIdsRemainUsableAsOrdinaryReadOnlyIndices()
        {
            AnalysisResult result = Run(Prefix +
                "void Forward([TracepointId] int id, int[] values) { values[id] = 0; Emit(id); } }",
                string.Empty, out _);
            Assert.That(result.Diagnostics, Is.Empty);
        }

        [TestCase("mock.Setup(Eager(0));")]
        [TestCase("Eager(0);")]
        public void RealCallsAreCheckedEvenInsideMoqSetupArguments(string body)
        {
            AnalysisResult result = Run(@"using Moq; using GVFS.Common.Tracing;
                public interface ITrace { void Emit([TracepointId] int id); }
                class Source {
                    static System.Linq.Expressions.Expression<System.Action<ITrace>> Eager([TracepointId] int id) => trace => trace.Emit(id);
                    void Run() { Mock<ITrace> mock = new Mock<ITrace>(); " + body + " } }", string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP001"));
        }

        [TestCase]
        public void LookalikeSetupMethodsDoNotSuppressChecks()
        {
            AnalysisResult result = Run(Prefix +
                "static void Setup(System.Linq.Expressions.Expression<System.Action> action) {} void Run() { Setup(() => Emit(0)); } }",
                string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP001"));
        }

        [TestCase]
        public void RealHelpersInsideQuotedMockSpecificationsStillRequireIds()
        {
            AnalysisResult result = Run(@"using Moq; using GVFS.Common.Tracing;
                public interface ITrace { void Emit(int id); }
                class Source {
                    static int Eager([TracepointId] int id) => id;
                    void Run() { Mock<ITrace> mock = new Mock<ITrace>(); mock.Setup(trace => trace.Emit(Eager(0))); }
                }", string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP001"));
        }

        [TestCase]
        public void ConflictingManifestAttributesCannotCrashOrSatisfyTheAnalyzer()
        {
            const string source = @"using GVFS.Common.Tracing;
                [assembly: GVFS.Tracepoints.Generated.Other.TracepointSite]
                namespace GVFS.Tracepoints.Generated.Other {
                    [System.AttributeUsage(System.AttributeTargets.Assembly)]
                    class TracepointSiteAttribute : System.Attribute {}
                }
                class Source {}";
            AnalysisResult result = Run(source, string.Empty, out _);
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Contain("VFSTP001"));
            Assert.That(result.Diagnostics.Select(diagnostic => diagnostic.Id), Does.Not.Contain("AD0001"));
        }
    }
}
