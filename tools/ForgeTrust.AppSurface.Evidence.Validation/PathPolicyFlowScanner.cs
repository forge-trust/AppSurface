using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal static partial class PathPolicyRules
{
    /// <summary>
    /// Tracks local path values through each Roslyn control-flow graph and reports findings after state converges.
    /// </summary>
    private sealed class PathPolicyFlowScanner(
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        CancellationToken cancellationToken)
    {
        private const string InterpolationRule = "HandBuiltPath.Interpolation";
        private const string ConcatenationRule = "HandBuiltPath.Concatenation";

        internal void Scan(SyntaxNode root)
        {
            foreach (var graph in CreateRootGraphs(root))
                ScanGraphAndNestedFunctions(graph);
        }

        private IEnumerable<ControlFlowGraph> CreateRootGraphs(SyntaxNode root)
        {
            if (root.DescendantNodes().OfType<GlobalStatementSyntax>().Any())
            {
                var topLevelGraph = ControlFlowGraph.Create(root, model, cancellationToken);
                if (topLevelGraph is not null)
                    yield return topLevelGraph;
            }

            foreach (var declaration in root.DescendantNodes().Where(node =>
                         node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or EqualsValueClauseSyntax
                             or ArrowExpressionClauseSyntax))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (model.GetOperation(declaration, cancellationToken) is not { Parent: null })
                    continue;
                var graph = ControlFlowGraph.Create(declaration, model, cancellationToken);
                if (graph is not null)
                    yield return graph;
            }
        }

        private void ScanGraphAndNestedFunctions(ControlFlowGraph graph)
        {
            ScanGraph(graph);

            foreach (var localFunction in graph.LocalFunctions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nested = graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken);
                ScanGraphAndNestedFunctions(nested);
            }

            foreach (var anonymousFunction in FindAnonymousFunctions(graph))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var nested = graph.GetAnonymousFunctionControlFlowGraph(anonymousFunction, cancellationToken);
                ScanGraphAndNestedFunctions(nested);
            }
        }

        private void ScanGraph(ControlFlowGraph graph)
        {
            var blocks = graph.Blocks;
            var incoming = new Dictionary<FlowPoint, State>();
            var pending = new Queue<FlowPoint>();
            var entry = new FlowPoint(blocks[0].Ordinal);
            Enqueue(entry, new State());

            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var point = pending.Dequeue();
                var block = blocks[point.Ordinal];
                var output = incoming[point].Clone();
                var handlers = ExceptionRoutes(graph.Root, block.EnclosingRegion, point, framework.ExceptionType, null).ToArray();
                var thrownObject = block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Throw
                    && block.BranchValue is { } thrownValue ? Unwrap(thrownValue) as IObjectCreationOperation : null;
                foreach (var operation in block.Operations)
                {
                    PropagateException(operation);
                    Evaluate(operation, output, false);
                }
                if (block.BranchValue is not null)
                {
                    // A standard exception's parameterless constructor has no user-code side effects.
                    if (thrownObject?.Constructor is not { Parameters.Length: 0 } constructor
                        || !SymbolEqualityComparer.Default.Equals(constructor.ContainingAssembly, framework.ExceptionType.ContainingAssembly))
                        PropagateException(block.BranchValue);
                    Evaluate(block.BranchValue, output, false);
                }

                var conditionOnFallThrough = block.ConditionKind == ControlFlowConditionKind.WhenFalse;
                Propagate(block.FallThroughSuccessor, conditionOnFallThrough);
                Propagate(block.ConditionalSuccessor, !conditionOnFallThrough);

                void PropagateException(IOperation operation)
                {
                    if (handlers.Length > 0 && MayThrow(operation))
                        foreach (var handler in handlers)
                            Enqueue(handler, output);
                }

                void Propagate(ControlFlowBranch? branch, bool conditionIsTrue)
                {
                    if (branch is null)
                        return;
                    if (branch.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow)
                    {
                        var exceptionHandlers = thrownObject?.Type is INamedTypeSymbol thrownType
                            ? ExceptionRoutes(graph.Root, block.EnclosingRegion, point, framework.ExceptionType, thrownType)
                            : handlers;
                        foreach (var handler in exceptionHandlers)
                            Enqueue(handler, output);
                        return;
                    }
                    if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling
                        && point.FinallyRegion?.LastBlockOrdinal == block.Ordinal && point.Resume is { } continuation)
                    {
                        Enqueue(continuation, output);
                        return;
                    }
                    if (branch.Destination is not { } destination)
                        return;

                    var state = output.Clone();
                    if (block.BranchValue is { } condition)
                        RefineRelativeLocals(condition, state, conditionIsTrue);
                    Enqueue(ViaFinally(point.MoveTo(destination.Ordinal), branch.FinallyRegions), state);
                }
            }

            // Report from converged states. A later branch or finally continuation can
            // invalidate a relative-path proof found on a provisional visit.
            foreach (var reaching in incoming.GroupBy(item => item.Key.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var block = blocks[reaching.Key];
                using var states = reaching.Select(item => item.Value).GetEnumerator();
                states.MoveNext();
                var state = states.Current.Clone();
                while (states.MoveNext())
                    state.MergeFrom(states.Current);
                foreach (var operation in block.Operations)
                    Evaluate(operation, state, true);
                if (block.BranchValue is not null)
                    Evaluate(block.BranchValue, state, true);
            }

            void Enqueue(FlowPoint point, State state)
            {
                if (point.Ordinal < 0 || !blocks[point.Ordinal].IsReachable)
                    return;
                if (incoming.TryGetValue(point, out var prior))
                {
                    if (prior.MergeFrom(state))
                        pending.Enqueue(point);
                }
                else
                {
                    incoming.Add(point, state.Clone());
                    pending.Enqueue(point);
                }
            }
        }

        private static IEnumerable<FlowPoint> ExceptionRoutes(
            ControlFlowRegion root, ControlFlowRegion enclosing, FlowPoint source,
            INamedTypeSymbol exceptionType, INamedTypeSymbol? thrownType)
        {
            // Roslyn has implicit exception edges. Follow the protected regions
            // outward and apply any intervening finally blocks before a handler.
            var finalizers = new List<ControlFlowRegion>();
            // Lambda and local-function graphs link their root to the containing
            // graph's region. Their basic-block ordinals are independent.
            for (var region = enclosing; region != root && region.EnclosingRegion is { } parent; region = parent)
            {
                if (region.Kind != ControlFlowRegionKind.Try)
                    continue;
                if (parent.Kind == ControlFlowRegionKind.TryAndCatch)
                {
                    foreach (var handler in parent.NestedRegions.Skip(1))
                    {
                        var catchType = handler.ExceptionType;
                        if (thrownType is not null && catchType is not null && !IncludesType(catchType, thrownType))
                            continue;
                        yield return ViaFinally(source.MoveTo(handler.FirstBlockOrdinal), finalizers);
                        if (handler.Kind == ControlFlowRegionKind.Catch
                            && (thrownType is not null || catchType is null || IncludesType(catchType, exceptionType)))
                            yield break;
                    }
                }
                else if (parent.Kind == ControlFlowRegionKind.TryAndFinally)
                {
                    finalizers.Add(parent.NestedRegions[1]);
                }
            }

            if (finalizers.Count > 0)
                yield return ViaFinally(source.MoveTo(-1), finalizers);
        }

        private static bool IncludesType(ITypeSymbol possibleBase, INamedTypeSymbol type)
        {
            for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
                if (SymbolEqualityComparer.Default.Equals(possibleBase, current))
                    return true;
            return false;
        }

        private static FlowPoint ViaFinally(FlowPoint destination, IReadOnlyList<ControlFlowRegion> finalizers)
        {
            for (var index = finalizers.Count - 1; index >= 0; index--)
            {
                var region = finalizers[index];
                destination = new FlowPoint(region.FirstBlockOrdinal, region, destination);
            }

            return destination;
        }

        private bool MayThrow(IOperation operation) => operation switch
        {
            ILiteralOperation or ILocalReferenceOperation or IParameterReferenceOperation
                or IFlowCaptureReferenceOperation or IDefaultValueOperation or ICaughtExceptionOperation => false,
            IExpressionStatementOperation statement => MayThrow(statement.Operation),
            IFlowCaptureOperation capture => MayThrow(capture.Value),
            ISimpleAssignmentOperation assignment when AssignedLocal(assignment.Target) is not null
                => MayThrow(assignment.Value),
            IConversionOperation conversion when conversion.IsImplicit && conversion.OperatorMethod is null && !conversion.IsChecked
                => MayThrow(conversion.Operand),
            _ => true,
        };

        private ILocalSymbol? AssignedLocal(IOperation operation) => Unwrap(operation) switch
        {
            ILocalReferenceOperation local => local.Local,
            // The graph captures a local assignment target when the right side branches.
            IFlowCaptureReferenceOperation capture => model.GetSymbolInfo(capture.Syntax).Symbol as ILocalSymbol,
            _ => null,
        };

        private PathValue Evaluate(
            IOperation operation,
            State state,
            bool report)
        {
            switch (operation)
            {
                case ILocalReferenceOperation local:
                    return state.GetLocal(local.Local);
                case IFlowCaptureReferenceOperation capture:
                    return state.GetCapture(capture.Id);
                case IFlowCaptureOperation capture:
                    {
                        var captured = Evaluate(capture.Value, state, report);
                        state.SetCapture(capture.Id, captured);
                        return captured;
                    }
                case ISimpleAssignmentOperation assignment:
                    {
                        var value = Evaluate(assignment.Value, state, report);
                        if (AssignedLocal(assignment.Target) is { } target)
                            state.SetLocal(target, value);
                        else
                            Evaluate(assignment.Target, state, report);
                        return value;
                    }
                case ICompoundAssignmentOperation assignment when assignment.OperatorKind == BinaryOperatorKind.Add
                    && assignment.OperatorMethod is null && assignment.Type?.SpecialType == SpecialType.System_String
                    && AssignedLocal(assignment.Target) is { } target:
                    {
                        var left = state.GetLocal(target);
                        var right = Evaluate(assignment.Value, state, report);
                        var combined = PathValue.Merge(left, right);
                        var value = ConcatenationValue(assignment.Syntax, combined, state);
                        state.SetLocal(target, value);
                        return value;
                    }
                case IConversionOperation conversion:
                    return Evaluate(conversion.Operand, state, report);
                case IInvocationOperation invocation:
                    return EvaluateInvocation(invocation, state, report);
                case IObjectCreationOperation creation:
                    return EvaluateObjectCreation(creation, state, report);
                case IInterpolatedStringOperation interpolated:
                    return EvaluateInterpolated(interpolated, state, report);
                case IBinaryOperation binary when IsStringConcatenation(binary):
                    return EvaluateConcatenation(binary, state, report);
                default:
                    return EvaluateChildren(operation, state, report);
            }
        }

        private PathValue EvaluateInvocation(
            IInvocationOperation invocation,
            State state,
            bool report)
        {
            if (invocation.Instance is not null)
                Evaluate(invocation.Instance, state, report);

            var values = new Dictionary<IArgumentOperation, PathValue>(ReferenceEqualityComparer.Instance);
            foreach (var argument in invocation.Arguments)
                values[argument] = Evaluate(argument.Value, state, report);

            var method = invocation.TargetMethod;
            if (report && IsTwoArgumentFullPath(method, framework))
            {
                var child = FindArgument(invocation, 0);
                if (values[child].IsRelative)
                    AddFinding(findings, CreateFullPathFinding(invocation, child));
            }

            if (report && framework.IsFileSystemMethod(method))
            {
                foreach (var argument in invocation.Arguments)
                {
                    var parameter = argument.Parameter!;
                    if (!framework.IsPathParameter(method, parameter) || !values[argument].HasOrigins)
                        continue;

                    var binding = BindParameters(method, [parameter]);
                    foreach (var origin in values[argument].Origins)
                    {
                        AddFinding(findings, new(origin.Source, argument.Value.Syntax, origin.Rule, binding,
                            values[argument].IsRelative, origin.Segments));
                    }
                }
            }

            InvalidateOutLocals(invocation.Arguments, state);
            return PathValue.Unknown;
        }

        private PathValue EvaluateObjectCreation(IObjectCreationOperation creation, State state, bool report)
        {
            var value = PathValue.Unknown;
            foreach (var argument in creation.Arguments)
                value = PathValue.Merge(value, Evaluate(argument.Value, state, report));

            InvalidateOutLocals(creation.Arguments, state);
            return creation.Initializer is { } initializer
                ? PathValue.Merge(value, Evaluate(initializer, state, report))
                : value;
        }

        private void InvalidateOutLocals(ImmutableArray<IArgumentOperation> arguments, State state)
        {
            // All arguments can still read the prior local value before the call returns.
            foreach (var argument in arguments)
            {
                if (argument.Parameter?.RefKind == RefKind.Out
                    && AssignedLocal(argument.Value) is { } local)
                    state.SetLocal(local, PathValue.Unknown);
            }
        }

        private PathValue EvaluateInterpolated(
            IInterpolatedStringOperation operation,
            State state,
            bool report)
        {
            var nestedOrigins = new List<PathOrigin>();
            foreach (var part in operation.Parts)
            {
                if (part is IInterpolationOperation interpolation)
                    nestedOrigins.AddRange(Evaluate(interpolation.Expression, state, report).Origins);
            }

            if (operation.Syntax is not InterpolatedStringExpressionSyntax expression
                || !TryParseInterpolated(expression, model, framework, out var shape))
                return new PathValue(false, nestedOrigins);

            var relative = shape.HasRelativePrefix
                && shape.Components.All(component => IsRelativeExpression(component, state));
            var origin = new PathOrigin(operation.Syntax, InterpolationRule, shape.Segments);
            nestedOrigins.Add(origin);
            return new PathValue(relative, nestedOrigins);
        }

        private PathValue EvaluateConcatenation(
            IBinaryOperation operation,
            State state,
            bool report)
        {
            var left = Evaluate(operation.LeftOperand, state, report);
            var right = Evaluate(operation.RightOperand, state, report);
            var combined = PathValue.Merge(left, right);

            return IsMaximalConcatenation(operation.Syntax, model)
                ? ConcatenationValue(operation.Syntax, combined, state)
                : combined;
        }

        private PathValue ConcatenationValue(SyntaxNode syntax, PathValue combined, State state)
        {
            if (!TryParseConcatenation((ExpressionSyntax)syntax, model, framework, out var shape))
                return combined;

            var relative = shape.HasRelativePrefix
                && shape.Components.All(component => IsRelativeExpression(component, state));
            var origin = new PathOrigin(syntax, ConcatenationRule, shape.Segments);
            return new PathValue(relative, combined.Origins.Append(origin));
        }

        private PathValue EvaluateChildren(
            IOperation operation,
            State state,
            bool report)
        {
            var value = operation.ConstantValue is { HasValue: true, Value: string text }
                ? new PathValue(IsRelativePathText(text), [])
                : PathValue.Unknown;

            foreach (var child in operation.ChildOperations)
            {
                if (child is ILocalFunctionOperation or IFlowAnonymousFunctionOperation)
                    continue;
                value = PathValue.Merge(value, Evaluate(child, state, report));
            }
            return value;
        }

        private void RefineRelativeLocals(IOperation condition, State state, bool conditionalTruth)
        {
            condition = Unwrap(condition);
            if (condition is not IInvocationOperation invocation
                || !framework.IsPathMethod(invocation.TargetMethod, "IsPathRooted")
                || conditionalTruth)
                return;

            var argument = invocation.Arguments.Single(item => item.Parameter!.Ordinal == 0);
            if (Unwrap(argument.Value) is ILocalReferenceOperation local)
                state.MarkRelative(local.Local);
        }

        private static IEnumerable<IFlowAnonymousFunctionOperation> FindAnonymousFunctions(ControlFlowGraph graph)
        {
            var pending = new Stack<IOperation>(graph.Blocks.SelectMany(block =>
                block.Operations.Concat(block.BranchValue is null ? [] : [block.BranchValue])));

            while (pending.Count > 0)
            {
                var operation = pending.Pop();
                if (operation is IFlowAnonymousFunctionOperation anonymous)
                {
                    yield return anonymous;
                    continue;
                }

                if (operation is ILocalFunctionOperation)
                    continue;

                foreach (var child in operation.ChildOperations)
                    pending.Push(child);
            }
        }

        private bool IsRelativeExpression(ExpressionSyntax expression, State state)
        {
            expression = StripParentheses(expression);
            if (TryGetStringConstant(expression, model, out var text))
                return IsRelativePathText(text);

            if (model.GetOperation(expression) is ILocalReferenceOperation local)
                return state.GetLocal(local.Local).IsRelative;

            return false;
        }

        private static void AddOrigin(Dictionary<OriginKey, PathOrigin> origins, PathOrigin origin) =>
            origins.TryAdd(new(origin.Source.SyntaxTree, origin.Source.SpanStart, origin.Rule), origin);

        private sealed record FlowPoint(int Ordinal, ControlFlowRegion? FinallyRegion = null, FlowPoint? Resume = null)
        {
            internal FlowPoint MoveTo(int destination)
            {
                if (FinallyRegion is null || destination >= FinallyRegion.FirstBlockOrdinal && destination <= FinallyRegion.LastBlockOrdinal)
                    return this with { Ordinal = destination };
                return Resume!.MoveTo(destination);
            }
        }
        private readonly record struct OriginKey(SyntaxTree Tree, int Start, string Rule);
        private sealed record PathOrigin(SyntaxNode Source, string Rule, IReadOnlyList<string> Segments);

        private sealed class PathValue
        {
            internal static PathValue Unknown { get; } = new(false, []);

            internal PathValue(bool isRelative, IEnumerable<PathOrigin> origins)
            {
                IsRelative = isRelative;
                var unique = new Dictionary<OriginKey, PathOrigin>();
                foreach (var origin in origins)
                    AddOrigin(unique, origin);
                Origins = unique.Values.ToImmutableArray();
            }

            internal bool IsRelative { get; }
            internal ImmutableArray<PathOrigin> Origins { get; }
            internal bool HasOrigins => !Origins.IsDefaultOrEmpty;

            internal PathValue WithRelative() => IsRelative ? this : new PathValue(true, Origins);

            internal static PathValue Merge(PathValue left, PathValue right) =>
                new(left.IsRelative && right.IsRelative, left.Origins.Concat(right.Origins));
        }

        private sealed class State
        {
            private readonly Dictionary<ILocalSymbol, PathValue> _locals = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<CaptureId, PathValue> _captures = [];

            internal PathValue GetLocal(ILocalSymbol local) => _locals.GetValueOrDefault(local, PathValue.Unknown);
            internal PathValue GetCapture(CaptureId capture) => _captures.GetValueOrDefault(capture, PathValue.Unknown);
            internal void SetLocal(ILocalSymbol local, PathValue value) => _locals[local] = value;
            internal void SetCapture(CaptureId capture, PathValue value) => _captures[capture] = value;
            internal void MarkRelative(ILocalSymbol local) => _locals[local] = GetLocal(local).WithRelative();

            internal State Clone()
            {
                var clone = new State();
                foreach (var (local, value) in _locals)
                    clone._locals.Add(local, value);
                foreach (var (capture, value) in _captures)
                    clone._captures.Add(capture, value);
                return clone;
            }

            internal bool MergeFrom(State other)
            {
                var localsChanged = MergeValues(_locals, other._locals);
                var capturesChanged = MergeValues(_captures, other._captures);
                return localsChanged || capturesChanged;
            }

            private static bool MergeValues<TKey>(Dictionary<TKey, PathValue> current, Dictionary<TKey, PathValue> incoming)
                where TKey : notnull
            {
                var changed = false;
                foreach (var key in current.Keys.Concat(incoming.Keys).Distinct(current.Comparer).ToArray())
                {
                    var left = current.GetValueOrDefault(key, PathValue.Unknown);
                    var right = incoming.GetValueOrDefault(key, PathValue.Unknown);
                    var merged = PathValue.Merge(left, right);
                    if (Equivalent(left, merged))
                        continue;

                    current[key] = merged;
                    changed = true;
                }

                return changed;
            }

            private static bool Equivalent(PathValue left, PathValue right) =>
                left.IsRelative == right.IsRelative
                && left.Origins.Select(origin => new OriginKey(origin.Source.SyntaxTree, origin.Source.SpanStart, origin.Rule))
                    .ToHashSet().SetEquals(right.Origins.Select(origin =>
                        new OriginKey(origin.Source.SyntaxTree, origin.Source.SpanStart, origin.Rule)));
        }
    }
}
