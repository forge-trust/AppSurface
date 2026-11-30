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
/// <param name="Statement">Digest of the nearest statement or initializer around the source.</param>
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

    /// <summary>Normalizes only the node tokens and nearest statement, including for a filesystem sink.</summary>
    internal static (string Tokens, string Statement) Site(SyntaxNode node)
        => (TokenDigest(node.DescendantTokens()), StatementIdentity(FindStructuralAnchor(node)));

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
