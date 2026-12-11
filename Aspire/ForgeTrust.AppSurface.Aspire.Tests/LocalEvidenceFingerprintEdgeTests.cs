using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.RepositoryTooling;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

public sealed partial class LocalEvidenceFingerprintEdgeTests
{
    private const long MaximumIgnoredInputBytes = 128L * 1024 * 1024;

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
        Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "obj"));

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

        await repository.IgnoreDirectoryAsync(".gstack");
        var ignoredDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, ".gstack")).FullName;
        var danglingLink = TestPathUtils.PathUnder(ignoredDirectory, "unresolved-input.bin");
        File.CreateSymbolicLink(danglingLink, TestPathUtils.PathUnder(ignoredDirectory, "missing-target.bin"));

        var snapshot = await CaptureAsync(repository, TestPathUtils.PathUnder(repository.Root, "unused-dotnet"));

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.InputsUnavailable, snapshot.Reason);
        Assert.Equal(".gstack/unresolved-input.bin", snapshot.DiagnosticPath);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("failed")]
    public async Task CaptureAsync_ReportsSdkUnavailableForMalformedOrFailingDotnetInfo(string response)
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var script = response == "failed"
            ? "printf '%s\\n' 'not an SDK report'\nexit 23"
            : "printf '%s\\n' 'not an SDK report'";
        var dotnet = WriteFakeDotnet(repository.Root, script);

        var snapshot = await CaptureAsync(repository, dotnet);

        Assert.Null(snapshot.Digest);
        Assert.Equal(LocalEvidenceInputFingerprint.UnavailableReason.SdkUnavailable, snapshot.Reason);
    }

    [Theory]
    [InlineData("runtime-updated", false)]
    [InlineData("host-updated-after-blank", false)]
    [InlineData("failed", true)]
    [InlineData("incomplete", true)]
    [InlineData("invalid-version", true)]
    [InlineData("malformed-after-blank", true)]
    [InlineData("duplicate-runtime-section", true)]
    public async Task BeginAsync_DeclinesMatchingReceiptWhenToolchainChangesDuringRecheck(string nextResponse, bool sdkUnavailable)
    {
        if (!SupportsUnixInputInspection)
            return;

        using var repository = await RepositoryFixture.CreateAsync();
        var sdk = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, "sdk")).FullName;
        var compiler = Directory.CreateDirectory(TestPathUtils.PathUnder(sdk, "Roslyn", "bincore")).FullName;
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(sdk, "dotnet.dll"), "host");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(sdk, "MSBuild.dll"), "build");
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(compiler, "csc.dll"), "compiler");
        var dotnet = WriteFakeDotnet(repository.Root, """
            runtime="10.0.13 [$PWD/frameworks]"
            host_commit=4099f83977
            if [ -f .git/sdk-probe-response ]; then
                touch .git/sdk-probe-rechecked
                case "$(cat .git/sdk-probe-response)" in
                    failed) exit 9 ;;
                    incomplete) runtime=unavailable ;;
                    invalid-version) runtime="10.0.13-preview..1 [$PWD/frameworks]" ;;
                    malformed-after-blank) runtime=$(printf '%s\n\n Microsoft.AspNetCore.App unavailable' "$runtime") ;;
                    duplicate-runtime-section)
                        runtime=$(printf '%s\n\n.NET runtimes installed:\n Microsoft.AspNetCore.App 10.0.16 [%s/frameworks]' "$runtime" "$PWD")
                        ;;
                    runtime-updated) runtime="10.0.16 [$PWD/frameworks]" ;;
                    host-updated-after-blank) host_commit=52d87c9049 ;;
                esac
            fi
            if [ -f .git/next-sdk-probe-response ]; then
                cp .git/next-sdk-probe-response .git/sdk-probe-response
            fi
            printf '%s\n' \
                '.NET SDK:' ' Version: 10.0.402' '' \
                'Runtime Environment:' " Base Path: $PWD/sdk" '' \
                'Host:' ' Version: 10.0.13' '' " Commit: $host_commit" '' \
                '.NET runtimes installed:' " Microsoft.NETCore.App $runtime"
            """);
        var inputs = new LocalEvidenceInputFingerprint.Inputs(repository.Root, repository.BaseCommit, repository.BaseCommit,
            "plan-digest", "policy-digest", "coverage", dotnet, IncludesPackageChecks: false);
        var before = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, new RepositoryCommandSettlement(), CancellationToken.None);
        Assert.NotNull(before.Digest);

        var control = Directory.CreateDirectory(TestPathUtils.PathUnder(repository.Root, ".git", "appsurface-local-evidence"));
        var reuse = new LocalEvidenceReuse(control.FullName, TestPathUtils.PathUnder(control.FullName, "latest.zip"));
        reuse.RecordSuccess(before.Digest, new string('a', 64));
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository.Root, ".git", "next-sdk-probe-response"), nextResponse);

        var result = await reuse.BeginAsync(inputs, false, new RepositoryCommandSettlement(),
            _ => throw new Xunit.Sdk.XunitException("A changed toolchain must prevent source admission."),
            CancellationToken.None);

        Assert.Equal(sdkUnavailable ? LocalEvidenceReuse.Decision.SdkUnavailable : LocalEvidenceReuse.Decision.InputsChanged, result.Decision);
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository.Root, ".git", "sdk-probe-rechecked")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(control.FullName, "latest-pass.json")));
    }

    private static bool SupportsUnixInputInspection =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        && (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64);

    private static Task<LocalEvidenceInputFingerprint.Snapshot> CaptureAsync(
        RepositoryFixture repository, string? dotnet) =>
        LocalEvidenceInputFingerprint.CaptureAsync(
            new LocalEvidenceInputFingerprint.Inputs(repository.Root, repository.BaseCommit, repository.BaseCommit,
                "plan-digest", "policy-digest", "coverage", dotnet, IncludesPackageChecks: false),
            new RepositoryCommandSettlement(), CancellationToken.None);

    private static string WriteFakeDotnet(string repository, string script)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The fake dotnet host uses a Unix shell script.");

        var fakeHost = Directory.CreateDirectory(TestPathUtils.PathUnder(repository, "fake-host")).FullName;
        var executable = TestPathUtils.PathUnder(fakeHost, "dotnet");
        File.WriteAllText(executable, "#!/bin/sh\n" + script + "\n");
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
                await RunGitAsync(root, "commit", "--quiet", "-m", "baseline");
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

        private static async Task<string> RunGitAsync(string root, params string[] arguments)
        {
            var result = await new EvidenceCommandRunner().RunAsync(new EvidenceCommandRequest(
                "git", arguments, root, TimeSpan.FromSeconds(30)));
            Assert.True(result.ExitCode == 0 && !result.OutputTruncated,
                $"git {string.Join(' ', arguments)} failed with exit code {result.ExitCode}.{Environment.NewLine}{result.StandardOutput}{Environment.NewLine}{result.StandardError}");
            return result.StandardOutput.Trim();
        }

        public void Dispose() => NativeEvidenceTestDirectory.Delete(parent);
    }
}
