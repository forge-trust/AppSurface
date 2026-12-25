using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.RepositoryTooling;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed partial class LocalEvidenceFingerprintEdgeTests
{
    private static readonly EvidenceProfile NoProducers = new("empty", EvidenceProfileScope.Targeted, [], [], []);

    private const long MaximumIgnoredInputBytes = 128L * 1024 * 1024;
    private const string RecheckCoreRuntimeRow = " Microsoft.NETCore.App 10.0.13 [{frameworks}]";

    [Theory]
    [InlineData("levels/jump/../Bin")]
    [InlineData("levels/jump/child")]
    public async Task CapturePackageProjectsAsync_DeclinesLinksThroughUnverifiedParents(string target)
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var levels = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "levels")).FullName;
        Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "actual", "nest", "child"));
        Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "actual", "Bin"));
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(levels, "jump"), "../actual/nest");
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(repository.Root, "Cli"), target);

        var snapshot = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository.Root, CancellationToken.None);

        Assert.False(snapshot.IsCaptured);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.LinkUnavailable, snapshot.Reason);
        Assert.Equal("Cli", snapshot.DiagnosticPath);
    }

    [Fact]
    public async Task CapturePackageProjectsAsync_VerifiesCaseVariantsOfTheWorktreeRoot()
    {
        if (!SupportsUnixInputInspection)
            return;

        var fixture = Directory.CreateTempSubdirectory("package-fingerprint-root-case-");
        try
        {
            var repository = Directory.CreateDirectory(TestPathUtils.PathUnder(fixture.FullName, "Worktree")).FullName;
            var alternate = TestPathUtils.PathUnder(fixture.FullName, "worktree");
            var sameDirectory = Directory.Exists(alternate);
            var project = TestPathUtils.PathUnder(repository, "Project.csproj");
            var target = TestPathUtils.PathUnder(alternate, "Project.csproj");
            await File.WriteAllTextAsync(project, "<Project />");
            if (!sameDirectory)
            {
                Directory.CreateDirectory(alternate);
                await File.WriteAllTextAsync(target, "<Project />");
            }

            var baseline = await CaptureAsync();
            Assert.True(baseline.IsCaptured);
            var alias = TestPathUtils.PathUnder(repository, "Alias.csproj");
            File.CreateSymbolicLink(alias, target);
            var snapshot = await CaptureAsync();

            if (sameDirectory)
            {
                Assert.True(snapshot.IsCaptured);
                Assert.NotEqual(baseline.Digest, snapshot.Digest);
                File.Delete(alias);
                File.CreateSymbolicLink(alias, project);
                Assert.Equal(snapshot.Digest, (await CaptureAsync()).Digest);
            }
            else
            {
                Assert.False(snapshot.IsCaptured);
                Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.LinkUnavailable, snapshot.Reason);
                Assert.Equal("Alias.csproj", snapshot.DiagnosticPath);
            }

            Task<PackageProjectSnapshot> CaptureAsync() =>
                LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository, CancellationToken.None,
                    new HashSet<string>(StringComparer.Ordinal));
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CapturePackageProjectsAsync_ReportsAnUnavailableInventoryWhenWorktreeIsMissing()
    {
        using var repository = await RepositoryFixture.CreateAsync();
        var missingWorktree = TestPathUtils.PathUnder(repository.Root, "missing-worktree");

        var snapshot = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(missingWorktree, CancellationToken.None);

        Assert.True(snapshot.IsRequired);
        Assert.False(snapshot.IsCaptured);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputsUnavailable, snapshot.Reason);
        Assert.Null(snapshot.Digest);
        Assert.Null(snapshot.DiagnosticPath);
    }

    [Fact]
    public async Task CapturePackageProjectsAsync_AllowsProjectsAndPruningAtDirectoryDepthLimit()
    {
        using var repository = await RepositoryFixture.CreateAsync();
        var directory = repository.Root;
        for (var depth = 0; depth < 64; depth++)
            directory = Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "d")).FullName;
        var project = TestPathUtils.PathUnder(directory, "Project.csproj");
        await File.WriteAllTextAsync(project, "<Project />");
        var ignoredOutput = Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "obj")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(ignoredOutput, "Generated.csproj"), "<Project />");
        await repository.IgnoreDirectoryAsync(Path.GetRelativePath(repository.Root, ignoredOutput).Replace(Path.DirectorySeparatorChar, '/'));

        var boundary = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository.Root, CancellationToken.None);
        Assert.True(boundary.IsCaptured);

        await File.WriteAllTextAsync(project, "<Project><ItemGroup /></Project>");
        var changed = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository.Root, CancellationToken.None);
        Assert.True(changed.IsCaptured);
        Assert.NotEqual(boundary.Digest, changed.Digest);

        Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "too-deep"));

        var exceeded = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository.Root, CancellationToken.None);
        Assert.False(exceeded.IsCaptured);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputLimitExceeded, exceeded.Reason);
        Assert.EndsWith("/too-deep", exceeded.DiagnosticPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CapturePackageProjectsAsync_RejectsADirectoryCycleAtTheDepthLimit()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var source = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "src")).FullName;
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(source, "back-to-root"), "../");

        var snapshot = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository.Root, CancellationToken.None);

        Assert.False(snapshot.IsCaptured);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputLimitExceeded, snapshot.Reason);
    }

    [Fact]
    public async Task CaptureAsync_ReportsInputLimitForAnOversizedIgnoredFile()
    {
        using var repository = await RepositoryFixture.CreateAsync();
        await repository.IgnoreDirectoryAsync(".gstack");
        var ignoredDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, ".gstack")).FullName;
        var oversizedFile = TestPathUtils.PathUnder(ignoredDirectory, "large-input.bin");
        using (var stream = File.Create(oversizedFile))
            stream.SetLength(MaximumIgnoredInputBytes + 1);

        var snapshot = await CaptureAsync(repository, TestPathUtils.PathUnder(repository.Root, "unused-dotnet"));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputLimitExceeded, snapshot.Reason);
        Assert.Equal(".gstack/large-input.bin", snapshot.DiagnosticPath);
    }

    [Fact]
    public async Task CaptureAsync_ReportsInputLimitForDeepIgnoredInputs()
    {
        using var repository = await RepositoryFixture.CreateAsync();
        await repository.IgnoreDirectoryAsync(".gstack");
        var directory = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, ".gstack")).FullName;
        for (var depth = 0; depth < 65; depth++)
            directory = Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "d")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory, "input.txt"), "deep input");

        var snapshot = await CaptureAsync(repository, TestPathUtils.PathUnder(repository.Root, "unused-dotnet"));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputLimitExceeded, snapshot.Reason);
        Assert.StartsWith(".gstack/d/", snapshot.DiagnosticPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaptureAsync_BoundsLogicalEntriesWhenIgnoredDependenciesShareFiles()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        await repository.IgnoreDirectoryAsync("node_modules");
        var directory = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "node_modules")).FullName;
        var dependency = Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "dependency")).FullName;
        for (var index = 0; index < 320; index++)
        {
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(dependency, $"input-{index}.txt"), "shared");
            Directory.CreateSymbolicLink(TestPathUtils.PathUnder(directory, $"alias-{index}"), dependency);
        }

        var snapshot = await CaptureAsync(repository, TestPathUtils.PathUnder(repository.Root, "unused-dotnet"));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputLimitExceeded, snapshot.Reason);
        Assert.StartsWith("node_modules/", snapshot.DiagnosticPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FilesystemInputs_ReportMissingParentsAndUnresolvableIgnoredLinks()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var missingFile = TestPathUtils.PathUnder(repository.Root, "missing-parent", "input.bin");
        Assert.Throws<FileNotFoundException>(() => LocalEvidenceInputFile.Open(missingFile, out _));

        var fileParent = TestPathUtils.PathUnder(repository.Root, "file-parent");
        await File.WriteAllTextAsync(fileParent, "parent file");
        var childOfFile = TestPathUtils.PathUnder(fileParent, "input.bin");
        Assert.Throws<DirectoryNotFoundException>(() => LocalEvidenceInputFile.Open(childOfFile, out _));

        var regularFile = TestPathUtils.PathUnder(repository.Root, "link-target.bin");
        await File.WriteAllTextAsync(regularFile, "regular input");
        var fileLink = TestPathUtils.PathUnder(repository.Root, "file-link.bin");
        File.CreateSymbolicLink(fileLink, regularFile);
        Assert.Throws<IOException>(() => LocalEvidenceInputFile.Open(fileLink, out _));
        File.Delete(fileLink);

        await repository.IgnoreDirectoryAsync(".gstack");
        var ignoredDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, ".gstack")).FullName;
        var danglingLink = TestPathUtils.PathUnder(ignoredDirectory, "unresolved-input.bin");
        File.CreateSymbolicLink(danglingLink, TestPathUtils.PathUnder(ignoredDirectory, "missing-target.bin"));

        var snapshot = await CaptureAsync(repository, TestPathUtils.PathUnder(repository.Root, "unused-dotnet"));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.LinkUnavailable, snapshot.Reason);
        Assert.Equal(".gstack/unresolved-input.bin", snapshot.DiagnosticPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureAsync_DeclinesVisibleSourceLinksThatCanReadOutsideTheWorktree(bool tracked)
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var source = TestPathUtils.PathUnder(repository.Root, "src", "Shared.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var outside = TestPathUtils.PathUnder(Path.GetDirectoryName(repository.Root)!, "external.cs");
        await File.WriteAllTextAsync(outside, "external source");
        File.CreateSymbolicLink(source, outside);
        if (tracked)
            await repository.StageAsync("src/Shared.cs");

        var snapshot = await CaptureAsync(repository, TestPathUtils.PathUnder(repository.Root, "unused-dotnet"));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.LinkUnavailable, snapshot.Reason);
        Assert.Equal("src/Shared.cs", snapshot.DiagnosticPath);
    }

    [Fact]
    public async Task CaptureAsync_DeclinesASymbolicWorktreeRoot()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var alias = TestPathUtils.PathUnder(Path.GetDirectoryName(repository.Root)!, "checkout-link");
        Directory.CreateSymbolicLink(alias, repository.Root);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(alias, repository.BaseCommit, repository.BaseCommit,
            "plan-digest", "policy-digest", "coverage", TestPathUtils.PathUnder(alias, "unused-dotnet"), NoProducers);

        var snapshot = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(), CancellationToken.None);

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.LinkUnavailable, snapshot.Reason);
        Assert.Equal(".", snapshot.DiagnosticPath);
    }

    [Fact]
    public async Task CaptureAsync_DeclinesTrackedSourceWhenItsParentIsReplacedByALink()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var source = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "src")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(source, "Shared.cs"), "tracked source");
        await repository.StageAsync("src/Shared.cs");
        var outside = TestPathUtils.PathUnder(Path.GetDirectoryName(repository.Root)!, "outside");
        Directory.Move(source, outside);
        Directory.CreateSymbolicLink(source, outside);

        var snapshot = await CaptureAsync(repository, TestPathUtils.PathUnder(repository.Root, "unused-dotnet"));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.LinkUnavailable, snapshot.Reason);
        Assert.Equal("src", snapshot.DiagnosticPath);
    }

    [Fact]
    public async Task CaptureAsync_BindsGeneratedAliasesWithoutReadingTheirContents()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        await repository.IgnoreDirectoryAsync(".gstack");
        await repository.IgnoreDirectoryAsync("Cli/bin");
        await repository.IgnoreDirectoryAsync("TestResults");
        var ignored = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, ".gstack")).FullName;
        var build = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "Cli", "bin")).FullName;
        var scratch = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root,
            RepositoryEvidenceOutputLayout.LocalManagedDirectory, RepositoryPackageProjectPaths.LocalEvidenceScratchName)).FullName;
        var generated = TestPathUtils.PathUnder(build, "Generated.csproj");
        var replacement = TestPathUtils.PathUnder(build, "Replacement.csproj");
        var scratchFile = TestPathUtils.PathUnder(scratch, "Generated.csproj");
        await File.WriteAllTextAsync(generated, "build output");
        await File.WriteAllTextAsync(replacement, "build output");
        await File.WriteAllTextAsync(scratchFile, "scratch output");
        var fileAlias = TestPathUtils.PathUnder(ignored, "linked.csproj");
        File.CreateSymbolicLink(fileAlias, generated);
        Directory.CreateSymbolicLink(TestPathUtils.PathUnder(ignored, "scratch-copy"), scratch);
        var dotnet = await WriteStableDotnetAsync(repository);

        var original = await CaptureAsync(repository, dotnet);
        Assert.NotNull(original.Digest);

        await File.WriteAllTextAsync(generated, "new build output");
        await File.WriteAllTextAsync(scratchFile, "new scratch output");
        Assert.Equal(original.Digest, (await CaptureAsync(repository, dotnet)).Digest);

        File.Delete(fileAlias);
        File.CreateSymbolicLink(fileAlias, replacement);
        var retargeted = await CaptureAsync(repository, dotnet);
        Assert.NotNull(retargeted.Digest);
        Assert.NotEqual(original.Digest, retargeted.Digest);
    }

    [Theory]
    [InlineData("exit 23")]
    [InlineData("printf '%s\n' 'relative.config'")]
    [InlineData("printf '%s\n' 'configuration unavailable' >&2")]
    public async Task CaptureAsync_DeclinesReuseWhenNuGetCannotReportVerifiedPaths(string nugetCommand)
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var dotnet = await WriteStableDotnetAsync(repository);
        var script = $$"""
            #!/bin/sh
            if [ "$*" = "nuget config paths" ]; then
                {{nugetCommand}}
                exit
            fi
            cat .git/sdk-info
            """;
        await File.WriteAllTextAsync(dotnet, script.ReplaceLineEndings("\n") + "\n");

        var snapshot = await CaptureAsync(repository, dotnet);

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.NuGetConfigurationUnavailable, snapshot.Reason);
    }

    [Fact]
    public async Task CaptureAsync_AllowsADeletedTrackedFileDuringVisibleInputInspection()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var dotnet = await WriteStableDotnetAsync(repository);
        File.Delete(TestPathUtils.PathUnder(repository.Root, "baseline.txt"));

        var snapshot = await CaptureAsync(repository, dotnet);

        Assert.NotNull(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.None, snapshot.Reason);
    }

    [Fact]
    public async Task LookupAsync_DeclinesReuseWhenReportedNuGetConfigChangesDuringArchiveHashing()
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var git = TestPathUtils.PathUnder(repository.Root, ".git");
        var config = TestPathUtils.PathUnder(git, "additional-restore.config");
        await File.WriteAllTextAsync(config, "<configuration />");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(git, "nuget-config-paths"), config + "\n");
        var dotnet = await WriteStableDotnetAsync(repository);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(repository.Root, repository.BaseCommit, repository.BaseCommit,
            "plan-digest", "policy-digest", "coverage", dotnet, NoProducers);
        var before = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(), CancellationToken.None);
        Assert.NotNull(before.Digest);
        var control = Directory.CreateDirectory(TestPathUtils.PathUnder(git, "appsurface-local-evidence")).FullName;
        var archive = TestPathUtils.PathUnder(control, "latest.zip");
        await File.WriteAllTextAsync(archive, "retained evidence");
        var reuse = new LocalEvidenceReuse(control, archive, async (stream, token) =>
        {
            await File.WriteAllTextAsync(config, "<configuration><packageSources /></configuration>", token);
            return await ValidationProof.HashAsync(stream, token);
        });
        reuse.RecordSuccess(before.Digest, await ValidationProof.HashAsync(archive, CancellationToken.None));

        var settlement = new RepositoryCommandSettlement();
        var result = await reuse.LookupAsync(token => LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token), forceFresh: false,
            _ => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(LocalEvidenceReuse.Decision.InputsChanged, result.Decision);
        Assert.NotNull(result.Inputs.Digest);
        Assert.NotEqual(before.Digest, result.Inputs.Digest);
        Assert.True(File.Exists(TestPathUtils.PathUnder(control, "latest-pass.json")));

        File.Delete(config);
        var unavailable = await CaptureAsync(repository, dotnet);
        Assert.Null(unavailable.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.NuGetConfigurationUnavailable, unavailable.Reason);
    }

    // Value: protects=Git-confirmed ignored build directories remain available for disk admission when SDK capture fails;
    // fails_when=an unavailable SDK discards the completed Git inventory; why_new=the SDK failure cases only check reuse status;
    // seam=none; no_claim=the fake SDK does not verify native SDK behavior.
    [Theory]
    [InlineData("malformed")]
    [InlineData("failed")]
    public async Task CaptureAsync_ReportsSdkUnavailableForMalformedOrFailingDotnetInfo(string response)
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        await repository.IgnoreDirectoryAsync("src/bin");
        var build = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "src", "bin")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(build, "app.dll"), "build");
        var script = response == "failed"
            ? "printf '%s\\n' 'not an SDK report'\nexit 23"
            : "printf '%s\\n' 'not an SDK report'";
        var dotnet = WriteFakeDotnet(repository.Root, script);

        var snapshot = await CaptureAsync(repository, dotnet);

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.SdkUnavailable, snapshot.Reason);
        Assert.NotNull(snapshot.IgnoredBuildDirectories);
        Assert.Contains("src/bin", snapshot.IgnoredBuildDirectories);
    }

    [Theory]
    [InlineData("Microsoft.NETCore.App 10.0.13", "Microsoft.NETCore.App 10.0.16")]
    [InlineData("Commit: 4099f83977", "Commit: 52d87c9049")]
    [InlineData("Manifest Version: 10.0.1/10.0.400", "Manifest Version: 10.0.2/10.0.400")]
    public Task LookupAsync_DeclinesMatchingReceiptWhenToolchainInputsChangeDuringRecheck(string previous, string replacement) =>
        AssertReceiptDeclinedOnRecheckAsync(report => report.Replace(previous, replacement, StringComparison.Ordinal),
            LocalEvidenceReuse.Decision.InputsChanged);

    [Theory]
    [InlineData(RecheckCoreRuntimeRow, " Microsoft.NETCore.App unavailable")]
    [InlineData("Microsoft.NETCore.App 10.0.13", "Microsoft.NETCore.App 10.0.13-preview..1")]
    [InlineData(RecheckCoreRuntimeRow, RecheckCoreRuntimeRow + "\n\n Microsoft.AspNetCore.App unavailable")]
    [InlineData(RecheckCoreRuntimeRow, RecheckCoreRuntimeRow +
        "\n\n.NET runtimes installed:\n Microsoft.AspNetCore.App 10.0.16 [{frameworks}]")]
    public Task LookupAsync_DeclinesMatchingReceiptWhenToolchainReportBecomesUnusableDuringRecheck(string previous, string replacement) =>
        AssertReceiptDeclinedOnRecheckAsync(report => report.Replace(previous, replacement, StringComparison.Ordinal),
            LocalEvidenceReuse.Decision.SdkUnavailable);

    [Fact]
    public Task LookupAsync_DeclinesMatchingReceiptWhenProbeReturnsMatchingReportButFailsDuringRecheck() =>
        AssertReceiptDeclinedOnRecheckAsync(report => report, LocalEvidenceReuse.Decision.SdkUnavailable, recheckExitCode: 9);

    private static async Task AssertReceiptDeclinedOnRecheckAsync(
        Func<string, string> changeReport, LocalEvidenceReuse.Decision expectedDecision, int recheckExitCode = 0)
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var sdk = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "sdk")).FullName;
        var compiler = Directory.CreateDirectory(TestPathUtils.PathUnder(sdk, "Roslyn", "bincore")).FullName;
        var frameworks = TestPathUtils.PathUnder(repository.Root, "frameworks");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(sdk, "dotnet.dll"), "host");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(sdk, "MSBuild.dll"), "build");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(compiler, "csc.dll"), "compiler");
        var baseline = $"""
            .NET SDK:
             Version: 10.0.402

            Runtime Environment:
             Base Path: {sdk}

            Host:
             Version: 10.0.13

             Commit: 4099f83977

            .NET workloads installed:
             [wasm-tools]
             Manifest Version: 10.0.1/10.0.400

            .NET runtimes installed:
            {RecheckCoreRuntimeRow}
            """;
        var git = TestPathUtils.PathUnder(repository.Root, ".git");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(git, "sdk-probe-baseline"),
            baseline.Replace("{frameworks}", frameworks, StringComparison.Ordinal));
        // The first probe after arming still serves the baseline, then queues the response for the recheck.
        var dotnet = WriteFakeDotnet(repository.Root, $$"""
            if [ -f .git/sdk-probe-recheck ]; then
                touch .git/sdk-probe-rechecked || exit 1
                cat .git/sdk-probe-recheck || exit 1
                exit {{recheckExitCode}}
            fi
            cat .git/sdk-probe-baseline || exit 1
            if [ -f .git/sdk-probe-next ]; then
                mv .git/sdk-probe-next .git/sdk-probe-recheck
            fi
            """);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(repository.Root, repository.BaseCommit, repository.BaseCommit,
            "plan-digest", "policy-digest", "coverage", dotnet, NoProducers);
        var before = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(), CancellationToken.None);
        Assert.NotNull(before.Digest);

        var control = Directory.CreateDirectory(TestPathUtils.PathUnder(git, "appsurface-local-evidence"));
        var reuse = new LocalEvidenceReuse(control.FullName, TestPathUtils.PathUnder(control.FullName, "latest.zip"));
        reuse.RecordSuccess(before.Digest, new string('a', 64));
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(git, "sdk-probe-next"),
            changeReport(baseline).Replace("{frameworks}", frameworks, StringComparison.Ordinal));

        var settlement = new RepositoryCommandSettlement();
        var result = await reuse.LookupAsync(token => LocalEvidenceInputFingerprint.CaptureAsync(inputs, settlement, token), forceFresh: false,
            _ => throw new Xunit.Sdk.XunitException("A changed toolchain must prevent source admission."),
            CancellationToken.None);

        Assert.Equal(expectedDecision, result.Decision);
        Assert.True(File.Exists(TestPathUtils.PathUnder(git, "sdk-probe-rechecked")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(control.FullName, "latest-pass.json")));
    }

    private static bool SupportsUnixInputInspection =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        && (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64);

    private static Task<LocalEvidenceInputFingerprint.Snapshot> CaptureAsync(
        RepositoryFixture repository, string? dotnet) =>
        LocalEvidenceInputFingerprint.CaptureAsync(
            new LocalEvidenceInputFingerprint.Inputs(repository.Root, repository.BaseCommit, repository.BaseCommit,
                "plan-digest", "policy-digest", "coverage", dotnet, NoProducers),
            new RepositoryCommandSettlement(), CancellationToken.None);

    private static async Task<string> WriteStableDotnetAsync(RepositoryFixture repository)
    {
        var sdk = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "sdk")).FullName;
        var compiler = Directory.CreateDirectory(TestPathUtils.PathUnder(sdk, "Roslyn", "bincore")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(sdk, "dotnet.dll"), "host");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(sdk, "MSBuild.dll"), "build");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(compiler, "csc.dll"), "compiler");
        var report = $"""
            .NET SDK:
             Version: 10.0.402

            Runtime Environment:
             Base Path: {sdk}

            Host:
             Version: 10.0.13

            .NET runtimes installed:
             Microsoft.NETCore.App 10.0.13 [{sdk}]
            """;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository.Root, ".git", "sdk-info"), report);
        return WriteFakeDotnet(repository.Root, "cat .git/sdk-info");
    }

    private static string WriteFakeDotnet(string repository, string script)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The fake dotnet host uses a Unix shell script.");

        var fakeHost = Directory.CreateDirectory(TestPathUtils.PathUnder(repository, "fake-host")).FullName;
        var executable = TestPathUtils.PathUnder(fakeHost, "dotnet");
        const string reportNugetConfigs = """
            if [ "$*" = "nuget config paths" ]; then
                if [ -f .git/nuget-config-paths ]; then
                    cat .git/nuget-config-paths
                fi
                exit $?
            fi
            """;
        File.WriteAllText(executable, "#!/bin/sh\n" + reportNugetConfigs + "\n" + script + "\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return executable;
    }

    private sealed class RepositoryFixture(string parent, string root, string baseCommit) : IDisposable
    {
        internal string Root { get; } = root;
        internal string BaseCommit { get; } = baseCommit;

        internal static async Task<RepositoryFixture> CreateAsync()
        {
            var parent = Directory.CreateTempSubdirectory("local-evidence-fingerprint-").FullName;
            var root = TestPathUtils.PathUnder(parent, "repository");
            Directory.CreateDirectory(root);
            try
            {
                await RunGitAsync(root, "init", "--quiet");
                await RunGitAsync(root, "config", "user.name", "Fingerprint test");
                await RunGitAsync(root, "config", "user.email", "fingerprint-test@example.invalid");
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(root, "baseline.txt"), "baseline\n");
                await RunGitAsync(root, "add", "--all");
                await RunGitAsync(root, "commit", "--quiet", "--no-gpg-sign", "-m", "baseline");
                var baseCommit = await RunGitAsync(root, "rev-parse", "HEAD");
                return new RepositoryFixture(parent, root, baseCommit);
            }
            catch
            {
                NativeEvidenceTestDirectory.Delete(parent);
                throw;
            }
        }

        internal Task IgnoreDirectoryAsync(string relativePath) =>
            File.AppendAllTextAsync(TestPathUtils.PathUnder(Root, ".git", "info", "exclude"), $"/{relativePath.TrimEnd('/')}/\n");

        internal Task<string> StageAsync(string path) => LocalEvidenceGitTestCommands.RunAsync(Root, "add", "--", path);

        private static Task<string> RunGitAsync(string root, params string[] arguments) =>
            LocalEvidenceGitTestCommands.RunAsync(root, arguments);

        public void Dispose() => NativeEvidenceTestDirectory.Delete(parent);
    }
}
