using System.Linq;
using Microsoft.CodeAnalysis;

namespace GVFS.Tracepoints
{
    internal static class TracepointParameterContract
    {
        internal static void Check(IParameterSymbol parameter, SyntaxNode declaration, TracepointAnalysisContext context)
        {
            if (parameter.Type.SpecialType != SpecialType.System_Int32 || parameter.IsOptional || parameter.RefKind != RefKind.None ||
                !(parameter.ContainingSymbol is IMethodSymbol method) ||
                (method.MethodKind != MethodKind.Ordinary && method.MethodKind != MethodKind.Constructor &&
                    method.MethodKind != MethodKind.LocalFunction && method.MethodKind != MethodKind.ExplicitInterfaceImplementation))
            {
                TracepointGenerator.RejectForwarder(declaration, context, "Tracepoint forwarders require an explicit, required Int32 method or constructor parameter.");
                return;
            }

            bool handler = method.ContainingType.GetAttributes().Any(attribute =>
                attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InterpolatedStringHandlerAttribute");
            bool attributeConstructor = false;
            for (INamedTypeSymbol type = method.ContainingType; type != null; type = type.BaseType)
            {
                attributeConstructor |= method.MethodKind == MethodKind.Constructor && type.ToDisplayString() == "System.Attribute";
            }

            if (parameter.IsThis || method.IsExtensionMethod && parameter.Ordinal == 0 || handler || attributeConstructor ||
                method.MethodKind == MethodKind.Ordinary && (method.Name == "Add" || method.Name == "Slice"))
            {
                TracepointGenerator.RejectForwarder(declaration, context, "Tracepoint IDs require explicit call arguments, not compiler-bound receivers, operators, attributes, handlers, or collection/slice patterns.");
            }

            if (method.OverriddenMethod != null && !TracepointGenerator.IsMarked(method.OverriddenMethod.Parameters[parameter.Ordinal]) ||
                method.ExplicitInterfaceImplementations.Any(member => !TracepointGenerator.IsMarked(member.Parameters[parameter.Ordinal])))
            {
                TracepointGenerator.RejectForwarder(declaration, context, "An override or implementation cannot add a tracepoint contract to an unmarked dispatch parameter.");
            }

            foreach (INamedTypeSymbol contract in method.ContainingType.AllInterfaces)
            {
                foreach (IMethodSymbol member in contract.GetMembers(method.Name).OfType<IMethodSymbol>())
                {
                    if (SymbolEqualityComparer.Default.Equals(method.ContainingType.FindImplementationForInterfaceMember(member), method) &&
                        !TracepointGenerator.IsMarked(member.Parameters[parameter.Ordinal]))
                    {
                        TracepointGenerator.RejectForwarder(declaration, context, "Every interface dispatch parameter must declare the tracepoint contract.");
                    }
                }
            }
        }
    }
}
