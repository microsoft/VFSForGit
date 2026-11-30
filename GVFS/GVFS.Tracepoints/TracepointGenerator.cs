using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace GVFS.Tracepoints
{
    [Generator]
    public sealed class TracepointGenerator : ISourceGenerator
    {
        private const string AttributeName = "GVFS.Common.Tracing.TracepointIdAttribute";
        private static readonly DiagnosticDescriptor InvalidId = Rule("VFSTP001", "Invalid tracepoint ID", "{0}");
        private static readonly DiagnosticDescriptor DuplicateId = Rule("VFSTP002", "Duplicate tracepoint ID", "Tracepoint ID {0} also appears at {1}");
        private static readonly DiagnosticDescriptor RetiredId = Rule("VFSTP003", "Retired tracepoint ID", "Tracepoint ID {0} is retired and must not be reused");
        private static readonly DiagnosticDescriptor InvalidForwarder = Rule("VFSTP004", "Invalid tracepoint forwarder", "{0}");
        private static readonly DiagnosticDescriptor MissingManifest = Rule("VFSTP005", "Missing tracepoint manifest entry", "Introduce tracepoint ID {0} in compiler input, then forward it from generated code");
        internal static readonly ImmutableArray<DiagnosticDescriptor> Rules = ImmutableArray.Create(InvalidId, DuplicateId, RetiredId, InvalidForwarder, MissingManifest);

        public void Initialize(GeneratorInitializationContext context)
        {
        }

        public void Execute(GeneratorExecutionContext context)
        {
            // The analyzer checks the completed compilation, including other generators' output.
            Analyze(new TracepointAnalysisContext(
                context.Compilation,
                context.AdditionalFiles,
                context.CancellationToken,
                diagnostic => { },
                (name, source) => context.AddSource(name, source)));
        }

        internal static void Analyze(TracepointAnalysisContext context)
        {
            AdditionalText[] ledgerFiles = context.AdditionalFiles.Where(file => Path.GetFileName(file.Path) == "RetiredTracepointIds.txt").ToArray();
            if (ledgerFiles.Length != 1)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidId, Location.None, "Exactly one RetiredTracepointIds.txt file is required."));
                return;
            }

            AdditionalText ledgerFile = ledgerFiles[0];
            Microsoft.CodeAnalysis.Text.SourceText ledgerText = ledgerFile.GetText(context.CancellationToken);
            if (ledgerText == null)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidId, Location.None, "Cannot read RetiredTracepointIds.txt."));
                return;
            }

            HashSet<int> retiredIds = new HashSet<int>();
            foreach (string line in ledgerText.ToString().Split('\n'))
            {
                string entry = line.TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(entry) || entry.StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!int.TryParse(entry, NumberStyles.None, CultureInfo.InvariantCulture, out int id) ||
                    id <= 0 || !retiredIds.Add(id))
                {
                    context.ReportDiagnostic(Diagnostic.Create(InvalidId, Location.None, "RetiredTracepointIds.txt contains an invalid or duplicate entry: " + entry));
                }
            }

            string root = Path.GetDirectoryName(Path.GetFullPath(ledgerFile.Path)) + Path.DirectorySeparatorChar;
            Dictionary<int, Site> sites = new Dictionary<int, Site>();
            HashSet<INamedTypeSymbol> checkedTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            List<SyntaxNode> registrations = new List<SyntaxNode>();
            foreach (SyntaxTree tree in context.Compilation.SyntaxTrees)
            {
                SemanticModel model = context.Compilation.GetSemanticModel(tree);
                foreach (SyntaxNode node in tree.GetRoot(context.CancellationToken).DescendantNodes())
                {
                    if (node is ArgumentSyntax argument && model.GetOperation(argument, context.CancellationToken) is IArgumentOperation operation && IsMarked(operation.Parameter))
                    {
                        if (!IsMockSpecification(operation))
                        {
                            Check(operation.Value, argument, model, root, retiredIds, sites, context);
                        }
                    }
                    else if (node is TypeDeclarationSyntax type && model.GetDeclaredSymbol(type, context.CancellationToken) is INamedTypeSymbol typeSymbol && checkedTypes.Add(typeSymbol))
                    {
                        TracepointForwarders.CheckType(typeSymbol, context);
                    }
                    else if (node is ParameterSyntax parameter && model.GetDeclaredSymbol(parameter, context.CancellationToken) is IParameterSymbol parameterSymbol && IsMarked(parameterSymbol))
                    {
                        TracepointParameterContract.Check(parameterSymbol, parameter, context);
                    }
                    else if ((node is MemberAccessExpressionSyntax || node is SimpleNameSyntax) &&
                        model.GetOperation(node, context.CancellationToken) is IMethodReferenceOperation methodReference &&
                        methodReference.Method.Parameters.Any(IsMarked))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(InvalidForwarder, node.GetLocation(), "Use a lambda with an explicit tracepoint ID instead of a tracing method group."));
                    }

                    IMethodSymbol registrationMethod = null;
                    if (node is InvocationExpressionSyntax && model.GetOperation(node, context.CancellationToken) is IInvocationOperation registration)
                    {
                        registrationMethod = registration.TargetMethod;
                    }
                    else if ((node is MemberAccessExpressionSyntax || node is SimpleNameSyntax) &&
                        model.GetOperation(node, context.CancellationToken) is IMethodReferenceOperation reference)
                    {
                        registrationMethod = reference.Method;
                    }

                    if (registrationMethod?.Name == "RegisterGeneratedIds" &&
                        registrationMethod.ContainingType.ToDisplayString() == "GVFS.Common.Tracing.TracepointCatalog")
                    {
                        registrations.Add(node);
                    }

                    TracepointForwarders.CheckWrite(node, model, context);
                }
            }

            string manifestNamespace = TracepointSchema.GetManifestNamespace(context.Compilation.AssemblyName);
            string generatedSource = CreateManifest(context.Compilation, sites);
            foreach (SyntaxNode registration in registrations)
            {
                if (!string.Equals(registration.SyntaxTree.GetText(context.CancellationToken).ToString(), generatedSource, StringComparison.Ordinal))
                {
                    RejectForwarder(registration, context, "Active-ID registration must match the generated module initializer and semantic inventory.");
                }
            }

            if (context.AddSource == null)
            {
                HashSet<int> manifestIds = new HashSet<int>();
                foreach (AttributeData attribute in context.Compilation.Assembly.GetAttributes())
                {
                    if (attribute.AttributeClass?.Name != "TracepointSiteAttribute" ||
                        !attribute.AttributeClass.ContainingNamespace.ToDisplayString().StartsWith("GVFS.Tracepoints.Generated.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    ImmutableArray<TypedConstant> arguments = attribute.ConstructorArguments;
                    if (attribute.AttributeClass.ContainingNamespace.ToDisplayString() != manifestNamespace ||
                        arguments.Length != 5 || !(arguments[0].Value is int id) || id <= 0 ||
                        !(arguments[1].Value is string path) || !TracepointSchema.IsRepositoryPath(path) ||
                        !(arguments[2].Value is int line) || line <= 0 ||
                        !(arguments[3].Value is int column) || column <= 0 ||
                        !(arguments[4].Value is string symbol) || string.IsNullOrWhiteSpace(symbol) ||
                        attribute.NamedArguments.Length != 0 ||
                        !sites.TryGetValue(id, out Site site) || path != site.Path || line != site.Line ||
                        column != site.Column || symbol != site.Symbol || !manifestIds.Add(id))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(InvalidId, attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation(), "Invalid tracepoint manifest attribute."));
                    }
                }
                foreach (Site site in sites.Values)
                {
                    if (!manifestIds.Contains(site.Id))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(MissingManifest, site.Location, site.Id));
                    }
                }

                return;
            }

            context.AddSource("TracepointManifest.g.cs", generatedSource);
        }

        private static string CreateManifest(Compilation compilation, Dictionary<int, Site> sites)
        {
            string manifestNamespace = TracepointSchema.GetManifestNamespace(compilation.AssemblyName);
            StringBuilder manifest = new StringBuilder("// <auto-generated/>\n");
            foreach (Site site in sites.Values.OrderBy(site => site.Id))
            {
                manifest.Append("[assembly: ").Append(manifestNamespace).Append(".TracepointSiteAttribute(")
                    .Append(site.Id.ToString(CultureInfo.InvariantCulture)).Append(", ")
                    .Append(Literal(site.Path)).Append(", ").Append(site.Line).Append(", ").Append(site.Column).Append(", ")
                    .Append(Literal(site.Symbol)).Append(")]\n");
            }

            manifest.Append(@"
namespace ").Append(manifestNamespace).Append(@"
{
    [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class TracepointSiteAttribute : System.Attribute
    {
        public TracepointSiteAttribute(int id, string path, int line, int column, string symbol) { }
    }
}
");
            if (sites.Count != 0 && compilation.GetTypeByMetadataName("GVFS.Common.Tracing.TracepointCatalog") != null)
            {
                string ids = string.Join(", ", sites.Keys.OrderBy(id => id).Select(id => id.ToString(CultureInfo.InvariantCulture)));
                manifest.Append(@"
namespace ").Append(manifestNamespace).Append(@"
{
    internal static class TracepointRegistration
    {
        [System.Runtime.CompilerServices.ModuleInitializer]
        internal static void Register()
        {
            global::GVFS.Common.Tracing.TracepointCatalog.RegisterGeneratedIds(new int[] { ").Append(ids).Append(@" });
        }
    }
}
");
            }

            return manifest.ToString();
        }

        private static DiagnosticDescriptor Rule(string id, string title, string message)
        {
            return new DiagnosticDescriptor(id, title, message, "Tracing", DiagnosticSeverity.Error, isEnabledByDefault: true, customTags: new[] { WellKnownDiagnosticTags.NotConfigurable });
        }

        private static void Check(
            IOperation value,
            SyntaxNode node,
            SemanticModel model,
            string root,
            HashSet<int> retiredIds,
            Dictionary<int, Site> sites,
            TracepointAnalysisContext context)
        {
            Optional<object> constant = value?.ConstantValue ?? default;
            while (value is IConversionOperation conversion && conversion.Conversion.IsIdentity)
            {
                value = conversion.Operand;
            }

            if (value is IParameterReferenceOperation parameter && IsMarked(parameter.Parameter) || IsMarkedMember(value))
            {
                return;
            }

            if (!constant.HasValue || !(constant.Value is int id))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidId, node.GetLocation(), "Use a positive Int32 constant or forward an explicitly marked tracepoint ID."));
                return;
            }

            if (id <= 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidId, node.GetLocation(), "Tracepoint IDs must be positive Int32 values."));
                return;
            }

            if (retiredIds.Contains(id))
            {
                context.ReportDiagnostic(Diagnostic.Create(RetiredId, node.GetLocation(), id));
                return;
            }

            string fullPath = Path.GetFullPath(Path.IsPathRooted(node.SyntaxTree.FilePath) ? node.SyntaxTree.FilePath : Path.Combine(root, node.SyntaxTree.FilePath));
            string path = fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? Normalize(fullPath.Substring(root.Length)) : null;
            if (path == null || !TracepointSchema.IsRepositoryPath(path))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidId, node.GetLocation(), "Tracepoint source must have a repository-relative path."));
                return;
            }

            FileLinePositionSpan position = node.GetLocation().GetLineSpan();
            Site site = new Site
            {
                Id = id,
                Path = path ?? "(source outside repository)",
                Line = position.StartLinePosition.Line + 1,
                Column = position.StartLinePosition.Character + 1,
                Symbol = model.GetEnclosingSymbol(node.SpanStart, context.CancellationToken)?.ToDisplayString() ?? string.Empty,
                Location = node.GetLocation(),
            };
            if (sites.TryGetValue(id, out Site previous))
            {
                context.ReportDiagnostic(Diagnostic.Create(DuplicateId, node.GetLocation(), id, previous.Path + ":" + previous.Line));
            }
            else
            {
                sites.Add(id, site);
            }
        }

        private static bool IsMarkedMember(IOperation operation)
        {
            return operation is IFieldReferenceOperation field && !field.Field.IsConst && IsMarked(field.Field) ||
                operation is IPropertyReferenceOperation property && IsMarked(property.Property);
        }

        private static bool IsMockSpecification(IOperation operation)
        {
            for (IOperation parent = operation.Parent; parent != null; parent = parent.Parent)
            {
                if (parent is IAnonymousFunctionOperation lambda)
                {
                    IOperation expressionValue = lambda.Parent is IDelegateCreationOperation creation ? creation.Parent : lambda.Parent;
                    return operation.Parent is IInvocationOperation call &&
                        call.Instance is IParameterReferenceOperation receiver &&
                        SymbolEqualityComparer.Default.Equals(receiver.Parameter.ContainingSymbol, lambda.Symbol) &&
                        expressionValue is IConversionOperation conversion &&
                        conversion.Type is INamedTypeSymbol expression &&
                        expression.OriginalDefinition.ToDisplayString() == "System.Linq.Expressions.Expression<TDelegate>" &&
                        conversion.Parent is IArgumentOperation specification &&
                        specification.Parent is IInvocationOperation invocation &&
                        invocation.TargetMethod.ContainingAssembly.Name == "Moq" &&
                        (invocation.TargetMethod.Name == "Setup" || invocation.TargetMethod.Name == "Verify");
                }
            }

            return false;
        }

        internal static bool IsMarked(ISymbol symbol)
        {
            if (symbol == null)
            {
                return false;
            }

            if (symbol.GetAttributes().Any(attribute => attribute.AttributeClass?.ToDisplayString() == AttributeName))
            {
                return true;
            }

            if (symbol is IParameterSymbol parameter && parameter.ContainingSymbol is IMethodSymbol method)
            {
                if (method.ExplicitInterfaceImplementations.Any(member => IsMarked(member.Parameters[parameter.Ordinal])))
                {
                    return true;
                }

                if (method.OverriddenMethod != null && IsMarked(method.OverriddenMethod.Parameters[parameter.Ordinal]))
                {
                    return true;
                }

                foreach (INamedTypeSymbol contract in method.ContainingType.AllInterfaces)
                {
                    foreach (IMethodSymbol member in contract.GetMembers(method.Name).OfType<IMethodSymbol>())
                    {
                        if (SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member), method) &&
                            IsMarked(member.Parameters[parameter.Ordinal]))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        internal static void RejectForwarder(SyntaxNode node, TracepointAnalysisContext context, string message)
            => context.ReportDiagnostic(Diagnostic.Create(InvalidForwarder, node.GetLocation(), message));

        private static string Normalize(string path) => path.Replace('/', '\\');
        private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

        private sealed class Site
        {
            public int Id { get; set; }
            public string Path { get; set; }
            public int Line { get; set; }
            public int Column { get; set; }
            public string Symbol { get; set; }
            public Location Location { get; set; }
        }
    }

    internal sealed class TracepointAnalysisContext
    {
        public TracepointAnalysisContext(Compilation compilation, ImmutableArray<AdditionalText> additionalFiles, CancellationToken cancellationToken, Action<Diagnostic> reportDiagnostic, Action<string, string> addSource = null)
        {
            this.Compilation = compilation;
            this.AdditionalFiles = additionalFiles;
            this.CancellationToken = cancellationToken;
            this.ReportDiagnostic = reportDiagnostic;
            this.AddSource = addSource;
        }

        public Compilation Compilation { get; }
        public ImmutableArray<AdditionalText> AdditionalFiles { get; }
        public CancellationToken CancellationToken { get; }
        public Action<Diagnostic> ReportDiagnostic { get; }
        public Action<string, string> AddSource { get; }
    }
}
