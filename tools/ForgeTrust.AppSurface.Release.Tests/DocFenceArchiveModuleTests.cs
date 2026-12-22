using ForgeTrust.AppSurface.ReleaseContracts;

namespace ForgeTrust.AppSurface.Release.Tests;

public sealed class DocFenceArchiveModuleTests
{
    [Theory]
    [InlineData("/product/manuals/v/1.0.0", "docs/_fence-assets/likec4/viewer.js")]
    [InlineData("/", "_fence-assets/likec4/viewer.js")]
    public void BindsTheExactArchiveMemberToABrowserIntegrityValue(string mount, string member)
    {
        var digest = new string('a', 64);
        var actual = DocFenceArchiveModule.GetIntegrity(
            mount.TrimEnd('/') + "/" + member, mount, "likec4", "viewer",
            path => path == member ? digest : null);

        Assert.Equal("sha256-qqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqo=", actual);
    }

    [Theory]
    [InlineData(null, "likec4", "viewer")]
    [InlineData("/other/docs/_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    [InlineData("/mount/docs/_fence-assets/likec4/viewer.js", null, "viewer")]
    [InlineData("/mount/docs/_fence-assets/likec4/viewer.js", "likec4", null)]
    [InlineData("/mount/docs/_fence-assets/likec4/viewer.js", "likec4", "viewer/escape")]
    [InlineData("/mount/docs/_fence-assets/likec4/viewer.js", "likec4", "another")]
    [InlineData("/mount/docs/../_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    [InlineData("/mount/docs/./_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    [InlineData("/mount/docs//_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    [InlineData("/mount/docs%2F/_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    [InlineData("/mount/docs?/_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    [InlineData("/mount/docs#/_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    [InlineData("/mount/docs\\\\/_fence-assets/likec4/viewer.js", "likec4", "viewer")]
    public void RejectsSourcesOutsideTheBoundModuleNamespace(string? source, string? provider, string? asset)
    {
        Assert.Null(DocFenceArchiveModule.GetIntegrity(
            source, "/mount", provider, asset, _ => throw new InvalidOperationException("Invalid sources must not reach the inventory.")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("too-short")]
    [InlineData("xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    public void RejectsMissingOrInvalidManifestPins(string? digest)
    {
        Assert.Null(DocFenceArchiveModule.GetIntegrity(
            "/mount/docs/_fence-assets/likec4/viewer.js", "/mount", "likec4", "viewer", _ => digest));
    }

    [Fact]
    public void RejectsAnAssetMarkerBeyondTheRouteProtocolLimit()
    {
        var asset = new string('a', 129);

        Assert.Null(DocFenceArchiveModule.GetIntegrity(
            "/mount/docs/_fence-assets/likec4/" + asset + ".js", "/mount", "likec4", asset,
            _ => throw new InvalidOperationException("Oversized identifiers must not reach the inventory.")));
    }
}
