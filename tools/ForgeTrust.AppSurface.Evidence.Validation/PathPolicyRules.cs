using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>
/// Describes one bound path-policy occurrence and its optional filesystem consumer.
/// </summary>
/// <param name="Source">The path construction or normalization syntax reported by the rule.</param>
/// <param name="Sink">The filesystem path argument that consumes a hand-built path, when present.</param>
/// <param name="Rule">The stable rule identifier used by diagnostics and exception categories.</param>
/// <param name="Binding">The resolved method and the parameter identities relevant to the occurrence.</param>
/// <param name="SupportsRelativeReplacement">Whether the rule can replace the proven relative value without an explicit root.</param>
/// <param name="Segments">The ordered root and child expressions when they can be recovered.</param>
internal readonly record struct PathPolicyFinding(
    SyntaxNode Source,
    SyntaxNode? Sink,
    string Rule,
    string Binding,
    bool SupportsRelativeReplacement,
    IReadOnlyList<string>? Segments = null);

/// <summary>
/// Finds bound path constructions and same-body hand-built paths that reach filesystem path parameters.
/// </summary>
internal static partial class PathPolicyRules
{
    private const string CombineRule = "Path.Combine";
    private const string JoinRule = "Path.Join";
    private const string FullPathRule = "Path.GetFullPath";

    private static readonly SymbolDisplayFormat BindingFormat = SymbolDisplayFormat.CSharpErrorMessageFormat;

