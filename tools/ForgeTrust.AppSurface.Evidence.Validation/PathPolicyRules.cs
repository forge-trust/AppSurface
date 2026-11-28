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
            if (child is null || basePath is null || !IsStaticallyRelative(child.Value.Value.Syntax, model))
                continue;

            AddFinding(findings, new(syntax, null, FullPathRule,
                BindParameters(method, [child.Value.Parameter, basePath.Value.Parameter]), false,
                [basePath.Value.Value.Syntax.ToString(), child.Value.Value.Syntax.ToString()]));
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
        var incoming = new State?[blocks.Length];
        var pending = new Queue<int>();
        incoming[graph.Blocks[0].Ordinal] = new State();
        pending.Enqueue(graph.Blocks[0].Ordinal);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ordinal = pending.Dequeue();
            var block = blocks[ordinal];
            var output = incoming[ordinal]!.Clone();
            foreach (var operation in block.Operations)
                Evaluate(operation, output, model, framework, findings, false);
            if (block.BranchValue is not null)
                Evaluate(block.BranchValue, output, model, framework, findings, false);

            var conditionOnFallThrough = block.ConditionKind == ControlFlowConditionKind.WhenFalse;
            Propagate(block.FallThroughSuccessor, conditionOnFallThrough, block.BranchValue, output, incoming, pending, framework);
            Propagate(block.ConditionalSuccessor, !conditionOnFallThrough, block.BranchValue, output, incoming, pending, framework);
        }

        foreach (var block in blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (incoming[block.Ordinal] is not { } state)
                continue;

            state = state.Clone();
            foreach (var operation in block.Operations)
                Evaluate(operation, state, model, framework, findings, true);
            if (block.BranchValue is not null)
                Evaluate(block.BranchValue, state, model, framework, findings, true);
        }
    }

    private static void Propagate(
        ControlFlowBranch? branch,
        bool conditionIsTrue,
        IOperation? condition,
        State output,
        State?[] incoming,
        Queue<int> pending,
        FrameworkSymbols framework)
    {
        if (branch?.Destination is not { } destination)
            return;

        var state = output.Clone();
        if (condition is not null)
            RefineRelativeLocals(condition, state, conditionIsTrue, framework);

        var prior = incoming[destination.Ordinal];
        if (prior is null)
        {
            incoming[destination.Ordinal] = state;
            pending.Enqueue(destination.Ordinal);
        }
        else if (prior.MergeFrom(state))
        {
            pending.Enqueue(destination.Ordinal);
        }
    }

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
            case IVariableDeclaratorOperation declarator:
                {
                    var value = declarator.Initializer is null
                        ? PathValue.Unknown
                        : Evaluate(declarator.Initializer.Value, state, model, framework, findings, report);
                    state.SetLocal(declarator.Symbol, value);
                    return value;
                }
            case ISimpleAssignmentOperation assignment:
                {
                    var value = Evaluate(assignment.Value, state, model, framework, findings, report);
                    if (Unwrap(assignment.Target) is ILocalReferenceOperation target)
                        state.SetLocal(target.Local, value);
                    else
                        Evaluate(assignment.Target, state, model, framework, findings, report);
                    return value;
                }
            case IConversionOperation conversion:
                return Evaluate(conversion.Operand, state, model, framework, findings, report);
            case IParenthesizedOperation parenthesized:
                return Evaluate(parenthesized.Operand, state, model, framework, findings, report);
            case IInvocationOperation invocation:
                return EvaluateInvocation(invocation, state, model, framework, findings, report);
            case IInterpolatedStringOperation interpolated:
                return EvaluateInterpolated(interpolated, state, model, framework, findings, report);
            case IBinaryOperation binary when IsStringConcatenation(binary):
                return EvaluateConcatenation(binary, state, model, framework, findings, report);
            case IConditionalOperation conditional:
                {
                    Evaluate(conditional.Condition, state, model, framework, findings, report);
                    var whenTrue = Evaluate(conditional.WhenTrue, state.Clone(), model, framework, findings, report);
                    var whenFalse = conditional.WhenFalse is null
                        ? PathValue.Unknown
                        : Evaluate(conditional.WhenFalse, state.Clone(), model, framework, findings, report);
                    return PathValue.Merge(whenTrue, whenFalse);
                }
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
            if (child is not null && basePath is not null && values[child.Value.Argument].IsRelative)
            {
                AddFinding(findings, new(invocation.Syntax, null, FullPathRule,
                    BindParameters(method, [child.Value.Parameter, basePath.Value.Parameter]), false,
                    [basePath.Value.Value.Syntax.ToString(), child.Value.Value.Syntax.ToString()]));
            }
        }

        if (report && framework.IsFileSystemMethod(method))
        {
            foreach (var argument in invocation.Arguments)
            {
                if (!framework.IsPathParameter(method, argument.Parameter) || !values[argument].HasOrigins)
                    continue;

                var binding = BindParameters(method, [argument.Parameter!]);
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

        if (!TryGetHandBuiltShape(operation.Syntax, model, framework, out var shape))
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

        if (!TryGetHandBuiltShape(operation.Syntax, model, framework, out var shape)
            || !IsMaximalConcatenation(operation.Syntax, model))
            return combined;

        var relative = shape.HasRelativePrefix
            && shape.Components.All(component => IsRelativeExpression(component, state, model));
        var origin = new PathOrigin(operation.Syntax, ConcatenationRule, shape.Segments);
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
        if (condition is IUnaryOperation unary && unary.OperatorKind == UnaryOperatorKind.Not)
        {
            RefineRelativeLocals(unary.Operand, state, !conditionalTruth, framework);
            return;
        }

        if (condition is not IInvocationOperation invocation
            || !framework.IsPathMethod(invocation.TargetMethod, "IsPathRooted")
            || conditionalTruth)
            return;

        var argument = invocation.Arguments.FirstOrDefault(item => item.Parameter?.Ordinal == 0);
        if (argument is not null && Unwrap(argument.Value) is ILocalReferenceOperation local)
            state.MarkRelative(local.Local);
    }

    private static IEnumerable<IFlowAnonymousFunctionOperation> FindAnonymousFunctions(ControlFlowGraph graph)
    {
        var seen = new HashSet<IFlowAnonymousFunctionOperation>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IOperation>(graph.Blocks.SelectMany(block =>
            block.Operations.Concat(block.BranchValue is null ? [] : [block.BranchValue])));

        while (pending.Count > 0)
        {
            var operation = pending.Pop();
            if (operation is IFlowAnonymousFunctionOperation anonymous)
            {
                if (seen.Add(anonymous))
                    yield return anonymous;
                continue;
            }

            if (operation is ILocalFunctionOperation)
                continue;

            foreach (var child in operation.ChildOperations)
                pending.Push(child);
        }
    }

    private static bool TryGetHandBuiltShape(
        SyntaxNode syntax,
        SemanticModel model,
        FrameworkSymbols framework,
        out HandBuiltShape shape)
    {
        if (syntax is InterpolatedStringExpressionSyntax interpolated
            && TryParseInterpolated(interpolated, model, framework, out shape))
            return true;

        if (syntax is ExpressionSyntax expression && IsStringConcatenationSyntax(expression, model)
            && TryParseConcatenation(expression, model, framework, out shape))
            return true;

        shape = HandBuiltShape.Empty;
        return false;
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

        foreach (var content in expression.Contents)
        {
            if (content is InterpolatedStringTextSyntax text)
            {
                AddLiteralComponents(text.TextToken.ValueText, segments, ref hasSeparator, ref pendingContent);
                continue;
            }

            if (content is not InterpolationSyntax interpolation)
                continue;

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

        var relativePrefix = expression.Contents.FirstOrDefault() switch
        {
            InterpolatedStringTextSyntax text => IsRelativePathText(text.TextToken.ValueText),
            InterpolationSyntax interpolation => !IsSeparatorExpression(interpolation.Expression, model, framework),
            _ => false,
        };
        shape = new(components, segments, relativePrefix);
        return hasSeparator && segments.Count >= 2;
    }

    private static bool TryParseConcatenation(
        ExpressionSyntax expression,
        SemanticModel model,
        FrameworkSymbols framework,
        out HandBuiltShape shape)
    {
        var operands = new List<ExpressionSyntax>();
        FlattenConcatenation(expression, model, operands);

        var components = new List<ExpressionSyntax>();
        var segments = new List<string>();
        var hasSeparator = false;
        var pendingContent = false;

        foreach (var operand in operands)
        {
            if (TryGetStringConstant(operand, model, out var text))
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
        if (TryGetStringConstant(expression, model, out var text))
            return IsRelativePathText(text);

        if (model.GetOperation(expression) is ILocalReferenceOperation local)
            return state.GetLocal(local.Local).IsRelative;

        var symbol = model.GetSymbolInfo(expression).Symbol;
        if (symbol is ILocalSymbol localSymbol)
            return state.GetLocal(localSymbol).IsRelative;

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
        foreach (var argument in invocation.Arguments.OrderBy(item => item.Parameter?.Ordinal ?? int.MaxValue))
            segments.AddRange(GetArgumentExpressions(argument).Select(expression => expression.ToString()));
        return segments;
    }

    private static IEnumerable<ExpressionSyntax> GetArgumentExpressions(IArgumentOperation argument)
    {
        var value = Unwrap(argument.Value);
        if (value is IArrayCreationOperation { Initializer: { } initializer })
        {
            foreach (var item in initializer.ElementValues)
                if (item.Syntax is ExpressionSyntax expression)
                    yield return expression;
            yield break;
        }

        if (value is ICollectionExpressionOperation collection)
        {
            if (collection.Elements.Any(element => element is ISpreadOperation))
            {
                if (collection.Syntax is ExpressionSyntax syntaxWithSpread)
                    yield return syntaxWithSpread;
                yield break;
            }

            foreach (var item in collection.Elements)
                if (item.Syntax is ExpressionSyntax expression)
                    yield return expression;
            yield break;
        }

        if (argument.Value.Syntax is ExpressionSyntax syntax)
            yield return syntax;
    }

    private static (IArgumentOperation Argument, IParameterSymbol Parameter, IOperation Value)? FindArgument(
        IInvocationOperation invocation,
        int ordinal)
    {
        foreach (var argument in invocation.Arguments)
            if (argument.Parameter is { } parameter && parameter.Ordinal == ordinal)
                return (argument, parameter, argument.Value);
        return null;
    }

    private static string BindArguments(IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments) =>
        BindParameters(method, arguments.Where(argument => argument.Parameter is not null)
            .Select(argument => argument.Parameter!).Distinct<IParameterSymbol>(SymbolEqualityComparer.Default).ToArray());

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
    private readonly record struct OriginKey(SyntaxTree Tree, int Start, string Rule);
    private sealed record PathOrigin(SyntaxNode Source, string Rule, IReadOnlyList<string> Segments);
    private sealed record HandBuiltShape(IReadOnlyList<ExpressionSyntax> Components, IReadOnlyList<string> Segments, bool HasRelativePrefix)
    {
        internal static HandBuiltShape Empty { get; } = new([], [], false);
    }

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
        }

        internal static FrameworkSymbols Create(Compilation compilation) => new(compilation);

        internal bool IsPathType(INamedTypeSymbol type) => SameType(type, _path);

        internal bool IsPathMethod(IMethodSymbol method, string name) =>
            method.Name == name && SameType(method.ContainingType, _path) && method.IsStatic;

        internal bool IsFileSystemMethod(IMethodSymbol method) =>
            SameType(method.ContainingType, _file) || SameType(method.ContainingType, _directory);

        internal bool IsPolicyMethod(IMethodSymbol method) => IsPolicyMember(method.ContainingType, method.Name);

        internal bool IsPolicyMember(INamedTypeSymbol type, string name) =>
            SameType(type, _file) || SameType(type, _directory)
            || SameType(type, _path) && name is "Combine" or "Join" or "GetFullPath";

        internal bool IsPathParameter(IMethodSymbol method, IParameterSymbol? parameter)
        {
            if (parameter is null)
                return false;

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
