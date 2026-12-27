using System.Text;
using AngleSharp.Html.Parser;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.Extensions.Logging.Abstractions;
using TextMateSharp.Grammars;

namespace ForgeTrust.AppSurface.Docs.Tests;

public class TextMateSharpAppSurfaceDocsCodeHighlighterTests
{
    private readonly TextMateSharpAppSurfaceDocsCodeHighlighter _highlighter = new(
        new AppSurfaceDocsCodeLanguageCatalog(),
        NullLogger<TextMateSharpAppSurfaceDocsCodeHighlighter>.Instance);

    [Fact]
    public void Highlight_ShouldRenderCSharpWithTokenSpans()
    {
        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(
            "public sealed class Demo { public string Name { get; init; } = \"AppSurfaceDocs\"; }",
            "cs"));

        Assert.True(result.IsHighlighted);
        Assert.Equal("csharp", result.NormalizedLanguage);
        Assert.Contains("doc-code doc-code--highlighted doc-code--language-csharp language-csharp", result.Html);
        Assert.Contains("language-csharp\" data-doc-code-language=\"C#\"><code>", result.Html);
        Assert.DoesNotContain("doc-code__language", result.Html);
        Assert.Contains("doc-token doc-token--keyword", result.Html);
        Assert.Contains("AppSurfaceDocs", result.Html);
    }

    [Theory]
    [InlineData("bash", "Bash", "dotnet run")]
    [InlineData("csharp", "C#", "[HttpPost]")]
    [InlineData("cs", "C#", "public class Demo { }")]
    [InlineData("razor", "Razor", "<div data-value=\"1\"></div>")]
    [InlineData("json", "JSON", "{\"enabled\": true}")]
    [InlineData("yaml", "YAML", "enabled: true")]
    [InlineData("text", "Plain text", "literal line")]
    [InlineData("plain", "Plain text", "literal line")]
    public void Highlight_ShouldKeepLanguageLabelOutOfRenderedCodeText(
        string language,
        string expectedLabel,
        string code)
    {
        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(code, language));
        var document = new HtmlParser().ParseDocument(result.Html);
        var pre = document.QuerySelector("pre");

        Assert.NotNull(pre);
        Assert.Equal(expectedLabel, pre.GetAttribute("data-doc-code-language"));
        Assert.Equal(code, pre.TextContent);
        Assert.DoesNotContain("doc-code__language", result.Html);
        Assert.DoesNotContain(expectedLabel, pre.TextContent, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("xml", "<!-- 🪐 & <tag> -->\n<name>東京</name>")]
    [InlineData("css", "/* 🪐 & <tag> */\n.title { color: red; }")]
    [InlineData("js", "// 🪐 & <tag>\nconst café = 42;")]
    public void Highlight_ShouldPreserveUnicodeAndMarkupAcrossTokenBoundaries(string language, string code)
    {
        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(code, language));

        Assert.True(result.IsHighlighted);
        var document = new HtmlParser().ParseDocument(result.Html);
        var block = Assert.Single(document.QuerySelectorAll("pre code"));
        Assert.Equal(code, block.TextContent);
        Assert.NotNull(block.QuerySelector(".doc-token--comment"));
        Assert.Null(block.QuerySelector("tag"));
    }

    [Fact]
    public void Highlight_ShouldRenderUnknownLanguageAsEscapedPlainText()
    {
        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(
            "<script>alert('x')</script>",
            "madeup"));

        Assert.False(result.IsHighlighted);
        Assert.Equal("unknown", result.NormalizedLanguage);
        Assert.Contains("doc-code doc-code--plain doc-code--language-unknown language-madeup", result.Html);
        Assert.Contains("&lt;script&gt;alert(&#39;x&#39;)&lt;/script&gt;", result.Html);
        Assert.DoesNotContain("<script>", result.Html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Highlight_ShouldNotCopyMaliciousLanguageIntoClassAttribute()
    {
        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(
            "safe",
            "\"><script>"));

        Assert.False(result.IsHighlighted);
        Assert.Contains("doc-code--language-unknown language-plaintext", result.Html);
        Assert.DoesNotContain("script", GetPreClassAttribute(result.Html), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Highlight_ShouldRenderNoLanguageAsPlainText()
    {
        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock("plain <b>code</b>", null));

        Assert.False(result.IsHighlighted);
        Assert.Equal("plaintext", result.NormalizedLanguage);
        Assert.Contains("doc-code--language-plaintext language-plaintext", result.Html);
        Assert.Contains("plain &lt;b&gt;code&lt;/b&gt;", result.Html);
    }

    [Fact]
    public void Highlight_ShouldTreatNullCodeAsEmptyPlainText()
    {
        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(null, "plaintext"));

        Assert.False(result.IsHighlighted);
        Assert.Equal("plaintext", result.NormalizedLanguage);
        Assert.Contains("doc-code--plain doc-code--language-plaintext language-plaintext", result.Html);
        Assert.EndsWith("<code></code></pre>", result.Html, StringComparison.Ordinal);
    }

    [Fact]
    public void Highlight_ShouldRenderOversizedBlockAsPlainText()
    {
        var code = new string('x', TextMateSharpAppSurfaceDocsCodeHighlighter.MaxHighlightedCodeBlockCharacters + 1);

        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(code, "csharp"));

        Assert.False(result.IsHighlighted);
        Assert.Equal("csharp", result.NormalizedLanguage);
        Assert.Contains("doc-code--plain doc-code--language-csharp language-csharp", result.Html);
        Assert.DoesNotContain("doc-token", result.Html);
    }

    [Fact]
    public void Highlight_ShouldRenderKnownLanguageWithoutGrammarAsPlainText()
    {
        var highlighter = new TextMateSharpAppSurfaceDocsCodeHighlighter(
            new AppSurfaceDocsCodeLanguageCatalog(),
            NullLogger<TextMateSharpAppSurfaceDocsCodeHighlighter>.Instance,
            _ => null);

        var result = highlighter.Highlight(new AppSurfaceDocsCodeBlock("@page", "csharp"));

        Assert.False(result.IsHighlighted);
        Assert.Equal("csharp", result.NormalizedLanguage);
        Assert.Contains("doc-code--plain doc-code--language-csharp language-csharp", result.Html);
        Assert.Contains("@page", result.Html);
    }

    [Fact]
    public void Highlight_ShouldApplyLineLimitBeforeNormalizingCarriageReturns()
    {
        var code = string.Join('\r', Enumerable.Repeat("x", TextMateSharpAppSurfaceDocsCodeHighlighter.MaxHighlightedCodeBlockLines + 1));

        var result = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(code, "csharp"));

        Assert.False(result.IsHighlighted);
        Assert.Equal("csharp", result.NormalizedLanguage);
        Assert.DoesNotContain("doc-token", result.Html);
    }

    [Fact]
    public void Highlight_ShouldApplyLineLimitWithoutDoubleCountingCrLf()
    {
        var atLimit = string.Join("\r\n", Enumerable.Repeat("x", TextMateSharpAppSurfaceDocsCodeHighlighter.MaxHighlightedCodeBlockLines));
        var atLimitResult = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(atLimit, "csharp"));

        Assert.True(atLimitResult.IsHighlighted);
        Assert.Equal("csharp", atLimitResult.NormalizedLanguage);
        Assert.Contains("x\nx", atLimitResult.Html);

        var overLimit = string.Join("\r\n", Enumerable.Repeat("x", TextMateSharpAppSurfaceDocsCodeHighlighter.MaxHighlightedCodeBlockLines + 1));
        var overLimitResult = _highlighter.Highlight(new AppSurfaceDocsCodeBlock(overLimit, "csharp"));

        Assert.False(overLimitResult.IsHighlighted);
        Assert.Equal("csharp", overLimitResult.NormalizedLanguage);
        Assert.Contains("x\nx", overLimitResult.Html);
    }

    [Fact]
    public void Highlight_ShouldReuseCachedGrammarAcrossRepeatedBlocks()
    {
        _highlighter.Highlight(new AppSurfaceDocsCodeBlock("public class One { }", "csharp"));
        _highlighter.Highlight(new AppSurfaceDocsCodeBlock("public class Two { }", "cs"));

        Assert.Equal(1, _highlighter.CachedGrammarCount);
    }

    [Fact]
    public void LoadGrammar_ShouldReturnNull_WhenTextMateLanguageIdIsMissing()
    {
        var language = new AppSurfaceDocsCodeLanguage(
            "custom",
            "custom",
            "Custom",
            TextMateLanguageId: null,
            IsKnown: true,
            IsPlainText: false);

        Assert.Null(_highlighter.LoadGrammar(language));
    }

    [Fact]
    public void LoadGrammar_ShouldReturnNull_WhenTextMateScopeIsUnknown()
    {
        var language = new AppSurfaceDocsCodeLanguage(
            "custom",
            "custom",
            "Custom",
            "not-a-textmate-language",
            IsKnown: true,
            IsPlainText: false);

        Assert.Null(_highlighter.LoadGrammar(language));
    }

    [Fact]
    public void AppendTokens_ShouldEscapeUntokenizedLines()
    {
        var builder = new StringBuilder();

        TextMateSharpAppSurfaceDocsCodeHighlighter.AppendTokens(builder, "<empty>", []);

        Assert.Equal("&lt;empty&gt;", builder.ToString());
    }

    [Fact]
    public void AppendTokens_ShouldPreserveGapsAndTrailingText()
    {
        var builder = new StringBuilder();
        IToken[] tokens =
        [
            new TestToken(2, 5, ["string.quoted"]),
            new TestToken(7, 9, ["source.operator"])
        ];

        TextMateSharpAppSurfaceDocsCodeHighlighter.AppendTokens(builder, "ab<cde>fg&", tokens);

        Assert.Equal(
            "ab<span class=\"doc-token doc-token--string\">&lt;cd</span>e&gt;<span class=\"doc-token doc-token--operator\">fg</span>&amp;",
            builder.ToString());
    }

    [Theory]
    [InlineData("markup.deleted.diff", "deleted")]
    [InlineData("markup.inserted.diff", "inserted")]
    [InlineData("keyword.operator.assignment", "keyword")]
    [InlineData("source.unknown", null)]
    public void ResolveTokenClass_ShouldMapDiffAndFallbackScopes(string scope, string? expected)
    {
        Assert.Equal(expected, TextMateSharpAppSurfaceDocsCodeHighlighter.ResolveTokenClass([scope]));
    }

    private static string GetPreClassAttribute(string html)
    {
        const string prefix = "<pre class=\"";
        var start = html.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += prefix.Length;
        var end = html.IndexOf('"', start);
        Assert.True(end > start);
        return html[start..end];
    }

    private sealed class TestToken : IToken
    {
        public TestToken(int startIndex, int endIndex, IEnumerable<string> scopes)
        {
            StartIndex = startIndex;
            EndIndex = endIndex;
            Scopes = scopes.ToList();
        }

        public int StartIndex { get; set; }

        public int EndIndex { get; }

        public int Length => EndIndex - StartIndex;

        public List<string> Scopes { get; }
    }
}
