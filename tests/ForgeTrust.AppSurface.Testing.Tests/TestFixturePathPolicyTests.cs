using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ForgeTrust.AppSurface.Testing.Tests;

public sealed class TestFixturePathPolicyTests
{
    private const string ValidExceptionKey = "path-policy-v1:0000000000000000000000000000000000000000000000000000000000000000";

    [Fact]
    public void TestSource_ShouldUseSharedHelperForDynamicUnderBasePathConstruction()
    {
        var repoRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var exceptionPath = TestPathUtils.PathUnder(repoRoot, PathPolicyExceptions.RepositoryPath.Split('/'));
        var exceptions = PathPolicyExceptions.Parse(File.ReadAllText(exceptionPath));
        var violations = TestPathPolicyScanner.ScanRepository(repoRoot);
        var unapproved = violations
            .Where(violation => !IsApproved(exceptions.Entries, violation, violations))
            .ToArray();
        var unresolved = FindUnresolvedKeys(exceptions.Entries, violations);

        Assert.True(
            unapproved.Length == 0 && unresolved.Length == 0,
            PathPolicyFailureFormatter.Format(unapproved, unresolved));
    }

    [Fact]
    public void Scanner_ShouldIgnoreCommentsStringsMultilineAndLiteralChildren()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string outputRelativePath)
                {
                    var comment = "Path.Join(root, outputRelativePath)";
                    // Path.Combine(root, outputRelativePath)
                    var literal = Path.Join(root, "docs", "README.md");
                    var multiline = Path.Join(
                        root,
                        outputRelativePath);
                }
            }
            """;

        var violations = TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source);

        var violation = Assert.Single(violations);
        Assert.Equal("outputRelativePath", violation.RiskyArgument);
        Assert.Equal(10, violation.Line);
    }

    [Fact]
    public void Scanner_ShouldFlagSlashNormalizedDynamicArguments()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string relativePath)
                {
                    var path = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
                }
            }
            """;

        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));

        Assert.Equal("DynamicUnderBasePath", violation.Kind);
        Assert.Equal("relativePath.Replace('/', Path.DirectorySeparatorChar)", violation.RiskyArgument);
    }

    [Fact]
    public void Scanner_ShouldFlagDynamicArgumentRegardlessOfName()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string fileName)
                {
                    var path = Path.Join(root, fileName);
                }
            }
            """;

        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));

        Assert.Equal("DynamicUnderBasePath", violation.Kind);
        Assert.Equal("fileName", violation.RiskyArgument);
    }

    [Fact]
    public void Scanner_ShouldFlagPathLikeMemberArguments()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, ManifestEntry entry)
                {
                    var path = Path.Combine(root, entry.Path);
                }
            }
            """;

        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));

        Assert.Equal("entry.Path", violation.RiskyArgument);
    }

    [Fact]
    public void Scanner_ShouldFlagInterpolatedPathLikeArguments()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string relativePath)
                {
                    var path = Path.Join(root, $"{relativePath}.md");
                }
            }
            """;

        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));

        Assert.Equal("$\"{relativePath}.md\"", violation.RiskyArgument);
    }

    [Fact]
    public void Scanner_ShouldFlagConcatenatedPathLikeArguments()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string prefix, string relativePath)
                {
                    var path = Path.Combine(root, prefix + relativePath);
                }
            }
            """;

        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));

        Assert.Equal("prefix + relativePath", violation.RiskyArgument);
    }

    [Fact]
    public void Scanner_ShouldFlagWrapperCallsWithPathLikeArguments()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string relativePath)
                {
                    var path = Path.Join(root, MakeSafe(relativePath));
                }
            }
            """;

        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));

        Assert.Equal("MakeSafe(relativePath)", violation.RiskyArgument);
    }

    [Fact]
    public void ExceptionKey_ShouldIgnoreLineShiftsAndTrivia()
    {
        const string firstSource = """
            public sealed class SampleTests
            {
                public void Test(string root, string relativePath)
                {
                    var path = Path.Join(root, relativePath);
                }
            }
            """;
        const string shiftedSource = """
            public sealed class SampleTests
            {

                public void Test(string root, string relativePath)
                {
                    // Moving a line or adding trivia does not change occurrence identity.
                    var path = Path.Join(root, relativePath);
                }
            }
            """;

        Assert.Equal(
            CreateExceptionKey(firstSource, "Sample.Tests/SampleTests.cs"),
            CreateExceptionKey(shiftedSource, "Sample.Tests/SampleTests.cs"));
    }

    [Fact]
    public void Scanner_ShouldRetainAmbiguousDuplicateOccurrences()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string relativePath)
                {
                    Path.Join(root, relativePath);
                    Path.Join(root, relativePath);
                }
            }
            """;

        var violations = TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source);
        Assert.Equal(2, violations.Length);
        var exceptions = PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{violations[0].Key}}
                category: DynamicUnderBasePath
                path: Sample.Tests/SampleTests.cs
                reason: intentional platform behavior
            """);

        Assert.Equal(violations[0].Key, violations[1].Key);
        Assert.False(IsApproved(exceptions.Entries, violations[0], violations));
        Assert.Equal([violations[0].Key], FindUnresolvedKeys(exceptions.Entries, violations));
    }

    [Fact]
    public void ExceptionKey_ShouldDistinguishIdenticalMethodsInDifferentContainingTypes()
    {
        const string source = """
            namespace Sample
            {
                public sealed class FirstTests
                {
                    public void Test(string root, string relativePath)
                    {
                        var path = Path.Join(root, relativePath);
                    }
                }

                public sealed class SecondTests
                {
                    public void Test(string root, string relativePath)
                    {
                        var path = Path.Join(root, relativePath);
                    }
                }
            }
            """;
        var invocations = CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .ToArray();

        Assert.Equal(2, invocations.Length);
        var firstKey = PathPolicyExceptions.Key(
            "DynamicUnderBasePath",
            "comparison.cs",
            invocations[0]);
        var secondKey = PathPolicyExceptions.Key(
            "DynamicUnderBasePath",
            "comparison.cs",
            invocations[1]);

        Assert.NotEqual(firstKey, secondKey);
    }

    [Fact]
    public void ExceptionKey_ShouldHashDelimitedComponentsUnambiguously()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string relativePath)
                {
                    var path = Path.Join(root, relativePath);
                }
            }
            """;
        var invocation = CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var sourceExpression = invocation.ArgumentList.Arguments[1].Expression;
        var firstKey = PathPolicyExceptions.Key(
            "Dynamic|UnderBasePath",
            "Sample.cs",
            sourceExpression,
            invocation);
        var secondKey = PathPolicyExceptions.Key(
            "Dynamic",
            "UnderBasePath|Sample.cs",
            sourceExpression,
            invocation);

        Assert.NotEqual(firstKey, secondKey);
    }

    [Fact]
    public void Scanner_ShouldUseDirectInvocationExceptionKey()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root, string relativePath)
                {
                    var path = Path.Join(root, relativePath);
                }
            }
            """;
        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));
        var invocation = CSharpSyntaxTree.ParseText(source).GetRoot()
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var expectedKey = PathPolicyExceptions.Key(
            "DynamicUnderBasePath",
            "Sample.Tests/SampleTests.cs",
            invocation);

        Assert.Equal(expectedKey, violation.Key);
    }

    [Fact]
    public void CompatibilityGuard_ShouldAcceptTheSemanticKeyAndLeaveProductionScopeToTheSemanticCheck()
    {
        const string source = """
            public sealed class SampleTests
            {
                public string Test(string root, string child) => Path.Join(root, child);
            }
            """;
        const string path = "Sample.Tests/SampleTests.cs";
        var violation = Assert.Single(TestPathPolicyScanner.ScanSource(path, source));
        var exceptions = PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{violation.SemanticKey}}
                category: Path.Join
                path: {{path}}
                reason: intentional platform behavior
              - key: {{ValidExceptionKey}}
                category: HandBuiltPath.Interpolation
                path: src/PlatformPath.cs
                reason: dedicated semantic policy scope
            """);

        Assert.True(IsApproved(exceptions.Entries, violation, [violation]));
        Assert.Empty(FindUnresolvedKeys(exceptions.Entries, [violation]));
    }

    [Fact]
    public void Exceptions_ShouldExposeMigratedEntryFields()
    {
        const string key = ValidExceptionKey;
        var exceptions = PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{key}}
                category: DynamicUnderBasePath
                path: Sample.Tests/SampleTests.cs
                reason: intentional platform behavior
            """);

        var exception = Assert.Single(exceptions.Entries);
        Assert.Equal(key, exception.Key);
        Assert.Equal("DynamicUnderBasePath", exception.Category);
        Assert.Equal("Sample.Tests/SampleTests.cs", exception.Path);
        Assert.Equal("intentional platform behavior", exception.Reason);
    }

    [Fact]
    public void Scanner_ShouldFlagPathLikeNoArgumentWrapperCalls()
    {
        const string source = """
            public sealed class SampleTests
            {
                public void Test(string root)
                {
                    var path = Path.Join(root, GetRelativePath());
                }
            }
            """;

        var violation = Assert.Single(TestPathPolicyScanner.ScanSource("Sample.Tests/SampleTests.cs", source));

        Assert.Equal("GetRelativePath()", violation.RiskyArgument);
    }

    [Fact]
    public void ScanRepository_ShouldIgnoreLocalDependencyCacheCopies()
    {
        var repositoryRoot = TestPathUtils.PathUnder(Path.GetTempPath(), "path-policy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cachedSource = TestPathUtils.PathUnder(
                repositoryRoot,
                ".pnpm-store",
                "v11",
                "projects",
                "cache",
                "Sample.Tests",
                "CachedTests.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(cachedSource)!);
            File.WriteAllText(
                cachedSource,
                """
                public sealed class CachedTests
                {
                    public void Test(string root, string relativePath)
                    {
                        var path = Path.Combine(root, relativePath);
                    }
                }
                """);

            Assert.Empty(TestPathPolicyScanner.ScanRepository(repositoryRoot));
        }
        finally
        {
            if (Directory.Exists(repositoryRoot))
            {
                Directory.Delete(repositoryRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void FailureFormatter_ShouldDescribeReplacementAndAllowlistFlow()
    {
        var violation = new PathPolicyViolation(
            "DynamicUnderBasePath",
            "Web/Sample.Tests/SampleTests.cs",
            42,
            17,
            "Path.Join",
            "outputRelativePath",
            "a dynamic relative path can be rooted or traverse outside the intended fixture root",
            "path-policy-v1:diagnostic");

        var message = PathPolicyFailureFormatter.Format([violation], []);

        Assert.Contains("Test fixture path policy violation: DynamicUnderBasePath", message, StringComparison.Ordinal);
        Assert.Contains("Web/Sample.Tests/SampleTests.cs:42:17", message, StringComparison.Ordinal);
        Assert.Contains("Risky argument: outputRelativePath", message, StringComparison.Ordinal);
        Assert.Contains("TestPathUtils.PathUnder(basePath, segments)", message, StringComparison.Ordinal);
        Assert.Contains("keep every child segment in order", message, StringComparison.Ordinal);
        Assert.Contains("CONTRIBUTING.md#filesystem-paths", message, StringComparison.Ordinal);
        Assert.Contains("path-policy-allowlist.yml", message, StringComparison.Ordinal);
    }

    [Fact]
    public void Allowlist_ShouldRequireReasonedEntries()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
            """));

        Assert.Contains("reason", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Allowlist_ShouldRejectExpiredEntries()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: intentional platform behavior
                expires: 2000-01-01
            """));

        Assert.Contains("expired", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Allowlist_ShouldRejectMalformedExpiresEntries()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: intentional platform behavior
                expires: 2026-13-40
            """));

        Assert.Contains("expires", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("yyyy-MM-dd", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Allowlist_ShouldReportStaleEntries()
    {
        var exceptions = PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: intentional platform behavior
            """);

        Assert.Equal(
            [ValidExceptionKey],
            FindUnresolvedKeys(exceptions.Entries, []));
    }

    [Fact]
    public void Exceptions_ShouldRejectDuplicateKeys()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: first reason
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: second reason
            """));

        Assert.Contains("Duplicate", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exceptions_ShouldRejectDuplicateAndUnknownFields()
    {
        var duplicateFieldError = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: intentional platform behavior
            """));
        var unknownFieldError = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: intentional platform behavior
                expire: 2030-01-01
            """));

        Assert.Contains("Duplicate", duplicateFieldError.Message, StringComparison.Ordinal);
        Assert.Contains("Unknown", unknownFieldError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Exceptions_ShouldRejectMalformedKeysAndRepositoryPaths()
    {
        var malformedKeyError = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            """
            entries:
              - key: path-policy-v1:short
                category: DynamicUnderBasePath
                path: Sample.cs
                reason: intentional platform behavior
            """));
        var invalidPathError = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: ../Sample.cs
                reason: intentional platform behavior
            """));
        var driveRootedPathError = Assert.Throws<InvalidOperationException>(() => PathPolicyExceptions.Parse(
            $$"""
            entries:
              - key: {{ValidExceptionKey}}
                category: DynamicUnderBasePath
                path: C:/Sample.cs
                reason: intentional platform behavior
            """));

        Assert.Contains("64 lowercase hexadecimal", malformedKeyError.Message, StringComparison.Ordinal);
        Assert.Contains("repository-relative", invalidPathError.Message, StringComparison.Ordinal);
        Assert.Contains("repository-relative", driveRootedPathError.Message, StringComparison.Ordinal);
    }

    private static string CreateExceptionKey(string source, string repositoryPath)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetRoot();
        var invocation = root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        return PathPolicyExceptions.Key("DynamicUnderBasePath", repositoryPath, invocation);
    }

    private static bool IsApproved(
        IReadOnlyList<PathPolicyException> exceptions,
        PathPolicyViolation violation,
        IEnumerable<PathPolicyViolation> violations)
    {
        return violations.Count(candidate =>
                string.Equals(candidate.Key, violation.Key, StringComparison.Ordinal)) == 1
            && exceptions.Count(exception =>
                exception.Path == violation.RelativePath
                && (exception.Category == violation.Kind && exception.Key == violation.Key
                    || exception.Category == violation.Invocation && exception.Key == violation.SemanticKey)) == 1;
    }

    private static string[] FindUnresolvedKeys(
        IReadOnlyList<PathPolicyException> exceptions,
        IEnumerable<PathPolicyViolation> violations)
    {
        var observed = violations.ToArray();
        return exceptions
            .Where(exception => exception.Category == PathPolicyExceptions.CompatibilityCategory)
            .Where(exception => observed.Count(violation =>
                string.Equals(violation.Key, exception.Key, StringComparison.Ordinal)
                && string.Equals(violation.Kind, exception.Category, StringComparison.Ordinal)
                && string.Equals(violation.RelativePath, exception.Path, StringComparison.Ordinal)) != 1)
            .Select(exception => exception.Key)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
    }
}

/// <summary>
/// Represents a detected violation of the test fixture path policy.
/// </summary>
/// <param name="Kind">Policy category for the violation, such as <c>DynamicUnderBasePath</c>.</param>
/// <param name="RelativePath">Repository-relative source file path containing the violation.</param>
/// <param name="Line">1-based source line for the risky argument.</param>
/// <param name="Column">1-based source column for the risky argument.</param>
/// <param name="Invocation">Path API invocation name, such as <c>Path.Join</c> or <c>Path.Combine</c>.</param>
/// <param name="RiskyArgument">Source text for the dynamic argument that may escape the intended base path.</param>
/// <param name="Reason">Human-readable explanation of why the pattern is blocked.</param>
/// <param name="Key">Line-independent exception key for this source occurrence.</param>
/// <param name="SemanticKey">The same occurrence's key for its specific bound path rule.</param>
internal sealed record PathPolicyViolation(
    string Kind,
    string RelativePath,
    int Line,
    int Column,
    string Invocation,
    string RiskyArgument,
    string Reason,
    string Key,
    string? SemanticKey = null);

/// <summary>
/// Scans C# test source files for dynamic path construction that can bypass a base directory.
/// </summary>
/// <remarks>
/// The scanner examines test source paths selected by <see cref="IsTestSourcePath" /> and classifies
/// <c>Path.Combine</c>/<c>Path.Join</c> calls through <see cref="ScanSource" />. Arguments after the first base segment
/// are considered risky when their expression names contain child path tokens such as <c>path</c>, <c>relative</c>,
/// <c>file</c>, <c>child</c>, or <c>segment</c>, or when they access a child <c>Name</c> member. This catches fixture
/// helpers that should use <c>TestPathUtils.PathUnder</c> because rooted later segments can discard the intended base.
/// </remarks>
internal static class TestPathPolicyScanner
{
    private static readonly string[] RiskyNameTokens =
    [
        "path",
        "relative",
        "file",
        "child",
        "segment"
    ];

    /// <summary>
    /// Scans repository test source files and returns policy violations ordered by path, line, and column.
    /// </summary>
    /// <param name="repositoryRoot">Repository root directory whose test source files should be scanned.</param>
    /// <returns>Detected <see cref="PathPolicyViolation" /> values ordered for stable failure output.</returns>
    /// <remarks>
    /// File reads are performed through <c>TestPathUtils.PathUnder</c>, so each enumerated repository-relative path is
    /// validated against <paramref name="repositoryRoot" /> before <see cref="File.ReadAllText(string)" /> is called.
    /// </remarks>
    internal static PathPolicyViolation[] ScanRepository(string repositoryRoot)
    {
        return Directory.EnumerateFiles(repositoryRoot, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/'))
            .Where(IsTestSourcePath)
            .SelectMany(relativePath => ScanSource(
                relativePath,
                File.ReadAllText(TestPathUtils.PathUnder(repositoryRoot, relativePath))))
            .OrderBy(violation => violation.RelativePath, StringComparer.Ordinal)
            .ThenBy(violation => violation.Line)
            .ThenBy(violation => violation.Column)
            .ToArray();
    }

    /// <summary>
    /// Parses one source file and classifies its path API invocations.
    /// </summary>
    /// <param name="relativePath">Repository-relative path used in emitted violation locations.</param>
    /// <param name="source">C# source text to scan.</param>
    /// <returns>Violations found in <paramref name="source" />.</returns>
    internal static PathPolicyViolation[] ScanSource(string relativePath, string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var root = tree.GetRoot();
        return root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Select(invocation => ClassifyInvocation(relativePath, tree, invocation))
            .Where(violation => violation is not null)
            .Select(violation => violation!)
            .ToArray();
    }

    private static PathPolicyViolation? ClassifyInvocation(
        string relativePath,
        SyntaxTree tree,
        InvocationExpressionSyntax invocation)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess
            || memberAccess.Name.Identifier.ValueText is not ("Combine" or "Join")
            || !IsSystemPathExpression(memberAccess.Expression)
            || invocation.ArgumentList.Arguments.Count < 2)
        {
            return null;
        }

        foreach (var argument in invocation.ArgumentList.Arguments.Skip(1))
        {
            if (IsLiteralPathSegment(argument.Expression))
            {
                continue;
            }

            var riskyArgument = GetRiskyArgument(argument.Expression);
            if (riskyArgument is null)
            {
                continue;
            }

            var lineSpan = tree.GetLineSpan(argument.Span);
            var rule = $"Path.{memberAccess.Name.Identifier.ValueText}";
            return new PathPolicyViolation(
                PathPolicyExceptions.CompatibilityCategory,
                relativePath,
                lineSpan.StartLinePosition.Line + 1,
                lineSpan.StartLinePosition.Character + 1,
                rule,
                riskyArgument,
                "a dynamic relative path can be rooted or traverse outside the intended fixture root",
                PathPolicyExceptions.Key(PathPolicyExceptions.CompatibilityCategory, relativePath, invocation),
                PathPolicyExceptions.Key(rule, relativePath, invocation));
        }

        return null;
    }

    private static bool IsTestSourcePath(string relativePath)
    {
        var normalized = "/" + relativePath.Replace('\\', '/');
        return !normalized.Contains("/bin/", StringComparison.Ordinal)
            && !normalized.Contains("/obj/", StringComparison.Ordinal)
            && !normalized.Contains("/.git/", StringComparison.Ordinal)
            && !normalized.Contains("/.gstack/", StringComparison.Ordinal)
            && !normalized.Contains("/.pnpm-store/", StringComparison.Ordinal)
            && (normalized.Contains(".Tests/", StringComparison.Ordinal)
                || normalized.Contains("/IntegrationTests/", StringComparison.Ordinal)
                || normalized.Contains("/tests/", StringComparison.Ordinal)
                || Path.GetFileName(relativePath).EndsWith("Tests.cs", StringComparison.Ordinal));
    }

    private static bool IsSystemPathExpression(ExpressionSyntax expression)
    {
        var text = expression.ToString();
        return string.Equals(text, "Path", StringComparison.Ordinal)
            || string.Equals(text, "System.IO.Path", StringComparison.Ordinal)
            || text.EndsWith(".Path", StringComparison.Ordinal);
    }

    private static bool IsLiteralPathSegment(ExpressionSyntax expression)
    {
        return expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression);
    }

    private static string? GetRiskyArgument(ExpressionSyntax expression)
    {
        return ContainsRiskyExpression(expression)
            ? expression.ToString()
            : null;
    }

    private static bool IsRiskyName(string name)
    {
        return RiskyNameTokens.Any(token => name.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ContainsRiskyExpression(ExpressionSyntax expression)
    {
        return expression switch
        {
            IdentifierNameSyntax identifier => IsRiskyName(identifier.Identifier.ValueText),
            MemberAccessExpressionSyntax memberAccess => ContainsRiskyMemberAccess(memberAccess),
            InvocationExpressionSyntax invocation => ContainsRiskyInvocation(invocation),
            InterpolatedStringExpressionSyntax interpolated => interpolated.Contents
                .OfType<InterpolationSyntax>()
                .Any(interpolation => ContainsRiskyExpression(interpolation.Expression)),
            BinaryExpressionSyntax binary => ContainsRiskyExpression(binary.Left) || ContainsRiskyExpression(binary.Right),
            ConditionalExpressionSyntax conditional => ContainsRiskyExpression(conditional.WhenTrue) || ContainsRiskyExpression(conditional.WhenFalse),
            ParenthesizedExpressionSyntax parenthesized => ContainsRiskyExpression(parenthesized.Expression),
            CastExpressionSyntax cast => ContainsRiskyExpression(cast.Expression),
            ElementAccessExpressionSyntax elementAccess => ContainsRiskyExpression(elementAccess.Expression)
                || elementAccess.ArgumentList.Arguments.Any(argument => ContainsRiskyExpression(argument.Expression)),
            _ => false
        };
    }

    private static bool ContainsRiskyMemberAccess(MemberAccessExpressionSyntax memberAccess)
    {
        var memberName = memberAccess.Name.Identifier.ValueText;
        if (IsRiskyName(memberName)
            || string.Equals(memberName, "Name", StringComparison.Ordinal))
        {
            return true;
        }

        return !IsSystemPathExpression(memberAccess.Expression)
            && ContainsRiskyExpression(memberAccess.Expression);
    }

    private static bool ContainsRiskyInvocation(InvocationExpressionSyntax invocation)
    {
        var invocationNameIsRisky = invocation.Expression switch
        {
            IdentifierNameSyntax identifier => IsRiskyName(identifier.Identifier.ValueText),
            MemberAccessExpressionSyntax memberAccess => !IsSystemPathExpression(memberAccess.Expression)
                && IsRiskyName(memberAccess.Name.Identifier.ValueText),
            _ => false
        };
        var receiverIsRisky = invocation.Expression is MemberAccessExpressionSyntax receiverAccess
            && !IsSystemPathExpression(receiverAccess.Expression)
            && ContainsRiskyExpression(receiverAccess.Expression);

        return invocationNameIsRisky
            || receiverIsRisky
            || invocation.ArgumentList.Arguments.Any(argument => ContainsRiskyExpression(argument.Expression));
    }

}

/// <summary>
/// Formats test fixture path policy failures into human-readable diagnostics for test output.
/// </summary>
/// <remarks>
/// The output is a multi-line string separated with <see cref="Environment.NewLine" />. It lists the shared helpers
/// first, then emits one block per <see cref="PathPolicyViolation" /> containing the kind, file
/// location, invocation, risky argument, reason, allowlist instructions, and allowlist key. Unresolved allowlist entries
/// are listed when their key is stale or ambiguous. Callers should treat the result as a diagnostic for assertion messages and logs.
/// </remarks>
internal static class PathPolicyFailureFormatter
{
    /// <summary>
    /// Formats violations and stale or ambiguous allowlist keys into a multi-line diagnostic string.
    /// </summary>
    /// <param name="violations">Detected path policy violations to describe.</param>
    /// <param name="unresolvedKeys">Allowlist keys that do not resolve to exactly one active violation.</param>
    /// <returns>
    /// An empty string when both collections are empty; otherwise a newline-separated diagnostic containing header
    /// guidance, per-violation details, and unresolved allowlist entries.
    /// </returns>
    internal static string Format(
        IReadOnlyCollection<PathPolicyViolation> violations,
        IReadOnlyCollection<string> unresolvedKeys)
    {
        if (violations.Count == 0 && unresolvedKeys.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            "Test fixture path policy failed.",
            "For full fixture paths, use TestPathUtils.PathUnder(basePath, segments) and keep every child segment in order, including literals.",
            "For a validated relative fixture path, use TestPathUtils.RelativePath(segments).",
            "Docs: CONTRIBUTING.md#filesystem-paths"
        };

        foreach (var violation in violations)
        {
            lines.Add(string.Empty);
            lines.Add($"Test fixture path policy violation: {violation.Kind}");
            lines.Add($"File: {violation.RelativePath}:{violation.Line}:{violation.Column}");
            lines.Add($"Invocation: {violation.Invocation}");
            lines.Add($"Risky argument: {violation.RiskyArgument}");
            lines.Add($"Why: {violation.Reason}.");
            lines.Add("Intentional exception: add a reasoned entry to tests/ForgeTrust.AppSurface.Testing/path-policy-allowlist.yml.");
            lines.Add($"Allowlist key: {violation.Key}");
        }

        foreach (var unresolvedKey in unresolvedKeys)
        {
            lines.Add(string.Empty);
            lines.Add($"Unresolved allowlist entry (stale or ambiguous): {unresolvedKey}");
        }

        return string.Join(Environment.NewLine, lines);
    }
}
