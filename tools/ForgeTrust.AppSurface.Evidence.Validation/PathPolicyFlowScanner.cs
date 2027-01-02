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

        /// <summary>Scans each selected graph once, including nested functions and exception routes.</summary>
        /// <param name="roots">Distinct candidate declarations from the direct scan of this semantic model, in any order.</param>
        /// <param name="graphCreated">Optional observer for completed outer graph construction.</param>
        internal void Scan(IReadOnlySet<SyntaxNode> roots, Action<SyntaxNode>? graphCreated)
        {
            foreach (var declaration in roots.OrderBy(node => node.SpanStart))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (declaration is not CompilationUnitSyntax
                    && model.GetOperation(declaration, cancellationToken) is not { Parent: null })
                    continue;
                var graph = ControlFlowGraph.Create(declaration, model, cancellationToken);
                if (graph is null)
                    continue;
                graphCreated?.Invoke(declaration);
                ScanGraphAndNestedFunctions(graph);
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
                var search = point.ExceptionSearch;
                var handlers = search is null
                    ? ExceptionRoutes(graph.Root, block.EnclosingRegion, ExceptionTypes.AssignableTo(framework.ExceptionType),
                        point.Context).ToArray()
                    : ExceptionRoutesAfterFilter(graph.Root, search).ToArray();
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
                        ExceptionTypes? thrownTypes = branch.Semantics switch
                        {
                            ControlFlowBranchSemantics.Rethrow => point.Context.Caught?.Types,
                            _ when thrownObject?.Type is INamedTypeSymbol thrownType => ExceptionTypes.Exact(thrownType),
                            _ => null,
                        };
                        var exceptionHandlers = search is null && thrownTypes is { } types
                            ? ExceptionRoutes(graph.Root, block.EnclosingRegion, types, point.Context)
                            : handlers;
                        foreach (var handler in exceptionHandlers)
                            Enqueue(handler, output);
                        return;
                    }
                    if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling && search is not null)
                    {
                        foreach (var handler in handlers)
                            Enqueue(handler, output);
                        return;
                    }
                    if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling
                        && point.Context.Finally is { } frame && frame.Region.LastBlockOrdinal == block.Ordinal)
                    {
                        Enqueue(frame.Resume, output);
                        return;
                    }
                    if (branch.Destination is not { } destination)
                        return;

                    var state = output.Clone();
                    if (block.BranchValue is { } condition)
                        RefineRelativeLocals(condition, state, conditionIsTrue);

                    if (search is not null && IsWithin(search.CatchRegion, destination.Ordinal))
                    {
                        var catchPoint = EnterCatch(search.CatchRegion, destination.Ordinal, search.MatchedTypes, search.Origin);
                        Enqueue(ViaFinally(catchPoint, search.PendingFinalizers, search.Origin), state);
                        return;
                    }

                    Enqueue(ViaFinally(point.MoveTo(destination.Ordinal), branch.FinallyRegions, point.Context), state);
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
            ControlFlowRegion root,
            ControlFlowRegion enclosing,
            ExceptionTypes exceptionTypes,
            FlowContext origin,
            PendingFinally? pendingFinalizers = null,
            ControlFlowRegion? afterHandler = null)
        {
            // Search catch clauses and filters before running intervening finally blocks.
            // Lambda and local-function graphs link their root to the containing
            // graph's region. Their basic-block ordinals are independent.
            for (var region = enclosing; region != root && region.EnclosingRegion is { } parent; region = parent)
            {
                if (region.Kind != ControlFlowRegionKind.Try)
                    continue;
                if (parent.Kind == ControlFlowRegionKind.TryAndCatch)
                {
                    var candidates = parent.NestedRegions.Skip(1);
                    if (afterHandler is not null && ReferenceEquals(afterHandler.EnclosingRegion, parent))
                    {
                        var handlerIndex = parent.NestedRegions.IndexOf(afterHandler);
                        candidates = parent.NestedRegions.Skip(handlerIndex + 1);
                    }

                    foreach (var handler in candidates)
                    {
                        if (exceptionTypes.MatchCatch(handler.ExceptionType as INamedTypeSymbol) is not { } matched)
                            continue;

                        yield return RouteToHandler(handler, matched, pendingFinalizers, origin);

                        if (matched == exceptionTypes)
                            yield break;

                        // The remaining routes describe exceptions that never entered this clause.
                        exceptionTypes = exceptionTypes.Excluding(matched.UpperBound);
                    }
                }
                else if (parent.Kind == ControlFlowRegionKind.TryAndFinally)
                {
                    pendingFinalizers = new PendingFinally(parent.NestedRegions[1], pendingFinalizers);
                }
            }

            if (pendingFinalizers is not null)
                yield return ViaFinally(FlowPoint.Exit, pendingFinalizers, origin);
        }

        private static IEnumerable<FlowPoint> ExceptionRoutesAfterFilter(
            ControlFlowRegion root,
            ExceptionSearchContext search)
        {
            var tryRegion = search.Handler.EnclosingRegion!.NestedRegions[0];
            return ExceptionRoutes(root, tryRegion, search.MatchedTypes, search.Origin,
                search.PendingFinalizers, search.Handler);
        }

        private static FlowPoint RouteToHandler(
            ControlFlowRegion handler,
            ExceptionTypes matchedTypes,
            PendingFinally? pendingFinalizers,
            FlowContext origin)
        {
            if (handler.Kind == ControlFlowRegionKind.FilterAndHandler)
            {
                var filter = handler.NestedRegions.First(region => region.Kind == ControlFlowRegionKind.Filter);
                var catchRegion = handler.NestedRegions.First(region => region.Kind == ControlFlowRegionKind.Catch);
                var search = new ExceptionSearchContext(handler, catchRegion, matchedTypes, pendingFinalizers, origin);
                return new FlowPoint(filter.FirstBlockOrdinal, origin.At(filter.FirstBlockOrdinal), search);
            }

            var catchPoint = EnterCatch(handler, handler.FirstBlockOrdinal, matchedTypes, origin);
            return ViaFinally(catchPoint, pendingFinalizers, origin);
        }

        private static FlowPoint EnterCatch(ControlFlowRegion region, int ordinal, ExceptionTypes types, FlowContext origin)
        {
            var context = origin.At(ordinal);
            return new(ordinal, context with { Caught = new CatchContext(region, types, context.Caught) });
        }

        private static bool IsWithin(ControlFlowRegion region, int ordinal) =>
            ordinal >= region.FirstBlockOrdinal && ordinal <= region.LastBlockOrdinal;

        private static bool IncludesType(ITypeSymbol possibleBase, INamedTypeSymbol type)
        {
            for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
                if (SymbolEqualityComparer.Default.Equals(possibleBase, current))
                    return true;
            return false;
        }

        private static FlowPoint ViaFinally(
            FlowPoint destination, IReadOnlyList<ControlFlowRegion> finalizers, FlowContext origin)
        {
            for (var index = finalizers.Count - 1; index >= 0; index--)
                destination = EnterFinally(finalizers[index], destination, origin);

            return destination;
        }

        private static FlowPoint ViaFinally(FlowPoint destination, PendingFinally? pending, FlowContext origin)
        {
            for (var step = pending; step is not null; step = step.Inner)
                destination = EnterFinally(step.Region, destination, origin);

            return destination;
        }

        private static FlowPoint EnterFinally(ControlFlowRegion region, FlowPoint continuation, FlowContext origin)
        {
            var ordinal = region.FirstBlockOrdinal;
            var context = origin.At(ordinal);
            return new(ordinal, context with { Finally = new FinallyContext(region, continuation, context.Finally) });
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
            IDeclarationExpressionOperation declaration => AssignedLocal(declaration.Expression),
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
                case IDeconstructionAssignmentOperation assignment:
                    {
                        var writes = new List<(ILocalSymbol Local, PathValue Value)>();
                        EvaluateDeconstruction(assignment.Target, assignment.Value, state, report, writes);
                        foreach (var (local, value) in writes)
                            state.SetLocal(local, value);
                        return PathValue.Unknown;
                    }
                case ICompoundAssignmentOperation assignment when assignment.OperatorKind == BinaryOperatorKind.Add
                    && assignment.OperatorMethod is null && assignment.Type?.SpecialType == SpecialType.System_String
                    && AssignedLocal(assignment.Target) is { } target:
                    {
                        var left = state.GetLocal(target);
                        var right = Evaluate(assignment.Value, state, report);
                        var combined = PathValue.Concatenate(left, right);
                        var value = ConcatenationValue(assignment.Syntax, combined, state);
                        state.SetLocal(target, value);
                        return value;
                    }
                case IConversionOperation { OperatorMethod: null } conversion:
                    return Evaluate(conversion.Operand, state, report);
                case IParenthesizedOperation parenthesized:
                    return Evaluate(parenthesized.Operand, state, report);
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

        private void EvaluateDeconstruction(
            IOperation target,
            IOperation? source,
            State state,
            bool report,
            List<(ILocalSymbol Local, PathValue Value)> writes)
        {
            target = Unwrap(target);
            if (target is IDeclarationExpressionOperation declaration)
                target = declaration.Expression;

            if (target is ITupleOperation tuple)
            {
                if (source is not null && Unwrap(source) is ITupleOperation values
                    && values.Elements.Length == tuple.Elements.Length)
                {
                    for (var index = 0; index < tuple.Elements.Length; index++)
                        EvaluateDeconstruction(tuple.Elements[index], values.Elements[index], state, report, writes);
                }
                else
                {
                    // A user-defined Deconstruct or an opaque tuple can overwrite every target.
                    if (source is not null)
                        Evaluate(source, state, report);
                    foreach (var element in tuple.Elements)
                        EvaluateDeconstruction(element, null, state, report, writes);
                }
                return;
            }

            var value = source is null ? PathValue.Unknown : Evaluate(source, state, report);
            if (AssignedLocal(target) is { } local)
                writes.Add((local, value));
            else
                Evaluate(target, state, report);
        }

        private PathValue EvaluateInvocation(
            IInvocationOperation invocation,
            State state,
            bool report)
        {
            if (invocation.Instance is not null)
                Evaluate(invocation.Instance, state, report);

            var method = invocation.TargetMethod;
            var flowUse = report ? framework.ClassifyFlowUse(method) : FrameworkSymbols.FlowUseKind.None;
            var child = framework.IsPathMethod(method, "GetFullPath")
                && method.ReturnType.SpecialType == SpecialType.System_String
                ? FindArgument(invocation, 0) : null;
            var fullPath = PathValue.Unknown;
            // Evaluate every argument in source order, even for unrelated methods. Only
            // GetFullPath needs a value after the call. Each sink consumes its own value.
            foreach (var argument in invocation.Arguments)
            {
                var value = Evaluate(argument.Value, state, report);
                if (argument == child)
                    fullPath = value;
                if (flowUse != FrameworkSymbols.FlowUseKind.FileSystem || !value.HasOrigins
                    || !framework.IsPathParameter(method, argument.Parameter!))
                    continue;

                var binding = BindParameters(method, [argument.Parameter!]);
                foreach (var origin in value.Origins)
                {
                    AddFinding(findings, new(origin.Source, argument.Value.Syntax, origin.Rule, binding,
                        value.IsRelative, origin.Segments));
                }
            }
            if (flowUse == FrameworkSymbols.FlowUseKind.TwoArgumentGetFullPath && fullPath.IsRelative)
                AddFinding(findings, CreateFullPathFinding(invocation, child!));

            InvalidateWritableArguments(invocation.Arguments, state);
            return fullPath.WithoutProofs();
        }

        private PathValue EvaluateObjectCreation(IObjectCreationOperation creation, State state, bool report)
        {
            foreach (var argument in creation.Arguments)
                Evaluate(argument.Value, state, report);

            InvalidateWritableArguments(creation.Arguments, state);
            if (creation.Initializer is { } initializer)
                Evaluate(initializer, state, report);
            return PathValue.Unknown;
        }

        private void InvalidateWritableArguments(ImmutableArray<IArgumentOperation> arguments, State state)
        {
            // All arguments can still read the prior local value before the call returns.
            foreach (var argument in arguments)
            {
                if (argument.Parameter?.RefKind is RefKind.Out or RefKind.Ref
                    && AssignedLocal(argument.Value) is { } local)
                    state.SetLocal(local, argument.Parameter.RefKind == RefKind.Out
                        ? PathValue.Unknown : state.GetLocal(local).WithoutProofs());
            }
        }

        private PathValue EvaluateInterpolated(
            IInterpolatedStringOperation operation,
            State state,
            bool report)
        {
            var nestedOrigins = new List<PathOrigin>();
            foreach (var interpolation in operation.Parts.OfType<IInterpolationOperation>())
                nestedOrigins.AddRange(Evaluate(interpolation.Expression, state, report).Origins);

            if (operation.Syntax is not InterpolatedStringExpressionSyntax expression
                || !TryParseInterpolated(expression, model, framework, out var shape))
                return new PathValue(false, nestedOrigins);

            return CreateHandBuiltValue(operation.Syntax, InterpolationRule, shape, state, nestedOrigins);
        }

        private PathValue EvaluateConcatenation(
            IBinaryOperation operation,
            State state,
            bool report)
        {
            var left = Evaluate(operation.LeftOperand, state, report);
            var right = Evaluate(operation.RightOperand, state, report);
            var combined = PathValue.Concatenate(left, right);

            return IsMaximalConcatenation(operation.Syntax, model)
                ? ConcatenationValue(operation.Syntax, combined, state)
                : combined;
        }

        private PathValue ConcatenationValue(SyntaxNode syntax, PathValue combined, State state)
        {
            if (!TryParseConcatenation((ExpressionSyntax)syntax, model, framework, out var shape))
                return combined;

            return CreateHandBuiltValue(syntax, ConcatenationRule, shape, state, combined.Origins);
        }

        private PathValue CreateHandBuiltValue(SyntaxNode syntax, string rule, HandBuiltShape shape, State state,
            IEnumerable<PathOrigin> nestedOrigins)
        {
            var relative = shape.HasRelativePrefix
                && shape.Components.All(component => ReadStringProof(component, state).IsRelative);
            var mayExposeRoot = relative && shape.PrefixRequiringNonEmpty is { } prefix
                && !ReadStringProof(prefix, state).IsNonEmpty;
            var origin = new PathOrigin(syntax, rule, mayExposeRoot ? [] : shape.Segments);
            // A recognized shape contains a separator, even if every operand is empty.
            return new PathValue(relative && !mayExposeRoot, nestedOrigins.Append(origin), isNonEmpty: true);
        }

        private PathValue EvaluateChildren(
            IOperation operation,
            State state,
            bool report)
        {
            foreach (var child in operation.ChildOperations)
            {
                if (child is ILocalFunctionOperation or IFlowAnonymousFunctionOperation)
                    continue;
                Evaluate(child, state, report);
            }
            return operation.ConstantValue is { HasValue: true, Value: string text }
                ? new PathValue(IsRelativePathText(text), [], isNonEmpty: text.Length > 0)
                : PathValue.Unknown;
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

        private (bool IsRelative, bool IsNonEmpty) ReadStringProof(ExpressionSyntax expression, State state)
        {
            expression = StripParentheses(expression);
            if (TryGetStringConstant(expression, model, out var text))
                return (IsRelativePathText(text), text.Length > 0);

            if (model.GetOperation(expression) is not ILocalReferenceOperation local)
                return default;

            var value = state.GetLocal(local.Local);
            return (value.IsRelative, value.IsNonEmpty);
        }

        private readonly record struct ExceptionTypes(
            INamedTypeSymbol UpperBound, bool IsExact, ExcludedExceptionType? Exclusions = null)
        {
            internal static ExceptionTypes Exact(INamedTypeSymbol type) => new(type, IsExact: true);
            internal static ExceptionTypes AssignableTo(INamedTypeSymbol type) => new(type, IsExact: false);

            internal ExceptionTypes? MatchCatch(INamedTypeSymbol? catchType)
            {
                if (catchType is null || IncludesType(catchType, UpperBound))
                    return this;

                if (IsExact || !IncludesType(UpperBound, catchType))
                    return null;

                for (var exclusion = Exclusions; exclusion is not null; exclusion = exclusion.Previous)
                    if (IncludesType(exclusion.Type, catchType))
                        return null;

                return this with { UpperBound = catchType };
            }

            internal ExceptionTypes Excluding(INamedTypeSymbol type) =>
                this with { Exclusions = new ExcludedExceptionType(type, Exclusions) };
        }

        // Structural equality lets the worklist merge equivalent filter continuations.
        private sealed record ExcludedExceptionType(INamedTypeSymbol Type, ExcludedExceptionType? Previous);

        private sealed record ExceptionSearchContext(
            ControlFlowRegion Handler,
            ControlFlowRegion CatchRegion,
            ExceptionTypes MatchedTypes,
            PendingFinally? PendingFinalizers,
            FlowContext Origin);

        private readonly record struct FlowContext(FinallyContext? Finally, CatchContext? Caught)
        {
            internal FlowContext At(int ordinal) => new(Finally?.At(ordinal), Caught?.At(ordinal));
        }

        // An interrupted unwind discards its resume target but can return to a still-active enclosing finally.
        private sealed record FinallyContext
        {
            private readonly int _hashCode;
            private FinallyContext? Outer { get; }

            internal FinallyContext(ControlFlowRegion region, FlowPoint resume, FinallyContext? outer)
            {
                Region = region;
                Resume = resume;
                Outer = outer;
                // Resume and Outer can share the same enclosing frames.
                _hashCode = HashCode.Combine(region, resume, outer);
            }

            internal ControlFlowRegion Region { get; }
            internal FlowPoint Resume { get; }

            public bool Equals(FinallyContext? other) =>
                ReferenceEquals(this, other) || other is not null
                    && ReferenceEquals(Region, other.Region) && Resume == other.Resume && Outer == other.Outer;

            public override int GetHashCode() => _hashCode;

            internal FinallyContext? At(int ordinal)
            {
                for (FinallyContext? context = this; context is not null; context = context.Outer)
                    if (IsWithin(context.Region, ordinal))
                        return context;
                return null;
            }
        }

        private sealed record CatchContext(ControlFlowRegion Region, ExceptionTypes Types, CatchContext? Outer)
        {
            internal CatchContext? At(int ordinal)
            {
                for (CatchContext? context = this; context is not null; context = context.Outer)
                    if (IsWithin(context.Region, ordinal))
                        return context;
                return null;
            }
        }

        // Exception search discovers regions from inner to outer. Folding this chain
        // around the destination runs the innermost region first. Record equality
        // keeps equivalent filter continuations at the same worklist point.
        private sealed record PendingFinally(ControlFlowRegion Region, PendingFinally? Inner);

        private sealed record FlowPoint(
            int Ordinal,
            FlowContext Context = default,
            ExceptionSearchContext? ExceptionSearch = null)
        {
            internal static FlowPoint Exit { get; } = new(-1);

            internal FlowPoint MoveTo(int destination) =>
                this with { Ordinal = destination, Context = Context.At(destination) };
        }

        private readonly record struct OriginKey(SyntaxTree Tree, int Start, string Rule);
        private sealed record PathOrigin(SyntaxNode Source, string Rule, IReadOnlyList<string> Segments)
        {
            /// <summary>Identifies the same source occurrence independently of its inferred replacement segments.</summary>
            internal OriginKey Key => new(Source.SyntaxTree, Source.SpanStart, Rule);
        }

        private sealed class PathValue
        {
            internal static PathValue Unknown { get; } = new(false, []);

            internal PathValue(bool isRelative, IEnumerable<PathOrigin> origins, bool isNonEmpty = false)
            {
                IsRelative = isRelative;
                IsNonEmpty = isNonEmpty;
                if (origins.TryGetNonEnumeratedCount(out var count) && count == 0)
                {
                    Origins = [];
                    return;
                }
                var unique = new Dictionary<OriginKey, PathOrigin>();
                foreach (var origin in origins)
                    unique.TryAdd(origin.Key, origin);
                Origins = unique.Values.ToImmutableArray();
            }

            internal bool IsRelative { get; }
            internal bool IsNonEmpty { get; }
            internal ImmutableArray<PathOrigin> Origins { get; }
            internal bool HasOrigins => !Origins.IsDefaultOrEmpty;

            /// <summary>True when omitting the value from a flow state preserves all facts and origins.</summary>
            internal bool IsUnknown => !HasOrigins && !IsRelative && !IsNonEmpty;

            internal PathValue WithRelative() => IsRelative ? this : new PathValue(true, Origins, IsNonEmpty);
            internal PathValue WithoutProofs() => !HasOrigins ? Unknown
                : IsRelative || IsNonEmpty ? new PathValue(false, Origins) : this;

            internal static PathValue Merge(PathValue left, PathValue right)
            {
                if (ReferenceEquals(left, right))
                    return left;
                if (right.IsUnknown)
                    return left.WithoutProofs();
                return new(left.IsRelative && right.IsRelative, left.Origins.Concat(right.Origins), left.IsNonEmpty && right.IsNonEmpty);
            }

            internal static PathValue Concatenate(PathValue left, PathValue right) =>
                new(left.IsRelative && right.IsRelative, left.Origins.Concat(right.Origins), left.IsNonEmpty || right.IsNonEmpty);

            /// <summary>Tests whether two values have the same path proofs and source origins.</summary>
            internal bool HasSameFactsAndOrigins(PathValue other) =>
                ReferenceEquals(this, other) || IsRelative == other.IsRelative
                && IsNonEmpty == other.IsNonEmpty
                && Origins.Length == other.Origins.Length
                && (!HasOrigins || Origins.Select(origin => origin.Key).ToHashSet().SetEquals(other.Origins.Select(origin => origin.Key)));
        }

        private sealed class State
        {
            private readonly Dictionary<ILocalSymbol, PathValue> _locals = new(SymbolEqualityComparer.Default);
            private readonly Dictionary<CaptureId, PathValue> _captures = [];

            internal PathValue GetLocal(ILocalSymbol local) => _locals.GetValueOrDefault(local, PathValue.Unknown);
            internal PathValue GetCapture(CaptureId capture) => _captures.GetValueOrDefault(capture, PathValue.Unknown);
            internal void SetLocal(ILocalSymbol local, PathValue value) => Store(_locals, local, value);
            internal void SetCapture(CaptureId capture, PathValue value) => Store(_captures, capture, value);
            internal void MarkRelative(ILocalSymbol local) => _locals[local] = GetLocal(local).WithRelative();

            // An absent key already means unknown. Remove overwritten values so unrelated
            // locals and temporaries do not travel through every clone and branch join.
            private static void Store<TKey>(Dictionary<TKey, PathValue> values, TKey key, PathValue value)
                where TKey : notnull
            {
                if (value.IsUnknown)
                    values.Remove(key);
                else
                    values[key] = value;
            }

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
                    if (left.HasSameFactsAndOrigins(merged))
                        continue;

                    Store(current, key, merged);
                    changed = true;
                }

                return changed;
            }
        }
    }
}
