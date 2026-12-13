using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed class LocalEvidenceSdkIdentityTests
{
    private const string CoreRuntimeName = "Microsoft.NETCore.App";
    private const string AspNetRuntimeName = "Microsoft.AspNetCore.App";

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
    [InlineData("Version: 10.0.13", "Version: 10.0.16")]
    [InlineData("Architecture: arm64", "Architecture: x64")]
    [InlineData("Commit: 4099f83977", "Commit: 52d87c9049")]
    [InlineData("Microsoft.NETCore.App 10.0.13", "Microsoft.NETCore.App 10.0.16")]
    [InlineData("Microsoft.AspNetCore.App 10.0.13", "Microsoft.AspNetCore.App 10.0.16")]
    public void SelectedSdkIdentity_ChangesWithSdkWorkloadHostOrRuntime(string previous, string replacement)
    {
        var before = SdkReport();
        var after = before.Replace(previous, replacement, StringComparison.Ordinal);

        Assert.NotEqual(IdentityDigest(before), IdentityDigest(after));
    }

    [Fact]
    public void SelectedSdkIdentity_RequiresASelectedSdk()
    {
        Assert.Null(DotnetToolchainReport.ReadIdentity("""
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
    [InlineData("Host:", "Other Host:")]
    [InlineData("Version: 10.0.13", "Version: ")]
    [InlineData("Version: 10.0.13", "Version: unavailable")]
    [InlineData("Version: 10.0.13", "Version: 10.0.13+build+extra")]
    [InlineData(".NET runtimes installed:", ".NET runtime inventory unavailable:")]
    [InlineData("Microsoft.NETCore.App", "Other.Framework")]
    public void SelectedSdkIdentity_RejectsAnIncompleteReport(string previous, string replacement)
    {
        var report = SdkReport().Replace(previous, replacement, StringComparison.Ordinal);

        Assert.Null(DotnetToolchainReport.ReadIdentity(report));
    }

    [Fact]
    public void SelectedSdkIdentity_RejectsAnUnrootedSdkPath()
    {
        var report = SdkReport($"sdk{Path.DirectorySeparatorChar}10.0.402");

        Assert.NotNull(DotnetToolchainReport.ReadIdentity(SdkReport()));
        Assert.Null(DotnetToolchainReport.ReadIdentity(report));
    }

    [Fact]
    public void SelectedSdkIdentity_AcceptsReportsWithoutAWorkloadSection()
    {
        var report = SdkReport();
        var start = report.IndexOf(".NET workloads installed:", StringComparison.Ordinal);
        var end = report.IndexOf("Host:", start, StringComparison.Ordinal);

        var identity = DotnetToolchainReport.ReadIdentity(report.Remove(start, end - start));

        Assert.NotNull(identity);
        Assert.Empty(identity.InstalledWorkloads);
    }

    [Fact]
    public void SelectedSdkIdentity_KeepsReportedWorkloadProvenance()
    {
        string[] provenance = ["Installation Source: SDK 10.0.400", "Manifest Path: installed.xml",
            "Install Type: FileBased", "Workload version: 10.0.400.2"];
        var report = SdkReport().Replace("Host:", string.Join('\n', provenance) + "\n\nHost:", StringComparison.Ordinal);

        var identity = DotnetToolchainReport.ReadIdentity(report);

        Assert.NotNull(identity);
        Assert.Equal(new[] { "[wasm-tools]", "Manifest Version: 10.0.1/10.0.400" }.Concat(provenance),
            identity.InstalledWorkloads);
    }

    [Fact]
    public void SelectedSdkIdentity_TracksWorkloadChangesAfterHost()
    {
        var before = SdkReport();
        var workloadsStart = before.IndexOf(".NET workloads installed:", StringComparison.Ordinal);
        var hostStart = before.IndexOf("Host:", workloadsStart, StringComparison.Ordinal);
        var installedSdksStart = before.IndexOf(".NET SDKs installed:", hostStart, StringComparison.Ordinal);
        var moved = before[..workloadsStart] + before[hostStart..installedSdksStart] +
            before[workloadsStart..hostStart] + before[installedSdksStart..];
        var updated = moved.Replace("Manifest Version: 10.0.1/10.0.400", "Manifest Version: 10.0.2/10.0.400", StringComparison.Ordinal);

        Assert.Equal(IdentityDigest(before), IdentityDigest(moved));
        Assert.NotEqual(IdentityDigest(moved), IdentityDigest(updated));
    }

    [Fact]
    public void SelectedSdkIdentity_IgnoresTheOrderOfInstalledRuntimes()
    {
        var core = "  " + RuntimeRow(CoreRuntimeName);
        var aspNet = "  " + RuntimeRow(AspNetRuntimeName);
        var before = SdkReport();
        var after = before.Replace($"{aspNet}\n{core}", $"{core}\n{aspNet}", StringComparison.Ordinal);

        Assert.NotEqual(before, after);
        Assert.Equal(IdentityDigest(before), IdentityDigest(after));
    }

    [Fact]
    public void SelectedSdkIdentity_IgnoresHostAndRuntimeDisplayFormatting()
    {
        var before = SdkReport();
        var after = before.Replace(
            "  Version: 10.0.13\n  Architecture: arm64\n  Commit: 4099f83977",
            "  Commit:\t4099f83977\n  Version:      10.0.13\n  Architecture:   arm64", StringComparison.Ordinal)
            .Replace("Microsoft.NETCore.App 10.0.13 [", "Microsoft.NETCore.App\t  10.0.13   [", StringComparison.Ordinal);

        Assert.NotEqual(before, after);
        Assert.Equal(IdentityDigest(before), IdentityDigest(after));
    }

    [Fact]
    public void SelectedSdkIdentity_TreatsCrLfReportsEquivalently()
    {
        var report = SdkReport();
        var crlfReport = report.ReplaceLineEndings("\r\n");

        Assert.Equal(IdentityDigest(report), IdentityDigest(crlfReport));
    }

    [Fact]
    public void SelectedSdkIdentity_IgnoresBlankLinesWithinHost()
    {
        var before = SdkReport();
        var spaced = AddBlankLineWithinHost(before);

        Assert.NotEqual(before, spaced);
        Assert.Equal(IdentityDigest(before), IdentityDigest(spaced));
    }

    [Theory]
    [InlineData("Architecture: arm64", "Architecture: x64")]
    [InlineData("Commit: 4099f83977", "Commit: 52d87c9049")]
    public void SelectedSdkIdentity_TracksHostFieldChangesAfterBlankLines(string previous, string replacement)
    {
        var spaced = AddBlankLineWithinHost(SdkReport());
        var updated = spaced.Replace(previous, replacement, StringComparison.Ordinal);

        Assert.NotEqual(IdentityDigest(spaced), IdentityDigest(updated));
    }

    [Fact]
    public void SelectedSdkIdentity_TracksRuntimeRowsAcrossBlankLines()
    {
        const string footer = "\n\nOther architectures found:\n  None";
        var before = SdkReport();
        var runtime = RuntimeRow(AspNetRuntimeName, version: "10.0.16");
        var contiguous = $"{before}\n  {runtime}{footer}";
        var separated = $"{before}\n\n  {runtime}{footer}";
        var updated = $"{before}\n\n  {RuntimeRow(AspNetRuntimeName, version: "10.0.17")}{footer}";

        Assert.Equal(IdentityDigest(contiguous), IdentityDigest(separated));
        Assert.NotEqual(IdentityDigest(separated), IdentityDigest(updated));
    }

    [Fact]
    public void SelectedSdkIdentity_RejectsMalformedRuntimeRowsAfterBlankLines()
    {
        var report = SdkReport() + "\n\n  Microsoft.AspNetCore.App unavailable\n\nOther architectures found:\n  None";

        Assert.Null(DotnetToolchainReport.ReadIdentity(report));
    }

    [Fact]
    public void SelectedSdkIdentity_RejectsRepeatedRuntimeInventory()
    {
        var report = SdkReport();
        var additionalRuntime = RuntimeRow(AspNetRuntimeName, version: "10.0.16");

        Assert.NotNull(DotnetToolchainReport.ReadIdentity(report + "\n  " + additionalRuntime));
        Assert.Null(DotnetToolchainReport.ReadIdentity(report + "\n\n.NET runtimes installed:\n  " + additionalRuntime));
    }

    [Theory]
    [InlineData(".NET SDK:\n Version: 10.0.403")]
    [InlineData("Runtime Environment:\n OS Name: Other")]
    [InlineData(".NET workloads installed:\n [another-workload]")]
    [InlineData("Host:\n Version: 10.0.16\n Commit: 52d87c9049")]
    public void SelectedSdkIdentity_RejectsRepeatedIdentitySections(string repeatedSection)
    {
        var report = SdkReport() + "\n\nOther architectures found:\n  None";

        Assert.NotNull(DotnetToolchainReport.ReadIdentity(report));
        Assert.Null(DotnetToolchainReport.ReadIdentity(report + "\n\n" + repeatedSection));
    }

    [Fact]
    public void SelectedSdkIdentity_TracksRuntimeInstallationsAndPrereleaseVersions()
    {
        var relocation = TestPathUtils.PathUnder(Path.GetTempPath(), "new shared runtime", CoreRuntimeName);
        var before = SdkReport();
        var relocated = before.Replace(RuntimePath(CoreRuntimeName), relocation, StringComparison.Ordinal);
        var prerelease = relocated.Replace("Microsoft.NETCore.App 10.0.13", "Microsoft.NETCore.App 11.0.0-preview.1+build.2",
            StringComparison.Ordinal);

        Assert.NotEqual(IdentityDigest(before), IdentityDigest(relocated));
        Assert.NotEqual(IdentityDigest(relocated), IdentityDigest(prerelease));
        var identity = Assert.IsType<DotnetToolchainReport.SdkIdentity>(DotnetToolchainReport.ReadIdentity(prerelease));
        var core = Assert.Single(identity.InstalledRuntimes, runtime => runtime.Name == CoreRuntimeName);
        Assert.Equal(relocation, core.InstallationPath);
        Assert.Equal("11.0.0-preview.1+build.2", core.Version);
    }

    [Theory]
    [InlineData("Microsoft.NETCore.App unavailable")]
    [InlineData("Microsoft.NETCore.App 10.0.13")]
    [InlineData("Microsoft.NETCore.App 10.0.13 [relative]")]
    [InlineData("Microsoft.NETCore.App 10.0.13 []")]
    public void SelectedSdkIdentity_RejectsIncompleteRuntimeEntries(string replacement)
    {
        var before = SdkReport();
        Assert.Null(DotnetToolchainReport.ReadIdentity(before.Replace(RuntimeRow(CoreRuntimeName), replacement, StringComparison.Ordinal)));
        Assert.Null(DotnetToolchainReport.ReadIdentity(before + "\n  " + replacement));
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("10.0")]
    [InlineData("10.0.402.1")]
    [InlineData("10.0.0402")]
    [InlineData("10.0.402-")]
    [InlineData("10.0.402-preview..1")]
    [InlineData("10.0.402-preview.01")]
    [InlineData("10.0.402+")]
    [InlineData("10.0.402+build+extra")]
    public void SelectedSdkIdentity_RejectsInvalidSelectedSdkVersions(string version)
    {
        var report = SdkReport().Replace("Version: 10.0.402", $"Version: {version}", StringComparison.Ordinal);

        Assert.Null(DotnetToolchainReport.ReadIdentity(report));
    }

    [Theory]
    [InlineData("10.0.100")]
    [InlineData("10.0.100-preview.3.25178.1")]
    [InlineData("10.0.100-preview.3.25178.1+build.2")]
    public void SelectedSdkIdentity_PreservesValidSelectedSdkVersions(string version)
    {
        var report = SdkReport().Replace("Version: 10.0.402", $"Version: {version}", StringComparison.Ordinal);

        var identity = Assert.IsType<DotnetToolchainReport.SdkIdentity>(DotnetToolchainReport.ReadIdentity(report));
        Assert.Equal(version, identity.Version);
    }

    [Theory]
    [InlineData("Version: 10.0.402", "Version: 10.0.403")]
    [InlineData("Workload version: 10.0.400-manifests.abc", "Workload version: 10.0.400-manifests.def")]
    [InlineData("Version: 10.0.13", "Version: 10.0.16")]
    [InlineData("Architecture: arm64", "Architecture: x64")]
    [InlineData("Commit: 4099f83977", "Commit: 52d87c9049")]
    public void SelectedSdkIdentity_RejectsConflictingFieldsWithinSections(string existingField, string conflictingField)
    {
        var report = AddConflictingField(SdkReport(), existingField, conflictingField);

        Assert.Null(DotnetToolchainReport.ReadIdentity(report));
    }

    [Fact]
    public void SelectedSdkIdentity_RejectsConflictingSdkBasePaths()
    {
        var basePath = TestPathUtils.PathUnder(Path.GetTempPath(), "dotnet", "sdk", "10.0.402");
        var conflictingPath = TestPathUtils.PathUnder(Path.GetTempPath(), "other dotnet", "sdk", "10.0.402");
        var report = SdkReport(basePath);

        Assert.Null(DotnetToolchainReport.ReadIdentity(AddConflictingField(report,
            $"Base Path: {basePath}{Path.DirectorySeparatorChar}",
            $"Base Path: {conflictingPath}{Path.DirectorySeparatorChar}")));
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("10.0")]
    [InlineData("10.0.13.1")]
    [InlineData("10.0.13-")]
    [InlineData("10.0.13-preview_1")]
    [InlineData("10.0.013")]
    [InlineData("10.0.13-preview.01")]
    [InlineData("10.0.13-preview..1")]
    [InlineData("10.0.13+.")]
    [InlineData("10.0.13+build+extra")]
    public void SelectedSdkIdentity_RejectsInvalidRuntimeVersions(string version)
    {
        var report = SdkReport().Replace($"{CoreRuntimeName} 10.0.13", $"{CoreRuntimeName} {version}", StringComparison.Ordinal);

        Assert.Null(DotnetToolchainReport.ReadIdentity(report));
    }

    [Theory]
    [InlineData("11.0.0-preview.1")]
    [InlineData("11.0.0+build.02")]
    public void SelectedSdkIdentity_PreservesValidRuntimeSuffixes(string version)
    {
        var report = SdkReport().Replace($"{CoreRuntimeName} 10.0.13", $"{CoreRuntimeName} {version}", StringComparison.Ordinal);

        var identity = Assert.IsType<DotnetToolchainReport.SdkIdentity>(DotnetToolchainReport.ReadIdentity(report));
        var runtime = Assert.Single(identity.InstalledRuntimes, runtime => runtime.Name == CoreRuntimeName);
        Assert.Equal(version, runtime.Version);
    }

    private static string AddConflictingField(string report, string existingField, string conflictingField) =>
        report.Replace(existingField, existingField + "\n" + conflictingField, StringComparison.Ordinal);

    private static string RuntimeRow(string name, string version = "10.0.13") => $"{name} {version} [{RuntimePath(name)}]";

    private static string RuntimePath(string name) => TestPathUtils.PathUnder(Path.GetTempPath(), "dotnet installation", "shared", name);

    private static string AddBlankLineWithinHost(string report) =>
        report.Replace("  Version: 10.0.13\n", "  Version: 10.0.13\n\n", StringComparison.Ordinal);

    private static string IdentityDigest(string report)
    {
        var identity = DotnetToolchainReport.ReadIdentity(report);
        Assert.NotNull(identity);
        return EvidenceDigest.CanonicalSha256(identity);
    }

    private static string SdkReport(string? sdkBasePath = null)
    {
        sdkBasePath ??= TestPathUtils.PathUnder(Path.GetTempPath(), "dotnet", "sdk", "10.0.402");
        return $"""
            .NET SDK:
             Version: 10.0.402
             Workload version: 10.0.400-manifests.abc

            Runtime Environment:
             Base Path: {sdkBasePath}{Path.DirectorySeparatorChar}

            .NET workloads installed:
             [wasm-tools]
               Manifest Version: 10.0.1/10.0.400

            Host:
              Version: 10.0.13
              Architecture: arm64
              Commit: 4099f83977

            .NET SDKs installed:
              10.0.301 [other]
              10.0.402 [selected]

            .NET runtimes installed:
              {RuntimeRow(AspNetRuntimeName)}
              {RuntimeRow(CoreRuntimeName)}
            """.ReplaceLineEndings("\n");
    }
}
