using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace GVFS.Tracepoints
{
    internal static class TracepointForwarders
    {
        internal static void CheckWrite(SyntaxNode node, SemanticModel model, TracepointAnalysisContext context)
        {
            IOperation target = null;
            if (node is AssignmentExpressionSyntax && model.GetOperation(node, context.CancellationToken) is IAssignmentOperation assignment)
            {
                target = assignment.Target;
                if (assignment is ISimpleAssignmentOperation simple && !simple.IsRef && IsCaptureTarget(target) &&
                    model.GetEnclosingSymbol(node.SpanStart, context.CancellationToken) is IMethodSymbol constructor &&
                    constructor.MethodKind == MethodKind.Constructor &&
                    SymbolEqualityComparer.Default.Equals(constructor.ContainingType, GetMarkedSymbol(target)?.ContainingType) &&
                    simple.Value is IParameterReferenceOperation parameter && TracepointGenerator.IsMarked(parameter.Parameter))
                {
                    return;
                }
            }
            else if ((node is PrefixUnaryExpressionSyntax || node is PostfixUnaryExpressionSyntax) &&
                model.GetOperation(node, context.CancellationToken) is IIncrementOrDecrementOperation increment)
            {
                target = increment.Target;
            }
            else if (node is ArgumentSyntax argument &&
                model.GetOperation(argument, context.CancellationToken) is IArgumentOperation passed &&
                passed.Parameter?.RefKind != RefKind.None)
            {
                target = passed.Value;
            }
            else if (node is RefExpressionSyntax reference)
            {
                target = model.GetOperation(reference.Expression, context.CancellationToken);
            }

            if (WritesMarkedValue(target))
            {
                TracepointGenerator.RejectForwarder(node, context, "Do not mutate or expose a marked tracepoint ID by reference. Capture a marked parameter directly in its constructor.");
            }
        }

        internal static void CheckType(INamedTypeSymbol type, TracepointAnalysisContext context)
        {
            List<ISymbol> captures = new List<ISymbol>();
            foreach (ISymbol member in type.GetMembers().Where(TracepointGenerator.IsMarked))
            {
                SyntaxNode declaration = member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(context.CancellationToken);
                bool valid;
                if (member is IFieldSymbol field)
                {
                    valid = field.Type.SpecialType == SpecialType.System_Int32 &&
                        (field.IsConst || field.IsReadOnly && !field.IsStatic && type.TypeKind == TypeKind.Class &&
                        declaration is VariableDeclaratorSyntax variable && variable.Initializer == null);
                    if (field.IsConst && valid)
                    {
                        continue;
                    }
                }
                else if (member is IPropertySymbol property)
                {
                    valid = type.TypeKind == TypeKind.Class && !property.IsStatic &&
                        property.Type.SpecialType == SpecialType.System_Int32 && property.SetMethod == null &&
                        !property.IsAbstract && !property.IsVirtual && !property.IsOverride && !property.IsExtern &&
                        !property.IsIndexer && !property.ReturnsByRef && !property.ReturnsByRefReadonly &&
                        declaration is PropertyDeclarationSyntax syntax && syntax.Initializer == null &&
                        syntax.ExpressionBody == null && syntax.AccessorList != null &&
                        syntax.AccessorList.Accessors.All(accessor => accessor.Body == null && accessor.ExpressionBody == null);
                }
                else
                {
                    continue;
                }

                if (!valid)
                {
                    TracepointGenerator.RejectForwarder(declaration ?? type.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken), context,
                        "A captured tracepoint ID must be an instance readonly Int32 field or non-virtual get-only auto-property in a class, initialized from a marked constructor parameter.");
                    continue;
                }

                captures.Add(member);
            }

            if (captures.Count == 0)
            {
                return;
            }

            foreach (IMethodSymbol constructor in type.InstanceConstructors)
            {
                ConstructorDeclarationSyntax syntax = constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(context.CancellationToken) as ConstructorDeclarationSyntax;
                if (syntax == null)
                {
                    TracepointGenerator.RejectForwarder(type.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken), context, "Every constructor must initialize its captured tracepoint IDs.");
                    continue;
                }

                if (syntax.Body == null && syntax.ExpressionBody == null)
                {
                    TracepointGenerator.RejectForwarder(syntax, context, "A constructor with captured tracepoint IDs requires a body.");
                    continue;
                }

                SemanticModel model = context.Compilation.GetSemanticModel(syntax.SyntaxTree);
                ControlFlowGraph graph = ControlFlowGraph.Create(syntax, model, context.CancellationToken);
                if (graph == null)
                {
                    TracepointGenerator.RejectForwarder(syntax, context, "Cannot check tracepoint capture initialization in this constructor.");
                    continue;
                }

                CheckInitialization(graph, captures, syntax, context);
            }
        }

        private static void CheckInitialization(ControlFlowGraph graph, List<ISymbol> captures, ConstructorDeclarationSyntax syntax, TracepointAnalysisContext context)
        {
            INamedTypeSymbol containingType = context.Compilation.GetSemanticModel(syntax.SyntaxTree).GetDeclaredSymbol(syntax, context.CancellationToken).ContainingType;
            HashSet<ISymbol>[] assigned = graph.Blocks.Select(block => new HashSet<ISymbol>(captures, SymbolEqualityComparer.Default)).ToArray();
            assigned[0].Clear();
            bool changed;
            do
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                changed = false;
                foreach (BasicBlock block in graph.Blocks.Where(block => block.IsReachable))
                {
                    HashSet<ISymbol> state = Input(block);
                    VisitBlock(block, state, reportReads: false);
                    if (!assigned[block.Ordinal].SetEquals(state))
                    {
                        assigned[block.Ordinal] = state;
                        changed = true;
                    }
                }
            }
            while (changed);

            foreach (BasicBlock block in graph.Blocks.Where(block => block.IsReachable))
            {
                VisitBlock(block, Input(block), reportReads: true);
                if (block.Kind == BasicBlockKind.Exit && !captures.All(assigned[block.Ordinal].Contains))
                {
                    TracepointGenerator.RejectForwarder(syntax, context, "Initialize every captured tracepoint ID on every normal constructor path.");
                }
            }

            HashSet<ISymbol> Input(BasicBlock block)
            {
                HashSet<ISymbol> state = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                bool first = true;
                foreach (ControlFlowBranch predecessor in block.Predecessors.Where(branch => branch.Source.IsReachable))
                {
                    if (first)
                    {
                        state.UnionWith(assigned[predecessor.Source.Ordinal]);
                        first = false;
                    }
                    else
                    {
                        state.IntersectWith(assigned[predecessor.Source.Ordinal]);
                    }
                }

                // Exception entries have no ordinary predecessor. Only captures known before
                // the protected try are safe on every exceptional path through it.
                for (ControlFlowRegion region = block.EnclosingRegion; region != null && region.FirstBlockOrdinal == block.Ordinal; region = region.EnclosingRegion)
                {
                    if ((region.Kind == ControlFlowRegionKind.Catch || region.Kind == ControlFlowRegionKind.Finally ||
                        region.Kind == ControlFlowRegionKind.FilterAndHandler) &&
                        (region.EnclosingRegion?.Kind == ControlFlowRegionKind.TryAndCatch ||
                            region.EnclosingRegion?.Kind == ControlFlowRegionKind.TryAndFinally))
                    {
                        ControlFlowRegion protectedRegion = region.EnclosingRegion.NestedRegions.First(nested => nested.Kind == ControlFlowRegionKind.Try);
                        HashSet<ISymbol> exceptionEntry = Input(graph.Blocks[protectedRegion.FirstBlockOrdinal]);
                        if (first)
                        {
                            state.UnionWith(exceptionEntry);
                            first = false;
                        }
                        else
                        {
                            state.IntersectWith(exceptionEntry);
                        }
                    }
                }

                return state;
            }

            void VisitBlock(BasicBlock block, HashSet<ISymbol> state, bool reportReads)
            {
                foreach (IOperation operation in block.Operations)
                {
                    Visit(operation, state, reportReads);
                }

                if (block.BranchValue != null)
                {
                    Visit(block.BranchValue, state, reportReads);
                }
            }

            void Visit(IOperation operation, HashSet<ISymbol> state, bool reportReads)
            {
                if (operation is ISimpleAssignmentOperation assignment && IsCaptureTarget(assignment.Target) && GetMarkedSymbol(assignment.Target) is ISymbol member)
                {
                    Visit(assignment.Value, state, reportReads);
                    state.Add(member);
                    return;
                }

                if (operation is IInvocationOperation invocation && invocation.TargetMethod.MethodKind == MethodKind.Constructor &&
                    SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, containingType))
                {
                    foreach (IArgumentOperation argument in invocation.Arguments)
                    {
                        Visit(argument.Value, state, reportReads);
                    }

                    state.UnionWith(captures);
                    return;
                }

                if (reportReads && IsCaptureTarget(operation) && GetMarkedSymbol(operation) is ISymbol read &&
                    captures.Contains(read, SymbolEqualityComparer.Default) && !state.Contains(read))
                {
                    TracepointGenerator.RejectForwarder(operation.Syntax, context, "Initialize the captured tracepoint ID before its first use.");
                }

                if (reportReads && !captures.All(state.Contains) &&
                    (operation is IInstanceReferenceOperation instance && instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance &&
                        !(instance.Parent is IInvocationOperation call && call.TargetMethod.MethodKind == MethodKind.Constructor) ||
                    operation is IFlowAnonymousFunctionOperation ||
                    operation is IInvocationOperation localCall && localCall.TargetMethod.MethodKind == MethodKind.LocalFunction))
                {
                    TracepointGenerator.RejectForwarder(operation.Syntax, context, "Initialize captured tracepoint IDs before calling instance helpers or exposing this instance.");
                }

                foreach (IOperation child in operation.ChildOperations)
                {
                    Visit(child, state, reportReads);
                }
            }
        }

        private static bool IsCaptureTarget(IOperation operation)
        {
            return operation is IFieldReferenceOperation field && field.Instance is IInstanceReferenceOperation ||
                operation is IPropertyReferenceOperation property && property.Instance is IInstanceReferenceOperation;
        }

        private static bool WritesMarkedValue(IOperation target)
        {
            return GetMarkedSymbol(target) != null ||
                target is ITupleOperation tuple && tuple.Elements.Any(WritesMarkedValue);
        }

        private static ISymbol GetMarkedSymbol(IOperation operation)
        {
            ISymbol symbol = operation switch
            {
                IParameterReferenceOperation parameter => parameter.Parameter,
                IFieldReferenceOperation field when !field.Field.IsConst => field.Field,
                IPropertyReferenceOperation property => property.Property,
                _ => null,
            };
            return TracepointGenerator.IsMarked(symbol) ? symbol : null;
        }
    }
}
