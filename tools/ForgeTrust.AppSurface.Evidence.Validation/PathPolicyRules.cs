using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>
/// Describes one bound path-policy occurrence and its optional filesystem consumer.
/// </summary>
/// <param name="Source">The path construction or normalization syntax reported by the rule.</param>
/// <param name="Sink">The filesystem path argument that consumes a hand-built path, when present.</param>
/// <param name="Rule">The stable rule identifier used by diagnostics and exception categories.</param>
/// <param name="Binding">The resolved method and the parameter identities relevant to the occurrence.</param>
/// <param name="RelativeFixture">Whether the complete value is proven relative in fixture source.</param>
/// <param name="Segments">The ordered root and child expressions when they can be recovered.</param>
internal readonly record struct PathPolicyFinding(
    SyntaxNode Source,
    SyntaxNode? Sink,
    string Rule,
    string Binding,
    bool RelativeFixture,
    IReadOnlyList<string>? Segments = null);

/// <summary>
/// Finds bound path constructions and same-body hand-built paths that reach filesystem path parameters.
/// </summary>
internal static class PathPolicyRules
{
    private const string CombineRule = "Path.Combine";
    private const string JoinRule = "Path.Join";
    private const string FullPathRule = "Path.GetFullPath";
    private const string InterpolationRule = "HandBuiltPath.Interpolation";
    private const string ConcatenationRule = "HandBuiltPath.Concatenation";

    private static readonly SymbolDisplayFormat BindingFormat = SymbolDisplayFormat.CSharpErrorMessageFormat;

    /// <summary>
    /// Scans one semantic model for framework path constructions and hand-built values consumed by framework I/O APIs.
    /// </summary>
    /// <param name="model">The semantic model that binds the source being analyzed.</param>
    /// <param name="cancellationToken">Cancellation requested by the caller.</param>
    /// <returns>Stable, de-duplicated findings in source order.</returns>
    internal static IReadOnlyList<PathPolicyFinding> Scan(SemanticModel model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        cancellationToken.ThrowIfCancellationRequested();

        var root = model.SyntaxTree.GetRoot(cancellationToken);
        var framework = FrameworkSymbols.Create(model.Compilation);
        var findings = new Dictionary<FindingKey, PathPolicyFinding>();

        ScanDirectPathCalls(root, model, framework, findings, cancellationToken);

        foreach (var graph in CreateRootGraphs(root, model, cancellationToken))
        {
            ScanGraphAndNestedFunctions(graph, model, framework, findings, cancellationToken);
        }

        return findings.Values
            .OrderBy(finding => finding.Source.SpanStart)
            .ThenBy(finding => finding.Sink?.SpanStart ?? -1)
            .ThenBy(finding => finding.Rule, StringComparer.Ordinal)
            .ToArray();
    }

    private static IEnumerable<ControlFlowGraph> CreateRootGraphs(
        SyntaxNode root,
        SemanticModel model,
        CancellationToken cancellationToken)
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

    private static void ScanDirectPathCalls(
        SyntaxNode root,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        CancellationToken cancellationToken)
    {
        foreach (var syntax in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (model.GetOperation(syntax, cancellationToken) is not IInvocationOperation invocation)
            {
                var candidates = model.GetSymbolInfo(syntax, cancellationToken).CandidateSymbols;
                if (candidates.OfType<IMethodSymbol>().Any(framework.IsPolicyMethod)
                    || syntax.Expression is MemberAccessExpressionSyntax access
                    && model.GetSymbolInfo(access.Expression, cancellationToken).Symbol is INamedTypeSymbol owner
                    && framework.IsPolicyMember(owner, access.Name.Identifier.ValueText))
                {
                    var line = syntax.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    throw new InvalidOperationException($"Could not bind a filesystem path candidate at line {line}.");
                }
                continue;
            }

            var method = invocation.TargetMethod;
            if (framework.IsPathMethod(method, "Combine") || framework.IsPathMethod(method, "Join"))
            {
                var rule = method.Name == "Combine" ? CombineRule : JoinRule;
                var segments = GetArgumentSegments(invocation);
                var relativeFixture = IsFixtureSource(model) && segments.Count > 0
                    && invocation.Arguments.SelectMany(GetArgumentExpressions)
                        .All(expression => IsStaticallyRelative(expression, model));
                AddFinding(findings, new(syntax, null, rule, BindArguments(method, invocation.Arguments),
                    relativeFixture, segments));
                continue;
            }

            if (!framework.IsPathMethod(method, "GetFullPath") || method.Parameters.Length != 2)
                continue;

            var child = FindArgument(invocation, 0);
            var basePath = FindArgument(invocation, 1);
            if (!IsStaticallyRelative(child.Value.Syntax, model))
                continue;

            AddFinding(findings, new(syntax, null, FullPathRule,
                BindParameters(method, [child.Parameter, basePath.Parameter]), false,
                [basePath.Value.Syntax.ToString(), child.Value.Syntax.ToString()]));
        }
    }

