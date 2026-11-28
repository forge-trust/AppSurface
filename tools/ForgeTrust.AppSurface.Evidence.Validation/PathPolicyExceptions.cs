using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>
/// Parses repository path-policy exceptions and creates stable occurrence keys.
/// </summary>
internal sealed class PathPolicyExceptions
{
    internal const string RepositoryPath = "tests/ForgeTrust.AppSurface.Testing/path-policy-allowlist.yml";
    internal const string CompatibilityCategory = "DynamicUnderBasePath";

    private const string KeyPrefix = "path-policy-v1:";
    private const int KeyDigestLength = 64;

    private static readonly HashSet<string> AllowedFields = new(StringComparer.Ordinal)
    {
        "key",
        "category",
        "path",
        "reason",
        "expires"
    };

    private readonly ImmutableArray<PathPolicyException> _entries;

    private PathPolicyExceptions(ImmutableArray<PathPolicyException> entries)
    {
        _entries = entries;
    }

    /// <summary>
    /// Gets the validated exception entries in their source order.
    /// </summary>
    internal IReadOnlyList<PathPolicyException> Entries => _entries;

    /// <summary>
    /// Parses and validates the repository's YAML-like exception file.
    /// </summary>
    /// <param name="content">Exception file contents.</param>
    /// <returns>The validated exception entries.</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when an entry is malformed, incomplete, duplicated, or expired.
    /// </exception>
    internal static PathPolicyExceptions Parse(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        var entries = ImmutableArray.CreateBuilder<PathPolicyException>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        var currentStartLine = 0;

        foreach (var (line, lineNumber) in content
                     .Split('\n')
                     .Select((rawLine, index) => (Line: rawLine.TrimEnd('\r'), LineNumber: index + 1)))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (string.Equals(trimmed, "entries: []", StringComparison.Ordinal)
                || string.Equals(trimmed, "entries:", StringComparison.Ordinal))
            {
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                AddEntry(entries, keys, current, currentStartLine);
                current = new Dictionary<string, string>(StringComparer.Ordinal);
                currentStartLine = lineNumber;
                AddProperty(current, trimmed[2..]);
                continue;
            }

            AddProperty(current, trimmed);
        }

        AddEntry(entries, keys, current, currentStartLine);
        return new PathPolicyExceptions(entries.ToImmutable());
    }

    /// <summary>
    /// Creates a line-independent key for a source occurrence and its optional filesystem sink.
    /// </summary>
    /// <param name="category">Policy category, such as <c>DynamicUnderBasePath</c>.</param>
    /// <param name="repositoryPath">Slash-normalized repository-relative source path.</param>
    /// <param name="source">Syntax node that constructs the risky path value.</param>
    /// <param name="sink">Optional syntax node for the filesystem operation that consumes the value.</param>
    /// <param name="sinkBinding">Resolved filesystem method and path parameter, when present.</param>
    /// <returns>A versioned, delimiter-safe key derived from declaration, statement, and token structure.</returns>
    internal static string Key(string category, string repositoryPath, SyntaxNode source, SyntaxNode? sink = null,
        string? sinkBinding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentNullException.ThrowIfNull(source);

        var anchor = FindStructuralAnchor(source);
        var normalizedPath = repositoryPath.Replace('\\', '/');
        var sinkIdentity = sink is null ? string.Empty : Digest(TokenDigest(sink.DescendantTokens()),
            StatementIdentity(FindStructuralAnchor(sink)), sinkBinding ?? string.Empty);
        var digest = Digest(
            "appsurface-path-policy-exception-v1",
            category,
            normalizedPath,
            ContainingContextIdentity(source),
            DeclarationContextIdentity(source),
            StatementIdentity(anchor),
            TokenDigest(source.DescendantTokens()),
            sinkIdentity);

        return $"path-policy-v1:{digest}";
    }

    private static void AddProperty(Dictionary<string, string> current, string line)
    {
        var separatorIndex = line.IndexOf(':', StringComparison.Ordinal);
        if (separatorIndex <= 0)
        {
            throw new InvalidOperationException($"Invalid path-policy exception line '{line}'.");
        }

        var name = line[..separatorIndex].Trim();
        if (!AllowedFields.Contains(name))
        {
            throw new InvalidOperationException($"Unknown path-policy exception field '{name}'.");
        }

        if (!current.TryAdd(name, line[(separatorIndex + 1)..].Trim()))
        {
            throw new InvalidOperationException($"Duplicate path-policy exception field '{name}'.");
        }
    }

    private static void AddEntry(
        ImmutableArray<PathPolicyException>.Builder entries,
        HashSet<string> keys,
        Dictionary<string, string> current,
        int lineNumber)
    {
        if (current.Count == 0)
        {
            return;
        }

        var key = Require(current, "key", lineNumber);
        var category = Require(current, "category", lineNumber);
        var path = Require(current, "path", lineNumber);
        var reason = Require(current, "reason", lineNumber);
        if (!IsValidKey(key))
        {
            throw new InvalidOperationException($"Path-policy exception near line {lineNumber} must use a {KeyPrefix} key with {KeyDigestLength} lowercase hexadecimal characters.");
        }

        if (!IsValidRepositoryPath(path))
        {
            throw new InvalidOperationException($"Path-policy exception '{key}' must use a normalized repository-relative path (near line {lineNumber}).");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidOperationException($"Path-policy exception '{key}' must include a reason (near line {lineNumber}).");
        }

        if (current.TryGetValue("expires", out var expiresText))
        {
            if (!DateOnly.TryParseExact(expiresText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expires))
            {
                throw new InvalidOperationException($"Path-policy exception '{key}' has malformed expires value '{expiresText}'; use yyyy-MM-dd (near line {lineNumber}).");
            }

            if (expires < DateOnly.FromDateTime(DateTime.UtcNow))
            {
                throw new InvalidOperationException($"Path-policy exception '{key}' expired on {expires:yyyy-MM-dd} (near line {lineNumber}).");
            }
        }

        if (!keys.Add(key))
        {
            throw new InvalidOperationException($"Duplicate path-policy exception key '{key}' (near line {lineNumber}).");
        }

        entries.Add(new PathPolicyException(key, category, path.Replace('\\', '/'), reason));
    }

    private static bool IsValidKey(string key)
    {
        if (!key.StartsWith(KeyPrefix, StringComparison.Ordinal)
            || key.Length != KeyPrefix.Length + KeyDigestLength)
        {
            return false;
        }

        foreach (var character in key.AsSpan(KeyPrefix.Length))
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValidRepositoryPath(string path)
    {
        if (path.StartsWith("/", StringComparison.Ordinal)
            || path.Contains('\\')
            || IsDriveRooted(path))
        {
            return false;
        }

        return path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or ".."));
    }

    private static bool IsDriveRooted(string path)
    {
        return path.Length >= 2
            && path[1] == ':'
            && (path[0] is >= 'A' and <= 'Z' or >= 'a' and <= 'z');
    }

    private static string Require(Dictionary<string, string> current, string key, int lineNumber)
    {
        if (!current.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"Path-policy exception near line {lineNumber} must include {key}.");
        }

        return value;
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

    private static string Digest(params string[] components)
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

/// <summary>
/// Stores one validated path-policy exception.
/// </summary>
internal readonly record struct PathPolicyException(string Key, string Category, string Path, string Reason);
