using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class LocalEvidenceSdkIdentityTests
{
    [Fact]
    public void SelectedSdkIdentity_IgnoresUnrelatedInstalledSdks()
    {
        var before = SdkReport();
        var after = before.Replace("10.0.301 [other]", "9.0.100 [another]\n  11.0.100 [other]", StringComparison.Ordinal);

        Assert.Equal(IdentityDigest(before), IdentityDigest(after));
    }

    [Theory]
    [InlineData("Version: 10.0.402", "Version: 10.0.403")]
    [InlineData("Workload version: 10.0.400-manifests.abc", "Workload version: 10.0.400-manifests.def")]
    [InlineData("Manifest Version: 10.0.1/10.0.400", "Manifest Version: 10.0.2/10.0.400")]
    public void SelectedSdkIdentity_ChangesWithSelectedSdkOrWorkload(string previous, string replacement)
    {
        var before = SdkReport();
        var after = before.Replace(previous, replacement, StringComparison.Ordinal);

        Assert.NotEqual(IdentityDigest(before), IdentityDigest(after));
    }

    [Fact]
    public void SelectedSdkIdentity_RequiresASelectedSdk()
    {
        Assert.Null(LocalEvidenceInputFingerprint.ReadSdkIdentity("""
            Host:
              Version: 10.0.13
            .NET SDKs installed:
              10.0.402 [inventory-only]
            """));
    }

    [Theory]
    [InlineData("Version: 10.0.402", "Version: ")]
    [InlineData("Runtime Environment:", "Other Environment:")]
    [InlineData("Base Path:", "Other Path:")]
    public void SelectedSdkIdentity_RejectsAnIncompleteReport(string previous, string replacement)
    {
        var report = SdkReport().Replace(previous, replacement, StringComparison.Ordinal);

        Assert.Null(LocalEvidenceInputFingerprint.ReadSdkIdentity(report));
    }

    [Fact]
    public void SelectedSdkIdentity_RejectsAnUnrootedSdkPath()
    {
        var report = $"""
            .NET SDK:
             Version: 10.0.402

            Runtime Environment:
             Base Path: sdk{Path.DirectorySeparatorChar}10.0.402
            """;

        Assert.Null(LocalEvidenceInputFingerprint.ReadSdkIdentity(report));
    }

    [Fact]
    public void SelectedSdkIdentity_AcceptsReportsWithoutAWorkloadSection()
    {
        var report = SdkReport();
        var start = report.IndexOf(".NET workloads installed:", StringComparison.Ordinal);
        var end = report.IndexOf("Host:", start, StringComparison.Ordinal);

        var identity = LocalEvidenceInputFingerprint.ReadSdkIdentity(report.Remove(start, end - start));

        Assert.NotNull(identity);
        Assert.Empty(identity.InstalledWorkloads);
    }

    [Fact]
    public void SelectedSdkIdentity_KeepsReportedWorkloadProvenance()
    {
        string[] provenance = ["Installation Source: SDK 10.0.400", "Manifest Path: installed.xml",
            "Install Type: FileBased", "Workload version: 10.0.400.2"];
        var report = SdkReport().Replace("Host:", string.Join('\n', provenance) + "\n\nHost:", StringComparison.Ordinal);

        var identity = LocalEvidenceInputFingerprint.ReadSdkIdentity(report);

        Assert.NotNull(identity);
        Assert.Equal(new[] { "[wasm-tools]", "Manifest Version: 10.0.1/10.0.400" }.Concat(provenance),
            identity.InstalledWorkloads);
    }

    private static string IdentityDigest(string report)
    {
        var identity = LocalEvidenceInputFingerprint.ReadSdkIdentity(report);
        Assert.NotNull(identity);
        return EvidenceDigest.CanonicalSha256(identity);
    }

    private static string SdkReport()
    {
        var sdk = TestPathUtils.PathUnder(Path.GetTempPath(), "dotnet", "sdk", "10.0.402");
        return $"""
            .NET SDK:
             Version: 10.0.402
             Workload version: 10.0.400-manifests.abc

            Runtime Environment:
             Base Path: {sdk}{Path.DirectorySeparatorChar}

            .NET workloads installed:
             [wasm-tools]
               Manifest Version: 10.0.1/10.0.400

            Host:
              Version: 10.0.13

            .NET SDKs installed:
              10.0.301 [other]
              10.0.402 [selected]
            """;
    }
}
