using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>
/// Line- and trivia-independent syntax components shared by path-policy comparison and exception keys.
/// </summary>
/// <param name="ContainingContext">Digest of enclosing namespace and type headers.</param>
/// <param name="DeclarationContext">Digest of enclosing member or local declaration headers.</param>
/// <param name="Statement">Digest of the nearest statement or initializer and its enclosing control flow.</param>
/// <param name="Tokens">Digest of the source syntax tokens, using their kinds and value text.</param>
internal readonly record struct PathPolicySyntaxIdentity(
    string ContainingContext, string DeclarationContext, string Statement, string Tokens)
{
    /// <summary>Normalizes the source and the declarations and statement that contain it.</summary>
    internal static PathPolicySyntaxIdentity Create(SyntaxNode source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var (tokens, statement) = Site(source);
        return new(ContainingContextIdentity(source), DeclarationContextIdentity(source), statement, tokens);
    }

    /// <summary>Normalizes a node's tokens, nearest statement, and enclosing control flow.</summary>
    internal static (string Tokens, string Statement) Site(SyntaxNode node)
    {
        var statement = StatementIdentity(FindStructuralAnchor(node));
        var control = ControlSite(node, includeStatements: false);
        return (TokenDigest(node.DescendantTokens()), control.Length == 0 ? statement : Digest(statement, control));
    }

    /// <summary>Identifies the control-flow site of an expression for matching against the merge base.</summary>
    internal static string PairingSite(SyntaxNode expression) => ControlSite(expression, includeStatements: true);

    private static string ControlSite(SyntaxNode expression, bool includeStatements)
    {
        var result = new StringBuilder();
        for (var child = expression; child.Parent is { } node; child = node)
        {
            if (node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax
                or AnonymousFunctionExpressionSyntax or GlobalStatementSyntax)
                break;
            var isControl = node is IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax
                or ForStatementSyntax or CommonForEachStatementSyntax or SwitchStatementSyntax or ElseClauseSyntax
                or SwitchSectionSyntax or SwitchExpressionArmSyntax or ConditionalExpressionSyntax
                or CatchClauseSyntax or FinallyClauseSyntax or TryStatementSyntax;
            if (!isControl && !(includeStatements && node is StatementSyntax or ArrowExpressionClauseSyntax))
                continue;

            result.Append(node.RawKind.ToString(CultureInfo.InvariantCulture)).Append(':');
            if (node is ConditionalExpressionSyntax ternary)
                result.Append(ternary.WhenTrue == child ? "true:" : ternary.WhenFalse == child ? "false:" : "condition:");

            var header = ControlHeader(node);
            result.Append(header);
            if (isControl && node.Parent is { } parent)
            {
                // Count preceding sibling sites with this same header, so unrelated statements
                // and trivia can shift without moving an exception to an identical guard.
                var preceding = parent.ChildNodes().TakeWhile(sibling => sibling != node)
                    .Count(sibling => sibling.RawKind == node.RawKind && ControlHeader(sibling) == header);
                if (preceding > 0)
                    result.Append('#').Append(preceding.ToString(CultureInfo.InvariantCulture)).Append(':');
            }
        }
        return result.ToString();
    }

    private static string ControlHeader(SyntaxNode node)
    {
        if (node is SwitchSectionSyntax section)
            return string.Concat(section.Labels.Select(label => ExactTokens(label)));

        var guard = node switch
        {
            SwitchExpressionArmSyntax { WhenClause: { } whenClause } => whenClause.Condition,
            CatchClauseSyntax { Filter: { } filter } => filter.FilterExpression,
            _ => null,
        };
        SyntaxNode? context = node switch
        {
            IfStatementSyntax conditional => conditional.Condition,
            WhileStatementSyntax loop => loop.Condition,
            DoStatementSyntax loop => loop.Condition,
            ForStatementSyntax loop => loop.Condition,
            CommonForEachStatementSyntax loop => loop.Expression,
            SwitchStatementSyntax selection => selection.Expression,
            ConditionalExpressionSyntax conditionalExpression => conditionalExpression.Condition,
            CatchClauseSyntax handler => handler.Declaration,
            SwitchExpressionArmSyntax arm => arm.Pattern,
            _ => null,
        };
        var tokens = context is null ? string.Empty
            : ExactTokens(context is ExpressionSyntax expression ? WithoutOuterParentheses(expression) : context);
        return guard is null ? tokens : "when:" + ExactTokens(WithoutOuterParentheses(guard)) + tokens;
    }

    private static ExpressionSyntax WithoutOuterParentheses(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parentheses)
            expression = parentheses.Expression;

        return expression;
    }

    /// <summary>Serializes exact token text for merge-base matching without including trivia.</summary>
    internal static string ExactTokens(SyntaxNode node)
    {
        var builder = new StringBuilder();
        foreach (var token in node.DescendantTokens())
            builder.Append(token.RawKind.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(token.Text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(token.Text);
        return builder.ToString();
    }

    private static SyntaxNode FindStructuralAnchor(SyntaxNode source)
    {
        return source.AncestorsAndSelf().FirstOrDefault(node => node is StatementSyntax and not BlockSyntax)
            ?? source.AncestorsAndSelf().FirstOrDefault(node => node is
                EqualsValueClauseSyntax
                or ArrowExpressionClauseSyntax
                or InitializerExpressionSyntax)
            ?? source;
    }

    private static string DeclarationIdentity(SyntaxNode declaration)
    {
        if (declaration is GlobalStatementSyntax or CompilationUnitSyntax)
        {
            return Digest(declaration.RawKind.ToString(CultureInfo.InvariantCulture), "top-level");
        }

        var boundary = GetDeclarationBodyStart(declaration);
        var headerTokens = declaration.DescendantTokens()
            .Where(token => boundary is null || token.SpanStart < boundary.Value.SpanStart);
        return Digest(
            declaration.RawKind.ToString(CultureInfo.InvariantCulture),
            TokenDigest(headerTokens));
    }

    private static string DeclarationContextIdentity(SyntaxNode source)
    {
        var declarations = source.AncestorsAndSelf()
            .Where(IsDeclarationBoundary)
            .Reverse()
            .Select(DeclarationIdentity)
            .ToArray();

        return declarations.Length == 0
            ? DeclarationIdentity(source.SyntaxTree.GetRoot())
            : Digest(declarations);
    }

    private static bool IsDeclarationBoundary(SyntaxNode node)
    {
        return node is BaseMethodDeclarationSyntax
            or LocalFunctionStatementSyntax
            or AccessorDeclarationSyntax
            or AnonymousFunctionExpressionSyntax
            or PropertyDeclarationSyntax
            or IndexerDeclarationSyntax
            or EventDeclarationSyntax
            or FieldDeclarationSyntax
            or EventFieldDeclarationSyntax
            or GlobalStatementSyntax;
    }

    private static string ContainingContextIdentity(SyntaxNode source)
    {
        var contexts = source.AncestorsAndSelf()
            .Where(node => node is TypeDeclarationSyntax or BaseNamespaceDeclarationSyntax)
            .Reverse()
            .Select(node =>
            {
                var tokens = node is BaseNamespaceDeclarationSyntax namespaceDeclaration
                    ? namespaceDeclaration.Name.DescendantTokens()
                    : GetTypeContextTokens((TypeDeclarationSyntax)node);
                return Digest(
                    node.RawKind.ToString(CultureInfo.InvariantCulture),
                    TokenDigest(tokens));
            })
            .ToArray();

        return Digest(contexts);
    }

    private static IEnumerable<SyntaxToken> GetTypeContextTokens(TypeDeclarationSyntax type)
    {
        foreach (var modifier in type.Modifiers)
        {
            yield return modifier;
        }

        yield return type.Keyword;
        yield return type.Identifier;
        if (type.TypeParameterList is not null)
        {
            foreach (var token in type.TypeParameterList.DescendantTokens())
            {
                yield return token;
            }
        }
    }

    private static SyntaxToken? GetDeclarationBodyStart(SyntaxNode declaration)
    {
        return declaration switch
        {
            BaseMethodDeclarationSyntax method => method.Body?.OpenBraceToken
                ?? method.ExpressionBody?.ArrowToken,
            LocalFunctionStatementSyntax localFunction => localFunction.Body?.OpenBraceToken
                ?? localFunction.ExpressionBody?.ArrowToken,
            AccessorDeclarationSyntax accessor => accessor.Body?.OpenBraceToken
                ?? accessor.ExpressionBody?.ArrowToken,
            SimpleLambdaExpressionSyntax lambda => lambda.ArrowToken,
            ParenthesizedLambdaExpressionSyntax lambda => lambda.ArrowToken,
            AnonymousMethodExpressionSyntax anonymousMethod => anonymousMethod.Block.OpenBraceToken,
            PropertyDeclarationSyntax property => property.AccessorList?.OpenBraceToken
                ?? property.ExpressionBody?.ArrowToken,
            IndexerDeclarationSyntax indexer => indexer.AccessorList?.OpenBraceToken
                ?? indexer.ExpressionBody?.ArrowToken,
            EventDeclarationSyntax eventDeclaration => eventDeclaration.AccessorList?.OpenBraceToken,
            _ => null
        };
    }

    private static string StatementIdentity(SyntaxNode anchor)
    {
        return Digest(
            anchor.RawKind.ToString(CultureInfo.InvariantCulture),
            TokenDigest(anchor.DescendantTokens()));
    }

    private static string TokenDigest(IEnumerable<SyntaxToken> tokens)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            foreach (var token in tokens)
            {
                writer.Write(token.RawKind);
                writer.Write(token.ValueText);
            }
        }

        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }

    /// <summary>Hashes length-prefixed syntax identity components without delimiter ambiguity.</summary>
    internal static string Digest(params string[] components)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            foreach (var component in components)
            {
                writer.Write(component);
            }
        }

        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }
}