    /// <summary>
    /// Scans one semantic model for framework path constructions and hand-built values consumed by framework I/O APIs.
    /// </summary>
    /// <param name="model">The semantic model that binds the source being analyzed.</param>
    /// <param name="cancellationToken">Cancellation requested by the caller.</param>
    /// <param name="graphCreated">Optional diagnostic observer for each outer control-flow graph constructed.
    /// Nested functions are analyzed within the corresponding outer graph traversal.</param>
    /// <param name="operationRequested">Optional observer for invocation operation lookups during the direct scan.
    /// Does not count operations visited later by flow analysis.</param>
    /// <returns>Stable, de-duplicated findings in source order.</returns>
    internal static IReadOnlyList<PathPolicyFinding> Scan(SemanticModel model, CancellationToken cancellationToken,
        Action<SyntaxNode>? graphCreated = null, Action<InvocationExpressionSyntax>? operationRequested = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        cancellationToken.ThrowIfCancellationRequested();

        var framework = FrameworkSymbols.Create(model.Compilation);
        var findings = new Dictionary<FindingKey, PathPolicyFinding>();

        var flowRoots = ScanDirectCallsAndCollectFlowRoots(model, framework, findings, cancellationToken, operationRequested);
        if (flowRoots.Count > 0)
            new PathPolicyFlowScanner(model, framework, findings, cancellationToken).Scan(flowRoots, graphCreated);

        return findings.Values
            .OrderBy(finding => finding.Source.SpanStart)
            .ThenBy(finding => finding.Sink?.SpanStart ?? -1)
            .ThenBy(finding => finding.Rule, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Reports direct path calls and selects bodies for flow analysis in one traversal of the syntax tree.</summary>
    /// <returns>Bodies with both a filesystem sink and a possible path origin, plus every body with a two-argument GetFullPath.</returns>
    private static IReadOnlySet<SyntaxNode> ScanDirectCallsAndCollectFlowRoots(
        SemanticModel model,
        FrameworkSymbols framework,
        Dictionary<FindingKey, PathPolicyFinding> findings,
        CancellationToken cancellationToken,
        Action<InvocationExpressionSyntax>? operationRequested)
    {
        var root = model.SyntaxTree.GetRoot(cancellationToken);
        var flowRoots = new HashSet<SyntaxNode>();
        var fileSystemRoots = new HashSet<SyntaxNode>();
        SyntaxNode? importScope = null;
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        foreach (var syntax in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A static import still uses the method's declared name. Never rule out
            // complex receivers or a possible invalid member of File or Directory.
            if (syntax.Expression is SimpleNameSyntax name && !framework.HasPolicyName(name))
                continue;
            if (syntax.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax receiver } member
                && !framework.HasPolicyName(member.Name) && !CouldNameFileSystemType(receiver))
                continue;

            // GetOperation can materialize a whole method body. Reject only calls that bind
            // unambiguously to unrelated methods. Keep unresolved calls for the checks below.
            var binding = model.GetSymbolInfo(syntax, cancellationToken);
            if (binding.Symbol is IMethodSymbol bound && !framework.IsPolicyMethod(bound))
                continue;

            operationRequested?.Invoke(syntax);
            if (model.GetOperation(syntax, cancellationToken) is not IInvocationOperation invocation)
            {
                if (binding.CandidateSymbols.OfType<IMethodSymbol>().Any(framework.IsPolicyMethod)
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
                var argumentExpressions = invocation.Arguments
                    .OrderBy(argument => argument.Parameter!.Ordinal)
                    .SelectMany(GetArgumentExpressions)
                    .ToArray();
                var segments = GetArgumentSegments(argumentExpressions, model, ignoreEmptyStrings: method.Name == "Join");
                var supportsRelativeReplacement = argumentExpressions.Length > 0
                    && argumentExpressions.All(expression => IsStaticallyRelative(expression, model));
                AddFinding(findings, new(syntax, null, rule, BindArguments(method, invocation.Arguments),
                    supportsRelativeReplacement, segments));
                continue;
            }

            var flowUse = framework.ClassifyFlowUse(method);
            if (flowUse == FrameworkSymbols.FlowUseKind.None)
                continue;

            if (flowUse == FrameworkSymbols.FlowUseKind.FileSystem)
            {
                AddEnclosingFlowRoots(syntax, fileSystemRoots);
                continue;
            }

            AddEnclosingFlowRoots(syntax, flowRoots);
            var child = FindArgument(invocation, 0);
            if (IsStaticallyRelative(child.Value.Syntax, model))
                AddFinding(findings, CreateFullPathFinding(invocation, child));
        }

        // Only interpolation, addition and compound addition can create a PathOrigin.
        // Look through the whole declaration, including nested functions and assignments
        // outside the call. Relative proofs for GetFullPath need no such construction.
        foreach (var declaration in fileSystemRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!flowRoots.Contains(declaration) && declaration.DescendantNodes().Any(node =>
                node.Kind() is SyntaxKind.InterpolatedStringExpression or SyntaxKind.AddExpression or SyntaxKind.AddAssignmentExpression))
                flowRoots.Add(declaration);
        }
        return flowRoots;

        // An unknown method on File or Directory must still fail. A simple receiver can
        // also name one through a namespace, file or global alias, including another tree.
        bool CouldNameFileSystemType(IdentifierNameSyntax receiver)
        {
            var name = receiver.Identifier.ValueText;
            if (name is "File" or "Directory")
                return true;

            var scope = receiver.FirstAncestorOrSelf<BaseNamespaceDeclarationSyntax>() ?? root;
            if (scope != importScope)
            {
                importScope = scope;
                aliases.Clear();
                foreach (var imports in model.GetImportScopes(receiver.SpanStart, cancellationToken))
                    foreach (var alias in imports.Aliases)
                        aliases.Add(alias.Name);
            }
            return aliases.Contains(name);
        }
    }

    // Local functions and lambdas need the enclosing graph to retain assignments and guards.
    // Top-level statements share a single graph rooted at the compilation unit.
    private static void AddEnclosingFlowRoots(InvocationExpressionSyntax invocation, HashSet<SyntaxNode> roots)
    {
        foreach (var node in invocation.Ancestors())
        {
            if (node is GlobalStatementSyntax)
                roots.Add(node.Parent!);
            else if (node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or EqualsValueClauseSyntax
                     or ArrowExpressionClauseSyntax)
                roots.Add(node);
        }
    }

    private static bool TryParseInterpolated(
        InterpolatedStringExpressionSyntax expression,
        SemanticModel model,
        FrameworkSymbols framework,
        out HandBuiltShape shape)
    {
        var parts = new PathParts();
        AddInterpolationParts(expression, model, framework, parts);
        return parts.TryBuild(out shape);
    }

    private static void AddInterpolationParts(
        InterpolatedStringExpressionSyntax expression, SemanticModel model, FrameworkSymbols framework, PathParts parts)
    {
        foreach (var content in expression.Contents)
        {
            if (content is InterpolatedStringTextSyntax text)
            {
                parts.AddLiteral(text.TextToken.ValueText);
                continue;
            }

            var interpolation = (InterpolationSyntax)content;
            if (interpolation.AlignmentClause is not null || interpolation.FormatClause is not null)
            {
                parts.OmitSegments();
                parts.AddExpression(interpolation.Expression);
            }
            else
                AddUnformattedOperand(interpolation.Expression, model, framework, parts);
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

        var parts = new PathParts();
        foreach (var operand in operands)
        {
            if (operand is InterpolatedStringExpressionSyntax interpolation)
                AddInterpolationParts(interpolation, model, framework, parts);
            else
                AddUnformattedOperand(operand, model, framework, parts);
        }

        return parts.TryBuild(out shape);
    }

    private static void AddUnformattedOperand(
        ExpressionSyntax operand, SemanticModel model, FrameworkSymbols framework, PathParts parts)
    {
        var constant = model.GetConstantValue(StripParentheses(operand));
        if (constant is { HasValue: true, Value: string text })
            parts.AddLiteral(text);
        else if (constant is { HasValue: true, Value: char character })
        {
            if (IsSeparatorCharacter(character))
                parts.AddSeparator();
            else
                parts.AddExpression(operand, character.ToString());
        }
        else if (IsSeparatorExpression(operand, model, framework))
            parts.AddSeparator();
        else
            parts.AddExpression(operand);
    }

    private sealed class PathParts
    {
        private readonly List<ExpressionSyntax> _components = [];
        private readonly List<string> _segments = [];
        private PathPrefix _prefix;
        private bool _hasSeparator;
        private SegmentContent _pending;
        private bool _segmentsAreExact = true;
        private int _segmentCount;

        internal void AddExpression(ExpressionSyntax expression, string? knownPrefix = null)
        {
            if (knownPrefix is null)
                _prefix.ReadExpression(expression);
            else
                _prefix.ReadLiteral(knownPrefix);
            _components.Add(expression);
            if (_pending != SegmentContent.Empty)
                _segmentsAreExact = false;
            else
                _segmentCount++;
            _segments.Add(expression.ToString());
            _pending = SegmentContent.Expression;
        }

        internal void AddSeparator()
        {
            // Leading or repeated separators add no boundary until a segment has been seen.
            _prefix.ReadLiteral("/");
            _hasSeparator |= _pending != SegmentContent.Empty;
            _pending = SegmentContent.Empty;
        }

        internal void AddLiteral(string text)
        {
            var start = 0;
            for (var index = 0; index < text.Length; index++)
            {
                if (!IsSeparatorCharacter(text[index]))
                    continue;

                AddLiteralPart(text[start..index]);
                AddSeparator();
                start = index + 1;
            }

            AddLiteralPart(text[start..]);
        }

        internal void OmitSegments() => _segmentsAreExact = false;

        internal bool TryBuild(out HandBuiltShape shape)
        {
            IReadOnlyList<string> segments = _segmentsAreExact && !_prefix.IsKnownRooted ? _segments : [];
            shape = new(_components, segments, _prefix.CanBeRelative, _prefix.RequiresNonEmpty);
            return _hasSeparator && _segmentCount >= 2;
        }

        private void AddLiteralPart(string part)
        {
            if (part.Length == 0)
                return;

            _prefix.ReadLiteral(part);
            if (_pending == SegmentContent.Empty)
            {
                _segments.Add(part);
                _segmentCount++;
                _pending = SegmentContent.Literal;
            }
            else
            {
                if (_pending == SegmentContent.Expression)
                    _segmentsAreExact = false;
                _segments[^1] += part;
            }
        }

        private enum SegmentContent { Empty, Literal, Expression }
    }

    // Only the first two characters can determine the root. A relative leading
    // expression needs a nonempty proof if the following literal can start a root.
    private struct PathPrefix
    {
        private PrefixState _state;
        private ExpressionSyntax? _firstExpression;

        internal readonly bool CanBeRelative => _state is not (PrefixState.Rooted or PrefixState.Unknown);
        internal readonly bool IsKnownRooted => _state == PrefixState.Rooted;
        internal readonly ExpressionSyntax? RequiresNonEmpty =>
            _state == PrefixState.ExpressionBeforeRoot ? _firstExpression : null;

        internal void ReadLiteral(string text)
        {
            var first = text[0];
            _state = _state switch
            {
                PrefixState.Empty when char.IsLetter(first) && text.Length == 1 => PrefixState.Letter,
                PrefixState.Empty => IsRelativePathText(text) ? PrefixState.Relative : PrefixState.Rooted,
                PrefixState.Letter => first == ':' ? PrefixState.Rooted : PrefixState.Relative,
                PrefixState.Expression when first == ':' => PrefixState.Unknown,
                PrefixState.Expression when !IsRelativePathText(text) => PrefixState.ExpressionBeforeRoot,
                PrefixState.Expression when char.IsLetter(first) && text.Length == 1 => PrefixState.ExpressionBeforeLetter,
                PrefixState.Expression => PrefixState.Relative,
                PrefixState.ExpressionBeforeLetter => first == ':' ? PrefixState.ExpressionBeforeRoot : PrefixState.Relative,
                _ => _state
            };
        }

        internal void ReadExpression(ExpressionSyntax expression)
        {
            if (_state == PrefixState.Empty)
            {
                _firstExpression = expression;
                _state = PrefixState.Expression;
            }
            else if (_state is PrefixState.Letter or PrefixState.Expression or PrefixState.ExpressionBeforeLetter)
                _state = PrefixState.Unknown;
        }

        private enum PrefixState { Empty, Letter, Expression, ExpressionBeforeLetter, ExpressionBeforeRoot, Relative, Rooted, Unknown }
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

    private static IReadOnlyList<string> GetArgumentSegments(
        IReadOnlyList<ExpressionSyntax> expressions, SemanticModel model, bool ignoreEmptyStrings)
    {
        var segments = new List<string>();
        foreach (var expression in expressions)
        {
            if (ignoreEmptyStrings && TryGetStringConstant(expression, model, out var text) && text.Length == 0)
                continue;

            segments.Add(expression.ToString());
        }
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

    private static IArgumentOperation FindArgument(IInvocationOperation invocation, int ordinal) =>
        invocation.Arguments.Single(argument => argument.Parameter!.Ordinal == ordinal);

    private static PathPolicyFinding CreateFullPathFinding(IInvocationOperation invocation, IArgumentOperation child)
    {
        var basePath = FindArgument(invocation, 1);
        return new(invocation.Syntax, null, FullPathRule,
            BindParameters(invocation.TargetMethod, [child.Parameter!, basePath.Parameter!]), false,
            [basePath.Value.Syntax.ToString(), child.Value.Syntax.ToString()]);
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

    private readonly record struct FindingKey(SyntaxTree Tree, int SourceStart, int SinkStart, string Rule, string Binding);
    private sealed record HandBuiltShape(
        IReadOnlyList<ExpressionSyntax> Components,
        IReadOnlyList<string> Segments,
        bool HasRelativePrefix,
        ExpressionSyntax? PrefixRequiringNonEmpty);

    private sealed class FrameworkSymbols
    {
        /// <summary>Describes how a bound method participates in path-flow analysis.</summary>
        internal enum FlowUseKind
        {
            /// <summary>The method does not select a flow graph or produce a flow finding.</summary>
            None,

            /// <summary>The method is declared by System.IO.File or System.IO.Directory.</summary>
            FileSystem,

            /// <summary>The method is the two-parameter Path.GetFullPath overload.</summary>
            TwoArgumentGetFullPath,
        }

        private readonly INamedTypeSymbol _path;
        private readonly INamedTypeSymbol _file;
        private readonly INamedTypeSymbol _directory;
        private readonly HashSet<string> _fileSystemNames;

        private FrameworkSymbols(Compilation compilation)
        {
            _path = GetExternalType(compilation, "System.IO.Path");
            _file = GetExternalType(compilation, "System.IO.File");
            _directory = GetExternalType(compilation, "System.IO.Directory");
            _fileSystemNames = _file.MemberNames.Concat(_directory.MemberNames).ToHashSet(StringComparer.Ordinal);
            ExceptionType = GetExternalType(compilation, "System.Exception");
        }

        // Roslyn can run several tree callbacks at once. The weak key keeps symbols scoped
        // to this exact immutable compilation without retaining a completed compiler run.
        private static readonly ConditionalWeakTable<Compilation, FrameworkSymbols> ByCompilation = new();

        internal static FrameworkSymbols Create(Compilation compilation) =>
            ByCompilation.GetValue(compilation, static current => new FrameworkSymbols(current));
        internal INamedTypeSymbol ExceptionType { get; }

        internal bool IsPathType(INamedTypeSymbol type) => SameType(type, _path);

        internal bool IsPathMethod(IMethodSymbol method, string name) =>
            method.Name == name && SameType(method.ContainingType, _path) && method.IsStatic;

        /// <summary>
        /// Classifies calls that select flow graphs and calls that can produce flow findings.
        /// </summary>
        /// <remarks>
        /// File and Directory calls select their bodies for flow analysis and can report findings
        /// for path parameters. The two-parameter Path.GetFullPath overload selects its body and
        /// can report a finding when its child is proven relative. All other calls classify as
        /// None. A one-parameter Path.GetFullPath call does not select a flow graph, while its
        /// argument origin still propagates during evaluation.
        /// </remarks>
        internal FlowUseKind ClassifyFlowUse(IMethodSymbol method)
        {
            if (SameType(method.ContainingType, _file) || SameType(method.ContainingType, _directory))
                return FlowUseKind.FileSystem;

            if (IsPathMethod(method, "GetFullPath") && method.Parameters.Length == 2)
                return FlowUseKind.TwoArgumentGetFullPath;

            return FlowUseKind.None;
        }

        /// <summary>Includes every filesystem member exposed by this compilation's reference assemblies.</summary>
        /// <remarks>Use the decoded identifier to retain escaped names. A name match still needs a binding.</remarks>
        internal bool HasPolicyName(SimpleNameSyntax name) =>
            IsPathMemberName(name.Identifier.ValueText) || _fileSystemNames.Contains(name.Identifier.ValueText);

        private static bool IsPathMemberName(string name) => name is "Combine" or "Join" or "GetFullPath";

        internal bool IsPolicyMethod(IMethodSymbol method) => IsPolicyMember(method.ContainingType, method.Name);

        internal bool IsPolicyMember(INamedTypeSymbol type, string name) =>
            SameType(type, _file) || SameType(type, _directory)
            || SameType(type, _path) && IsPathMemberName(name);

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