    private static void ScanGraphAndNestedFunctions(
        ControlFlowGraph graph,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        CancellationToken cancellationToken)
    {
        ScanGraph(graph, model, framework, findings, cancellationToken);

        foreach (var localFunction in graph.LocalFunctions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nested = graph.GetLocalFunctionControlFlowGraph(localFunction, cancellationToken);
            ScanGraphAndNestedFunctions(nested, model, framework, findings, cancellationToken);
        }

        foreach (var anonymousFunction in FindAnonymousFunctions(graph))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var nested = graph.GetAnonymousFunctionControlFlowGraph(anonymousFunction, cancellationToken);
            ScanGraphAndNestedFunctions(nested, model, framework, findings, cancellationToken);
        }
    }

    private static void ScanGraph(
        ControlFlowGraph graph,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        CancellationToken cancellationToken)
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
                Evaluate(operation, output, model, framework, findings, false);
            }
            if (block.BranchValue is not null)
            {
                // A standard exception's parameterless constructor has no user-code side effects.
                if (thrownObject?.Constructor is not { Parameters.Length: 0 } constructor
                    || !SymbolEqualityComparer.Default.Equals(constructor.ContainingAssembly, framework.ExceptionType.ContainingAssembly))
                    PropagateException(block.BranchValue);
                Evaluate(block.BranchValue, output, model, framework, findings, false);
            }

            var conditionOnFallThrough = block.ConditionKind == ControlFlowConditionKind.WhenFalse;
            Propagate(block.FallThroughSuccessor, conditionOnFallThrough);
            Propagate(block.ConditionalSuccessor, !conditionOnFallThrough);

            void PropagateException(IOperation operation)
            {
                if (handlers.Length > 0 && MayThrow(operation, model))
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
                    RefineRelativeLocals(condition, state, conditionIsTrue, framework);
                Enqueue(ViaFinally(point.MoveTo(destination.Ordinal), branch.FinallyRegions), state);
            }
        }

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
                Evaluate(operation, state, model, framework, findings, true);
            if (block.BranchValue is not null)
                Evaluate(block.BranchValue, state, model, framework, findings, true);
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

    private static bool MayThrow(IOperation operation, SemanticModel model) => operation switch
    {
        ILiteralOperation or ILocalReferenceOperation or IParameterReferenceOperation
            or IFlowCaptureReferenceOperation or IDefaultValueOperation or ICaughtExceptionOperation => false,
        IExpressionStatementOperation statement => MayThrow(statement.Operation, model),
        IFlowCaptureOperation capture => MayThrow(capture.Value, model),
        ISimpleAssignmentOperation assignment when AssignedLocal(assignment.Target, model) is not null
            => MayThrow(assignment.Value, model),
        IConversionOperation conversion when conversion.IsImplicit && conversion.OperatorMethod is null && !conversion.IsChecked
            => MayThrow(conversion.Operand, model),
        _ => true,
    };

    private static ILocalSymbol? AssignedLocal(IOperation operation, SemanticModel model) => Unwrap(operation) switch
    {
        ILocalReferenceOperation local => local.Local,
        // The graph captures a local assignment target when the right side branches.
        IFlowCaptureReferenceOperation capture => model.GetSymbolInfo(capture.Syntax).Symbol as ILocalSymbol,
        _ => null,
    };

    private static PathValue Evaluate(
        IOperation operation,
        State state,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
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
                    var captured = Evaluate(capture.Value, state, model, framework, findings, report);
                    state.SetCapture(capture.Id, captured);
                    return captured;
                }
            case ISimpleAssignmentOperation assignment:
                {
                    var value = Evaluate(assignment.Value, state, model, framework, findings, report);
                    if (AssignedLocal(assignment.Target, model) is { } target)
                        state.SetLocal(target, value);
                    else
                        Evaluate(assignment.Target, state, model, framework, findings, report);
                    return value;
                }
            case ICompoundAssignmentOperation assignment when assignment.OperatorKind == BinaryOperatorKind.Add
                && assignment.OperatorMethod is null && assignment.Type?.SpecialType == SpecialType.System_String
                && AssignedLocal(assignment.Target, model) is { } target:
                {
                    var left = state.GetLocal(target);
                    var right = Evaluate(assignment.Value, state, model, framework, findings, report);
                    var combined = PathValue.Merge(left, right);
                    var value = ConcatenationValue(assignment.Syntax, combined, state, model, framework);
                    state.SetLocal(target, value);
                    return value;
                }
            case IConversionOperation conversion:
                return Evaluate(conversion.Operand, state, model, framework, findings, report);
            case IInvocationOperation invocation:
                return EvaluateInvocation(invocation, state, model, framework, findings, report);
            case IInterpolatedStringOperation interpolated:
                return EvaluateInterpolated(interpolated, state, model, framework, findings, report);
            case IBinaryOperation binary when IsStringConcatenation(binary):
                return EvaluateConcatenation(binary, state, model, framework, findings, report);
            default:
                return EvaluateChildren(operation, state, model, framework, findings, report);
        }
    }

    private static PathValue EvaluateInvocation(
        IInvocationOperation invocation,
        State state,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        bool report)
    {
        if (invocation.Instance is not null)
            Evaluate(invocation.Instance, state, model, framework, findings, report);

        var values = new Dictionary<IArgumentOperation, PathValue>(ReferenceEqualityComparer.Instance);
        foreach (var argument in invocation.Arguments)
            values[argument] = Evaluate(argument.Value, state, model, framework, findings, report);

        var method = invocation.TargetMethod;
        if (report && framework.IsPathMethod(method, "GetFullPath") && method.Parameters.Length == 2)
        {
            var child = FindArgument(invocation, 0);
            var basePath = FindArgument(invocation, 1);
            if (values[child.Argument].IsRelative)
            {
                AddFinding(findings, new(invocation.Syntax, null, FullPathRule,
                    BindParameters(method, [child.Parameter, basePath.Parameter]), false,
                    [basePath.Value.Syntax.ToString(), child.Value.Syntax.ToString()]));
            }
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
                        IsFixtureSource(model) && values[argument].IsRelative, origin.Segments));
                }
            }
        }

        return PathValue.Unknown;
    }

    private static PathValue EvaluateInterpolated(
        IInterpolatedStringOperation operation,
        State state,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        bool report)
    {
        var nestedOrigins = new List<PathOrigin>();
        foreach (var part in operation.Parts)
        {
            if (part is IInterpolationOperation interpolation)
                nestedOrigins.AddRange(Evaluate(interpolation.Expression, state, model, framework, findings, report).Origins);
        }

        if (operation.Syntax is not InterpolatedStringExpressionSyntax expression
            || !TryParseInterpolated(expression, model, framework, out var shape))
            return new PathValue(false, nestedOrigins);

        var relative = shape.HasRelativePrefix
            && shape.Components.All(component => IsRelativeExpression(component, state, model));
        var origin = new PathOrigin(operation.Syntax, InterpolationRule, shape.Segments);
        nestedOrigins.Add(origin);
        return new PathValue(relative, nestedOrigins);
    }

    private static PathValue EvaluateConcatenation(
        IBinaryOperation operation,
        State state,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        bool report)
    {
        var left = Evaluate(operation.LeftOperand, state, model, framework, findings, report);
        var right = Evaluate(operation.RightOperand, state, model, framework, findings, report);
        var combined = PathValue.Merge(left, right);

        return IsMaximalConcatenation(operation.Syntax, model)
            ? ConcatenationValue(operation.Syntax, combined, state, model, framework)
            : combined;
    }

    private static PathValue ConcatenationValue(
        SyntaxNode syntax, PathValue combined, State state, SemanticModel model, FrameworkSymbols framework)
    {
        if (!TryParseConcatenation((ExpressionSyntax)syntax, model, framework, out var shape))
            return combined;

        var relative = shape.HasRelativePrefix
            && shape.Components.All(component => IsRelativeExpression(component, state, model));
        var origin = new PathOrigin(syntax, ConcatenationRule, shape.Segments);
        return new PathValue(relative, combined.Origins.Append(origin));
    }

    private static PathValue EvaluateChildren(
        IOperation operation,
        State state,
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        bool report)
    {
        var value = operation.ConstantValue is { HasValue: true, Value: string text }
            ? new PathValue(IsRelativePathText(text), [])
            : PathValue.Unknown;

        foreach (var child in operation.ChildOperations)
        {
            if (child is ILocalFunctionOperation or IFlowAnonymousFunctionOperation)
                continue;
            value = PathValue.Merge(value, Evaluate(child, state, model, framework, findings, report));
        }
        return value;
    }

    private static void RefineRelativeLocals(
        IOperation condition,
        State state,
        bool conditionalTruth,
        FrameworkSymbols framework)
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

    private static bool TryParseInterpolated(
        InterpolatedStringExpressionSyntax expression,
        SemanticModel model,
        FrameworkSymbols framework,
        out HandBuiltShape shape)
    {
        var components = new List<ExpressionSyntax>();
        var segments = new List<string>();
        var hasSeparator = false;
        var pendingContent = false;
        AddInterpolationParts(expression, model, framework, components, segments, ref hasSeparator, ref pendingContent);

        var relativePrefix = expression.Contents.FirstOrDefault() switch
        {
            InterpolatedStringTextSyntax text => IsRelativePathText(text.TextToken.ValueText),
            InterpolationSyntax interpolation => !IsSeparatorExpression(interpolation.Expression, model, framework),
            _ => false,
        };
        shape = new(components, segments, relativePrefix);
        return hasSeparator && segments.Count >= 2;
    }

    private static void AddInterpolationParts(
        InterpolatedStringExpressionSyntax expression, SemanticModel model, FrameworkSymbols framework,
        List<ExpressionSyntax> components, List<string> segments, ref bool hasSeparator, ref bool pendingContent)
    {
        foreach (var content in expression.Contents)
        {
            if (content is InterpolatedStringTextSyntax text)
            {
                AddLiteralComponents(text.TextToken.ValueText, segments, ref hasSeparator, ref pendingContent);
                continue;
            }

            var interpolation = (InterpolationSyntax)content;

            if (IsSeparatorExpression(interpolation.Expression, model, framework))
            {
                hasSeparator |= pendingContent;
                pendingContent = false;
                continue;
            }

            components.Add(interpolation.Expression);
            segments.Add(interpolation.Expression.ToString());
            pendingContent = true;
        }
    }

    private static bool TryParseConcatenation(
        ExpressionSyntax expression,
        SemanticModel model,
        FrameworkSymbols framework,
        out HandBuiltShape shape)
    {
        var operands = new List<ExpressionSyntax>();
        if (expression is AssignmentExpressionSyntax assignment)
        {
            operands.Add(StripParentheses(assignment.Left));
            FlattenConcatenation(assignment.Right, model, operands);
        }
        else
        {
            FlattenConcatenation(expression, model, operands);
        }

        var components = new List<ExpressionSyntax>();
        var segments = new List<string>();
        var hasSeparator = false;
        var pendingContent = false;

        foreach (var operand in operands)
        {
            if (expression is AssignmentExpressionSyntax && operand is InterpolatedStringExpressionSyntax interpolation)
            {
                AddInterpolationParts(interpolation, model, framework, components, segments, ref hasSeparator, ref pendingContent);
            }
            else if (TryGetStringConstant(operand, model, out var text))
            {
                AddLiteralComponents(text, segments, ref hasSeparator, ref pendingContent);
            }
            else if (TryGetCharacterConstant(operand, model, out var character))
            {
                if (IsSeparatorCharacter(character))
                {
                    hasSeparator |= pendingContent;
                    pendingContent = false;
                }
                else
                {
                    components.Add(operand);
                    segments.Add(operand.ToString());
                    pendingContent = true;
                }
            }
            else if (IsSeparatorExpression(operand, model, framework))
            {
                hasSeparator |= pendingContent;
                pendingContent = false;
            }
            else
            {
                components.Add(operand);
                segments.Add(operand.ToString());
                pendingContent = true;
            }
        }

        var first = operands[0];
        var relativePrefix = TryGetStringConstant(first, model, out var prefix)
            ? IsRelativePathText(prefix)
            : !IsSeparatorExpression(first, model, framework)
                && (!TryGetCharacterConstant(first, model, out var prefixCharacter) || !IsSeparatorCharacter(prefixCharacter));
        shape = new(components, segments, relativePrefix);
        return hasSeparator && segments.Count >= 2;
    }

    private static void AddLiteralComponents(
        string text,
        List<string> segments,
        ref bool hasSeparator,
        ref bool pendingContent)
    {
        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (!IsSeparatorCharacter(text[index]))
                continue;

            AddLiteralPart(text[start..index], segments, ref pendingContent);
            hasSeparator |= pendingContent;
            pendingContent = false;
            start = index + 1;
        }

        AddLiteralPart(text[start..], segments, ref pendingContent);
    }

    private static void AddLiteralPart(
        string part,
        List<string> segments,
        ref bool pendingContent)
    {
        if (part.Length == 0)
            return;

        segments.Add(part);
        pendingContent = true;
    }

    private static void FlattenConcatenation(ExpressionSyntax expression, SemanticModel model, List<ExpressionSyntax> operands)
    {
        expression = StripParentheses(expression);
        if (expression is BinaryExpressionSyntax binary && IsStringConcatenationSyntax(binary, model))
        {
            FlattenConcatenation(binary.Left, model, operands);
            FlattenConcatenation(binary.Right, model, operands);
        }
        else
        {
            operands.Add(expression);
        }
    }

    private static bool IsMaximalConcatenation(SyntaxNode syntax, SemanticModel model)
    {
        var current = syntax;
        while (current.Parent is ParenthesizedExpressionSyntax parenthesized)
            current = parenthesized;

        return current.Parent is not BinaryExpressionSyntax parent
            || !IsStringConcatenationSyntax(parent, model);
    }

    private static bool IsStringConcatenation(IBinaryOperation operation) =>
        operation.OperatorKind == BinaryOperatorKind.Add
        && operation.OperatorMethod is null
        && operation.Type?.SpecialType == SpecialType.System_String;

    private static bool IsStringConcatenationSyntax(ExpressionSyntax expression, SemanticModel model)
    {
        expression = StripParentheses(expression);
        return expression is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AddExpression } binary
            && model.GetOperation(binary) is IBinaryOperation operation
            && IsStringConcatenation(operation);
    }

    private static bool IsSeparatorExpression(
        ExpressionSyntax expression,
        SemanticModel model,
        FrameworkSymbols framework)
    {
        expression = StripParentheses(expression);
        var symbol = model.GetSymbolInfo(expression).Symbol;
        return symbol is IFieldSymbol field
            && framework.IsPathType(field.ContainingType)
            && field.Name is "DirectorySeparatorChar" or "AltDirectorySeparatorChar";
    }

    private static bool TryGetStringConstant(ExpressionSyntax expression, SemanticModel model, out string value)
    {
        var constant = model.GetConstantValue(expression);
        if (constant is { HasValue: true, Value: string text })
        {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool TryGetCharacterConstant(ExpressionSyntax expression, SemanticModel model, out char value)
    {
        var constant = model.GetConstantValue(expression);
        if (constant is { HasValue: true, Value: char character })
        {
            value = character;
            return true;
        }

        value = default;
        return false;
    }

    private static bool IsRelativeExpression(ExpressionSyntax expression, State state, SemanticModel model)
    {
        expression = StripParentheses(expression);
        if (TryGetStringConstant(expression, model, out var text))
            return IsRelativePathText(text);

        if (model.GetOperation(expression) is ILocalReferenceOperation local)
            return state.GetLocal(local.Local).IsRelative;

        return false;
    }

    private static bool IsStaticallyRelative(SyntaxNode expression, SemanticModel model) =>
        expression is ExpressionSyntax syntax
        && TryGetStringConstant(syntax, model, out var text)
        && IsRelativePathText(text);

    private static bool IsRelativePathText(string text)
    {
        if (text.Length == 0 || IsSeparatorCharacter(text[0]))
            return text.Length == 0;

        return !(text.Length >= 2 && char.IsLetter(text[0]) && text[1] == ':');
    }

    private static bool IsSeparatorCharacter(char character) => character is '/' or '\\';

    private static bool IsFixtureSource(SemanticModel model)
    {
        var path = model.SyntaxTree.FilePath.Replace('\\', '/');
        if (path.Contains("/tests/", StringComparison.OrdinalIgnoreCase)
            || path.Contains(".Tests/", StringComparison.OrdinalIgnoreCase))
            return true;

        var assemblyName = model.Compilation.AssemblyName ?? string.Empty;
        return assemblyName.Contains(".Tests", StringComparison.OrdinalIgnoreCase)
            || model.Compilation.ReferencedAssemblyNames.Any(reference =>
                reference.Name.Contains("xunit", StringComparison.OrdinalIgnoreCase)
                || reference.Name.Contains("nunit", StringComparison.OrdinalIgnoreCase)
                || reference.Name.Contains("mstest", StringComparison.OrdinalIgnoreCase));
    }

    private static IReadOnlyList<string> GetArgumentSegments(IInvocationOperation invocation)
    {
        var segments = new List<string>();
        foreach (var argument in invocation.Arguments.OrderBy(item => item.Parameter!.Ordinal))
            segments.AddRange(GetArgumentExpressions(argument).Select(expression => expression.ToString()));
        return segments;
    }

    private static IEnumerable<ExpressionSyntax> GetArgumentExpressions(IArgumentOperation argument)
    {
        var value = Unwrap(argument.Value);
        if (value is IArrayCreationOperation { Initializer: { } initializer })
        {
            foreach (var item in initializer.ElementValues)
                yield return (ExpressionSyntax)item.Syntax;
            yield break;
        }

        if (value is ICollectionExpressionOperation collection)
        {
            if (collection.Elements.Any(element => element is ISpreadOperation))
            {
                yield return (ExpressionSyntax)collection.Syntax;
                yield break;
            }

            foreach (var item in collection.Elements)
                yield return (ExpressionSyntax)item.Syntax;
            yield break;
        }

        yield return (ExpressionSyntax)argument.Value.Syntax;
    }

    private static (IArgumentOperation Argument, IParameterSymbol Parameter, IOperation Value) FindArgument(
        IInvocationOperation invocation,
        int ordinal)
    {
        var argument = invocation.Arguments.Single(item => item.Parameter!.Ordinal == ordinal);
        return (argument, argument.Parameter!, argument.Value);
    }

    private static string BindArguments(IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments) =>
        BindParameters(method, arguments.Select(argument => argument.Parameter!)
            .Distinct<IParameterSymbol>(SymbolEqualityComparer.Default).ToArray());

    private static string BindParameters(IMethodSymbol method, IReadOnlyCollection<IParameterSymbol> parameters) =>
        method.ToDisplayString(BindingFormat) + " | " + string.Join(", ", parameters.OrderBy(parameter => parameter.Ordinal)
            .Select(parameter => $"{parameter.Name}[{parameter.Ordinal}]"));

    private static void AddFinding(
        Dictionary<FindingKey, PathPolicyFinding> findings,
        PathPolicyFinding finding)
    {
        var key = new FindingKey(finding.Source.SyntaxTree, finding.Source.SpanStart,
            finding.Sink?.SpanStart ?? -1, finding.Rule, finding.Binding);
        findings.TryAdd(key, finding);
    }

    private static IOperation Unwrap(IOperation operation)
    {
        while (operation is IConversionOperation or IParenthesizedOperation)
            operation = operation is IConversionOperation conversion ? conversion.Operand : ((IParenthesizedOperation)operation).Operand;
        return operation;
    }

    private static ExpressionSyntax StripParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
            expression = parenthesized.Expression;
        return expression;
    }

    private static void AddOrigin(Dictionary<OriginKey, PathOrigin> origins, PathOrigin origin) =>
        origins.TryAdd(new(origin.Source.SyntaxTree, origin.Source.SpanStart, origin.Rule), origin);

    private readonly record struct FindingKey(SyntaxTree Tree, int SourceStart, int SinkStart, string Rule, string Binding);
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
    private sealed record HandBuiltShape(IReadOnlyList<ExpressionSyntax> Components, IReadOnlyList<string> Segments, bool HasRelativePrefix);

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
            var changed = false;
            foreach (var local in _locals.Keys.Concat(other._locals.Keys).Distinct<ILocalSymbol>(SymbolEqualityComparer.Default).ToArray())
            {
                var left = _locals.GetValueOrDefault(local, PathValue.Unknown);
                var right = other._locals.GetValueOrDefault(local, PathValue.Unknown);
                var merged = PathValue.Merge(left, right);
                if (!Equivalent(left, merged))
                {
                    _locals[local] = merged;
                    changed = true;
                }
            }

            foreach (var capture in _captures.Keys.Concat(other._captures.Keys).Distinct().ToArray())
            {
                var left = _captures.GetValueOrDefault(capture, PathValue.Unknown);
                var right = other._captures.GetValueOrDefault(capture, PathValue.Unknown);
                var merged = PathValue.Merge(left, right);
                if (!Equivalent(left, merged))
                {
                    _captures[capture] = merged;
                    changed = true;
                }
            }

            return changed;
        }

        private static bool Equivalent(PathValue left, PathValue right) =>
            left.IsRelative == right.IsRelative
            && left.Origins.Select(origin => new OriginKey(origin.Source.SyntaxTree, origin.Source.SpanStart, origin.Rule))
                .ToHashSet().SetEquals(right.Origins.Select(origin =>
                    new OriginKey(origin.Source.SyntaxTree, origin.Source.SpanStart, origin.Rule)));
    }

    private sealed class FrameworkSymbols
    {
        private readonly INamedTypeSymbol _path;
        private readonly INamedTypeSymbol _file;
        private readonly INamedTypeSymbol _directory;

        private FrameworkSymbols(Compilation compilation)
        {
            _path = GetExternalType(compilation, "System.IO.Path");
            _file = GetExternalType(compilation, "System.IO.File");
            _directory = GetExternalType(compilation, "System.IO.Directory");
            ExceptionType = GetExternalType(compilation, "System.Exception");
        }

        internal static FrameworkSymbols Create(Compilation compilation) => new(compilation);
        internal INamedTypeSymbol ExceptionType { get; }

        internal bool IsPathType(INamedTypeSymbol type) => SameType(type, _path);

        internal bool IsPathMethod(IMethodSymbol method, string name) =>
            method.Name == name && SameType(method.ContainingType, _path) && method.IsStatic;

        internal bool IsFileSystemMethod(IMethodSymbol method) =>
            SameType(method.ContainingType, _file) || SameType(method.ContainingType, _directory);

        internal bool IsPolicyMethod(IMethodSymbol method) => IsPolicyMember(method.ContainingType, method.Name);

        internal bool IsPolicyMember(INamedTypeSymbol type, string name) =>
            SameType(type, _file) || SameType(type, _directory)
            || SameType(type, _path) && name is "Combine" or "Join" or "GetFullPath";

        internal bool IsPathParameter(IMethodSymbol method, IParameterSymbol parameter)
        {
            var isFile = SameType(method.ContainingType, _file);
            var name = method.Name;
            var parameterName = parameter.Name;
            if (name is "Move" or "Copy")
                return isFile
                    ? parameterName is "sourceFileName" or "destFileName"
                    : parameterName is "sourceDirName" or "destDirName";

            if (isFile && name == "Replace")
                return parameterName is "sourceFileName" or "destinationFileName" or "destinationBackupFileName";

            if (name == "CreateSymbolicLink")
                return parameterName is "path" or "pathToTarget";

            if (name == "ResolveLinkTarget")
                return parameterName == "linkPath";

            return parameterName == "path";
        }

        private static INamedTypeSymbol GetExternalType(Compilation compilation, string metadataName) =>
            compilation.GetTypesByMetadataName(metadataName)
                .FirstOrDefault(type => !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly))
            ?? throw new InvalidOperationException($"The compiler context is missing framework type '{metadataName}'.");

        private static bool SameType(INamedTypeSymbol candidate, INamedTypeSymbol expected) =>
            SymbolEqualityComparer.Default.Equals(candidate, expected);
    }
}
