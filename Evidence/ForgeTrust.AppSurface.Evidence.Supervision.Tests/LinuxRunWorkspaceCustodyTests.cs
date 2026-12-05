using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests detached custody inventory decisions without constructing a native custody holder.</summary>
public sealed class LinuxRunWorkspaceCustodyTests
{
    [Theory]
    [InlineData("evidence-plan.json", (int)LinuxCustodyNodeKind.Plan)]
    [InlineData("evidence-manifest.json", (int)LinuxCustodyNodeKind.Manifest)]
    [InlineData("evidence-summary.json", (int)LinuxCustodyNodeKind.Summary)]
    public void FixedEvidenceNamesMapToTheirClosedCustodyRoles(string name, int expectedKind) =>
        Assert.Equal((LinuxCustodyNodeKind)expectedKind, LinuxRunWorkspace.KindForEvidenceName(name));

    [Theory]
    [InlineData("canary")]
    [InlineData("Evidence-plan.json")]
    [InlineData("../evidence-plan.json")]
    [InlineData(null)]
    public void UnknownEvidenceNamesRejectWithoutEcho(string? name)
    {
        var error = Assert.Throws<EvidenceAdmissionException>(() => LinuxRunWorkspace.KindForEvidenceName(name));

        Assert.Equal("ASEVD402", error.Code);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("canary", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CustodyInventoriesIgnoreEnumerationOrderButRequireExactNamesAndMultiplicity()
    {
        Assert.True(LinuxRunWorkspace.CustodyInventoriesMatch(
            ["raw-results", "worker", "output"], ["output", "raw-results", "worker"]));
        Assert.True(LinuxRunWorkspace.CustodyInventoriesMatch([], []));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(["worker"], ["worker", "output"]));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(["worker", "output"], ["worker"]));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(
            ["worker", "output"], ["worker", "raw-results"]));
        Assert.False(LinuxRunWorkspace.CustodyInventoriesMatch(
            ["worker", "worker"], ["worker", "output"]));
    }
}
