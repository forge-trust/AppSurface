using System.Text;

namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class SocialCardAuditBoundsTests
{
    [Theory]
    [InlineData("<div data-rw-auth-state='anonymous' class='card'></div>")]
    [InlineData("<div data-rw-auth-helper='auth-view'>Public content</div>")]
    [InlineData("<div title=\" data-rw-auth-state='allowed'\">Text</div>")]
    [InlineData("")]
    public void BoundedAudit_AllowsSafeText(string text)
    {
        ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
            Encoding.UTF8.GetBytes(text), "social card", "/card", CancellationToken.None);
    }

    [Theory]
    [InlineData("<div data-rw-auth-state='allowed'></div>", "auth-private-content")]
    [InlineData("<div DATA-RW-AUTH-OUTCOME=Allowed></div>", "auth-unsafe-metadata")]
    [InlineData("<div data-rw-auth-reason='secret'></div>", "auth-diagnostics")]
    [InlineData("&lt;div data-rw-auth-state=&quot;allowed&quot;&gt;", "auth-private-content")]
    [InlineData("\\u003Cdiv data-rw-auth-state=\\u0022allowed\\u0022\\u003E", "auth-private-content")]
    [InlineData("\\u0026lt;div data-rw-auth-state=\\u0026quot;allowed\\u0026quot;\\u0026gt;", "auth-private-content")]
    [InlineData("<div class='appsurface-dev-auth-marker'></div>", "auth-artifact-leak")]
    public void BoundedAudit_RejectsTheSameRepresentationsAsTheOrdinaryAudit(string text, string reason)
    {
        var exception = Assert.Throws<ExportValidationException>(() =>
            ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
                Encoding.UTF8.GetBytes(text), "social card", "/card", CancellationToken.None));
        var diagnostic = Assert.Single(exception.Diagnostics);
        Assert.Equal(ExportAuthArtifactAuditor.DiagnosticCode, diagnostic.Code);
        Assert.Equal("/card", diagnostic.Route);
        Assert.Contains($"[{reason}]", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BoundedAudit_PreservesPriorityAndHelperDetails()
    {
        const string text = "<div data-rw-auth-policy='secret'></div>"
            + "<div data-rw-auth-helper='auth-view' data-rw-auth-export-violation='auth-missing-fallback'></div>";
        var exception = Assert.Throws<ExportValidationException>(() =>
            ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
                Encoding.UTF8.GetBytes(text), "social card", "/card", CancellationToken.None));
        var diagnostic = Assert.Single(exception.Diagnostics);
        Assert.Contains("[auth-missing-fallback]", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Helper: auth-view", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<div data-rw-auth-state='allowed' data-rw-auth-outcome='x' data-rw-auth-policy='x'>", "auth-diagnostics")]
    [InlineData("<div data-rw-auth-state='allowed' data-rw-auth-outcome='x'>", "auth-unsafe-metadata")]
    [InlineData(" data-rw-auth-export-violation='unknown'", "auth-artifact-leak")]
    [InlineData("<div data-rw-auth-export-violation='auth-private-content'", "auth-private-content")]
    [InlineData("<div class='card' data-rw-auth-export-violation='auth-private-content'>", "auth-private-content")]
    public void BoundedAudit_PreservesDiagnosticPriorityWithoutAHelper(string text, string reason)
    {
        var exception = Assert.Throws<ExportValidationException>(() =>
            ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
                Encoding.UTF8.GetBytes(text), "social card", "/card", CancellationToken.None));
        var diagnostic = Assert.Single(exception.Diagnostics);
        Assert.Contains($"[{reason}]", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Helper:", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BoundedAudit_ExaminesFallbackAndDeclaredEncodings()
    {
        var text = "<div data-rw-auth-state='allowed'></div>";
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, Encoding.Latin1 })
        {
            var exception = Assert.Throws<ExportValidationException>(() =>
                ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
                    encoding.GetBytes(text), "social card", "/card", CancellationToken.None, encoding));
            Assert.Contains("[auth-private-content]", Assert.Single(exception.Diagnostics).Message, StringComparison.Ordinal);
        }

        Assert.Throws<ExportValidationException>(() => ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
            Encoding.Unicode.GetBytes(text), "social card", "/card", CancellationToken.None));
    }

    [Fact]
    public void BoundedAudit_RejectsOversizedAndCanceledWorkBeforeDecoding()
    {
        var oversized = new byte[ExportAuthArtifactAuditor.MaxBoundedTextBytes + 1];
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
                oversized, "social card", "/card", CancellationToken.None));
        Assert.Contains("audit limit", exception.Message, StringComparison.Ordinal);
        Assert.Throws<OperationCanceledException>(() => ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
            oversized, "social card", "/card", new CancellationToken(canceled: true)));
    }

    [Fact]
    public void BoundedAudit_FindsViolationsAfterManyOrdinaryAttributes()
    {
        var text = string.Concat(Enumerable.Repeat("<div class='card' title='public'></div>", 10_000))
            + "<div data-rw-auth-outcome='allowed'></div>";
        var exception = Assert.Throws<ExportValidationException>(() =>
            ExportAuthArtifactAuditor.ValidateBoundedTextArtifactBytes(
                Encoding.UTF8.GetBytes(text), "social card", "/card", CancellationToken.None));
        Assert.Contains("[auth-unsafe-metadata]", Assert.Single(exception.Diagnostics).Message, StringComparison.Ordinal);
    }
}
