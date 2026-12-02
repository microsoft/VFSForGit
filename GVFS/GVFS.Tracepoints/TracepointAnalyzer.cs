using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace GVFS.Tracepoints
{
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class TracepointAnalyzer : DiagnosticAnalyzer
    {
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => TracepointGenerator.Rules;

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
            context.EnableConcurrentExecution();
            context.RegisterCompilationAction(compilationContext =>
                TracepointGenerator.Analyze(new TracepointAnalysisContext(
                    compilationContext.Compilation,
                    compilationContext.Options.AdditionalFiles,
                    compilationContext.CancellationToken,
                    compilationContext.ReportDiagnostic)));
        }
    }
}
