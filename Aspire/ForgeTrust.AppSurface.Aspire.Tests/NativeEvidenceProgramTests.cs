using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Collection("Native evidence program")]
public sealed class NativeEvidenceProgramTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FanInFailure_RedactsPhysicalInputPathsAndBoundsRetainedDiagnostics(bool longPath)
    {
        using var fixture = new EvidenceCoverageFanInTests.FanInFixture();
        await fixture.WriteMinimalBundleAsync();
        var relative = longPath ? string.Join('/', Enumerable.Repeat(new string('x', 120), 10)) + "/missing.json" : "missing.json";
        var missing = TestPathUtils.PathUnder(fixture.Repository, relative);
        var request = fixture.Request with { PrimaryGateJson = missing };
        var expected = "Invalid or oversized evidence: " + missing.Replace(fixture.Repository, "<input>", StringComparison.Ordinal);
        if (longPath) Assert.True(expected.Length > 1024);
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-diagnostic-").FullName;
        try
        {
            var package = Path.Join(root, "candidate.nupkg");
            await File.WriteAllBytesAsync(package, []);
            var requestPath = Path.Join(root, "fan-in.json");
            await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(request, Program.JsonOptions));
            var output = Path.Join(root, "evidence");

            var result = await InvokeAsync(["package-recipe", "--package", package, "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve(), "--output", output, "--mode", "storage", "--scratch-parent", root,
                "--fan-in-request", requestPath]);

            Assert.Equal(1, result.ExitCode);
            var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(Path.Join(output, "evidence-plan.json")));
            var receipt = NativeValidationReceiptCodec.Deserialize(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "native-validation-receipt.json")));
            Assert.True(NativeValidationReceiptCodec.Verify(plan, receipt));
            Assert.Equal("failed", receipt.RunOutcome);
            Assert.Equal("none", receipt.EvidenceHostClaim);
            Assert.Equal("none", receipt.EvidenceHostEligibility);
            Assert.False(receipt.EvidenceHostProofProduced);
            var producer = Assert.Single(receipt.Journeys, item => item.ProducerId == "native-fan-in");
            Assert.Equal("failed", producer.Outcome);
            Assert.Empty(producer.SatisfiedAssertionIds);
            using var artifact = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(output, "artifacts/native-fan-in/proof/result.json")));
            Assert.False(artifact.RootElement.GetProperty("verified").GetBoolean());
            var diagnostic = artifact.RootElement.GetProperty("diagnostic").GetString()!;
            Assert.Equal(longPath ? expected[..1024] : expected, diagnostic);
            Assert.DoesNotContain(fixture.Repository, diagnostic, StringComparison.Ordinal);
            Assert.Equal("Native coverage fan-in verification failed: " + diagnostic, producer.Diagnostic);
            Assert.True(receipt.CleanupCompleted);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task EmptyArguments_ReturnTwoAndPrintsUsage()
    {
        var result = await InvokeAsync([]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("COMMANDS", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("package-recipe", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_ReturnsZeroAndListsEveryCommand()
    {
        var result = await InvokeAsync(["--help"]);

        Assert.Equal(0, result.ExitCode);
        var commands = typeof(Program).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && typeof(ICommand).IsAssignableFrom(type))
            .Select(type => type.GetCustomAttribute<CommandAttribute>()!.Name!)
            .ToArray();
        Assert.Contains("scoped-routes", commands);
        Assert.All(commands, command => Assert.Matches($@"(?m)^\s+{command}\s{{2,}}\S", result.StandardOutput));
    }

    [Fact]
    public async Task CommandHelp_ReturnsZeroAndDocumentsRequiredOptionsDefaultsAndChoices()
    {
        var result = await InvokeAsync(["run", "--help"]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("run --plan <value>", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("all, native, coverage or packages. Default: <all>.", result.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("Native capture contract, 2 or 3. Defaults to 2", result.StandardOutput, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--operation local", "--operation")]
    [InlineData("--package candidate.nupkg", "--package")]
    [InlineData("colect", "colect")]
    [InlineData("local-plan --bsae main", "--bsae")]
    [InlineData("run --policy a --changed-paths b --plan c --output d --native-coverage-contract-version 4", "--native-coverage-contract-version")]
    [InlineData("package-recipe --package a --version 1 --source-commit b --dotnet c --output d --maximum-scratch-bytes many", "--maximum-scratch-bytes")]
    public async Task UsageErrors_ReturnTwoAndNameTheRejectedInput(string commandLine, string rejected)
    {
        var result = await InvokeAsync(commandLine.Split(' '));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(rejected, result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain(" at ", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EntryPoint_ReturnsOutcomesWithoutSettingTheProcessExitCode()
    {
        var previousExitCode = Environment.ExitCode;

        Assert.Equal(0, await Program.Main(["--help"]));
        Assert.Equal(2, await Program.Main(["collect"]));

        Assert.Equal(previousExitCode, Environment.ExitCode);
    }

    [Fact]
    public async Task UnexpectedFailure_ReportsOnlyTheExceptionType()
    {
        using var fixture = new NativeCaptureFixture();

        var result = await InvokeAsync(["collect-coverage", "--repository", fixture.Repository, "--dotnet", TestDotnetHost.Resolve(),
            "--output", TestPathUtils.PathUnder(fixture.Root, "collection")],
            collectCoverage: (_, _) => throw new InvalidDataException("secret child output"));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Validation failed: InvalidDataException.", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FatalFailure_IsNotReportedAsAUsageError()
    {
        using var fixture = new NativeCaptureFixture();

        var result = await InvokeAsync(["collect-coverage", "--repository", fixture.Repository, "--dotnet", TestDotnetHost.Resolve(),
            "--output", TestPathUtils.PathUnder(fixture.Root, "collection")],
            collectCoverage: (_, _) => throw new OutOfMemoryException());

        Assert.Equal(1, result.ExitCode);
        Assert.DoesNotContain("Validation failed", result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("collect --repository . --event-file event.json --event-name push --output", "--output")]
    [InlineData("reuse-package-proof --version 1 --source-commit a --dotnet dotnet --output out --feed", "--feed")]
    [InlineData("plan --changed-paths paths.json --output out --policy", "--policy")]
    [InlineData("path-policy --base main --repository", "--repository")]
    public async Task BlankRequiredValues_AreUsageErrors(string commandLine, string option)
    {
        var result = await InvokeAsync([.. commandLine.Split(' '), " "]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(option, result.StandardError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "--version must be a valid candidate package version.")]
    [InlineData(false, "--source-commit must be a full hexadecimal commit.")]
    public async Task PackCandidateFeed_RejectsInvalidIdentityBeforeCreatingOutput(bool invalidVersion, string diagnostic)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-identity-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            var result = await InvokeAsync(["pack-candidate-feed", "--mode", "reuse",
                "--repository", root, "--output", feed, "--version", invalidVersion ? "bad/version" : "1.0.0",
                "--source-commit", invalidVersion ? new string('a', 40) : new string('z', 40),
                "--dotnet", TestDotnetHost.Resolve()]);

            Assert.Equal(2, result.ExitCode);
            Assert.Contains("Invalid option: " + diagnostic, result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(feed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackCandidateFeed_RejectsInvalidNoRestoreValueBeforeCreatingOutput()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-invalid-restore-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            var result = await InvokeAsync(["pack-candidate-feed", "--mode", "reuse",
                "--repository", root, "--output", feed, "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve(), "--no-restore", "invalid"]);

            Assert.Equal(2, result.ExitCode);
            Assert.Contains("--no-restore", result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(feed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackageRecipeRejectsNoRestoreBeforeCreatingOutput()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-pack-option-").FullName;
        try
        {
            var output = TestPathUtils.PathUnder(root, "recipe-output");
            var result = await InvokeAsync(["package-recipe", "--package", TestPathUtils.PathUnder(root, "candidate.nupkg"),
                "--repository", root, "--output", output, "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve(), "--mode", "storage", "--no-restore", "true"]);

            Assert.Equal(2, result.ExitCode);
            Assert.Contains("--no-restore", result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackCandidateFeed_ExtendNeutralRejectsMissingCliArchiveWithoutMutation()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            Directory.CreateDirectory(feed);

            var result = await InvokeAsync(["pack-candidate-feed", "--mode", "extend-neutral",
                "--repository", root, "--output", feed, "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve()]);

            Assert.Equal(1, result.ExitCode);
            Assert.StartsWith("Candidate feed preparation failed.", result.StandardError, StringComparison.Ordinal);
            Assert.Contains("Missing or nonregular neutral archive for 'ForgeTrust.AppSurface.Cli'.",
                result.StandardError, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(feed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackCandidateFeed_ExtendNeutralPreservesExistingSelectedArchiveAndFeedFiles()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            Directory.CreateDirectory(feed);
            var sentinelFiles = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ForgeTrust.AppSurface.Cli.1.0.0.nupkg"] = "caller-owned CLI archive",
                ["ForgeTrust.AppSurface.Core.1.0.0.nupkg"] = "caller-owned core archive",
                ["ForgeTrust.AppSurface.Evidence.Contracts.1.0.0.nupkg"] = "caller-owned contracts archive",
                ["ForgeTrust.AppSurface.Evidence.Coverage.1.0.0.nupkg"] = "caller-owned evidence coverage archive",
                ["ForgeTrust.AppSurface.Coverage.1.0.0.nupkg"] = "caller-owned coverage archive",
                ["ForgeTrust.AppSurface.Evidence.Planner.1.0.0.nupkg"] = "caller-owned planner archive",
            };
            foreach (var (archiveName, contents) in sentinelFiles)
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(feed, archiveName), contents);

            var result = await InvokeAsync(["pack-candidate-feed", "--mode", "extend-neutral",
                "--repository", root, "--output", feed, "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve()]);

            Assert.Equal(1, result.ExitCode);
            Assert.StartsWith("Candidate feed preparation failed.", result.StandardError, StringComparison.Ordinal);
            Assert.Contains("The feed already contains 'ForgeTrust.AppSurface.Evidence.Planner'.",
                result.StandardError, StringComparison.Ordinal);
            Assert.Equal(sentinelFiles.Keys.Order(StringComparer.Ordinal),
                Directory.EnumerateFiles(feed).Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal));
            foreach (var (archiveName, contents) in sentinelFiles)
                Assert.Equal(contents, await File.ReadAllTextAsync(TestPathUtils.PathUnder(feed, archiveName)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("neutral")]
    [InlineData("reuse")]
    public async Task PackCandidateFeed_FreshModesRejectOccupiedOutputWithoutMutation(string mode)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-output-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            Directory.CreateDirectory(feed);
            var sentinel = TestPathUtils.PathUnder(feed, "caller-owned.txt");
            await File.WriteAllTextAsync(sentinel, "preserve this feed");

            var result = await InvokeAsync(PackCandidateFeedArguments(root, feed, mode));

            Assert.Equal(2, result.ExitCode);
            Assert.Contains("Invalid option: --output must be fresh",
                result.StandardError, StringComparison.Ordinal);
            Assert.Equal("preserve this feed", await File.ReadAllTextAsync(sentinel));
            Assert.Equal(["caller-owned.txt"], Directory.EnumerateFiles(feed)
                .Select(path => Path.GetFileName(path)!).ToArray());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("neutral", "wrong-name")]
    [InlineData("reuse", "missing")]
    public async Task PackCandidateFeed_RejectsWrongOrMissingSuppliedCliArchiveBeforeCreatingOutput(string mode, string failure)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-cli-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            var archive = failure == "wrong-name"
                ? TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.Cli.2.0.0.nupkg")
                : TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.Cli.1.0.0.nupkg");
            if (failure == "wrong-name") await File.WriteAllTextAsync(archive, "wrong-version archive");

            var result = await InvokeAsync(PackCandidateFeedArguments(root, feed, mode, archive));

            Assert.Equal(1, result.ExitCode);
            Assert.Contains(failure == "wrong-name"
                    ? "The supplied archive for 'ForgeTrust.AppSurface.Cli' must match the requested version."
                    : "Missing or nonregular supplied archive for 'ForgeTrust.AppSurface.Cli'.",
                result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(feed));
            Assert.Equal(failure == "wrong-name", File.Exists(archive));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackCandidateFeed_ExtendNeutralRejectsSuppliedCliArchiveWithoutChangingThePreparedFeed()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-extend-cli-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            Directory.CreateDirectory(feed);
            var cliArchive = TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Cli.1.0.0.nupkg");
            var sentinel = TestPathUtils.PathUnder(feed, "caller-owned.txt");
            var suppliedArchive = TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.Cli.1.0.0.nupkg");
            await File.WriteAllTextAsync(cliArchive, "prepared neutral CLI");
            await File.WriteAllTextAsync(sentinel, "prepared feed sentinel");
            await File.WriteAllTextAsync(suppliedArchive, "separate supplied archive");

            var result = await InvokeAsync(PackCandidateFeedArguments(root, feed, "extend-neutral", suppliedArchive));

            Assert.Equal(2, result.ExitCode);
            Assert.Contains("Invalid option: --package cannot be used with --mode extend-neutral",
                result.StandardError, StringComparison.Ordinal);
            Assert.Equal("prepared neutral CLI", await File.ReadAllTextAsync(cliArchive));
            Assert.Equal("prepared feed sentinel", await File.ReadAllTextAsync(sentinel));
            Assert.Equal(2, Directory.EnumerateFiles(feed).Count());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackCandidateFeed_NeutralCopiesProvidedCliArchiveAndPacksTheNeutralProjects()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-copy-").FullName;
        try
        {
            var repository = TestPathUtils.PathUnder(root, "repository");
            Directory.CreateDirectory(repository);
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            var suppliedArchive = TestPathUtils.PathUnder(root, "input", "ForgeTrust.AppSurface.Cli.1.0.0.nupkg");
            var suppliedBytes = System.Text.Encoding.UTF8.GetBytes("caller-supplied CLI archive bytes");
            Directory.CreateDirectory(TestPathUtils.PathUnder(root, "input"));
            await File.WriteAllBytesAsync(suppliedArchive, suppliedBytes);
            // A supplied archive does not establish that the library outputs exist.
            var commit = new string('a', 40);
            var stale = await InvokeAsync([.. PackCandidateFeedArguments(repository, feed, "neutral", suppliedArchive,
                noRestore: true), "--built-release-commit", commit]);
            Assert.Equal(1, stale.ExitCode);
            Assert.Contains("Missing or stale Release build output for 'ForgeTrust.AppSurface.Core'", stale.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(feed));

            await WritePackProjectAsync(repository,
                "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
                "ForgeTrust.AppSurface.Core");
            await WritePackProjectAsync(repository,
                "Evidence/ForgeTrust.AppSurface.Evidence.Contracts/ForgeTrust.AppSurface.Evidence.Contracts.csproj",
                "ForgeTrust.AppSurface.Evidence.Contracts");
            await WritePackProjectAsync(repository,
                "Evidence/ForgeTrust.AppSurface.Evidence.Coverage/ForgeTrust.AppSurface.Evidence.Coverage.csproj",
                "ForgeTrust.AppSurface.Evidence.Coverage");
            await WritePackProjectAsync(repository,
                "Coverage/ForgeTrust.AppSurface.Coverage/ForgeTrust.AppSurface.Coverage.csproj",
                "ForgeTrust.AppSurface.Coverage");

            var result = await InvokeAsync(PackCandidateFeedArguments(repository, feed, "neutral", suppliedArchive));

            Assert.True(result.ExitCode == 0, result.StandardError);
            Assert.Contains("Candidate feed prepared:", result.StandardOutput, StringComparison.Ordinal);
            Assert.Equal(suppliedBytes,
                await File.ReadAllBytesAsync(TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Cli.1.0.0.nupkg")));
            Assert.True(File.Exists(TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Core.1.0.0.nupkg")));
            Assert.True(File.Exists(TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Evidence.Contracts.1.0.0.nupkg")));
            Assert.True(File.Exists(TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Evidence.Coverage.1.0.0.nupkg")));
            Assert.True(File.Exists(TestPathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Coverage.1.0.0.nupkg")));
            var before = Directory.GetFiles(feed).Order(StringComparer.Ordinal).ToArray();
            var extension = await InvokeAsync([.. PackCandidateFeedArguments(repository, feed, "extend-neutral",
                noRestore: true), "--built-release-commit", commit]);
            Assert.Equal(1, extension.ExitCode);
            Assert.Contains("Missing or stale Release build output for 'ForgeTrust.AppSurface.Evidence.Planner'",
                extension.StandardError, StringComparison.Ordinal);
            Assert.Equal(before, Directory.GetFiles(feed).Order(StringComparer.Ordinal));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackCandidateFeed_ReturnsPackFailureAndRetainsItsLog()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-pack-failure-").FullName;
        try
        {
            var repository = TestPathUtils.PathUnder(root, "repository");
            Directory.CreateDirectory(repository);
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            await WritePackProjectAsync(repository, "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                "ForgeTrust.AppSurface.Cli", failPack: true);

            var result = await InvokeAsync(PackCandidateFeedArguments(repository, feed, "neutral"));

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("Candidate stage 'pack-ForgeTrust.AppSurface.Cli' exited with code", result.StandardError,
                StringComparison.Ordinal);
            Assert.Contains("controlled candidate pack failure", result.StandardError, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(feed, "ForgeTrust.AppSurface.Cli.1.0.0.nupkg"));
            var log = Assert.Single(Directory.EnumerateFiles(TestPathUtils.PathUnder(feed, "pack-logs")));
            Assert.Contains("controlled candidate pack failure", await File.ReadAllTextAsync(log), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task PackCandidateFeed_RejectsSuccessfulPackThatProducesNoArchive()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-no-archive-").FullName;
        try
        {
            var repository = TestPathUtils.PathUnder(root, "repository");
            Directory.CreateDirectory(repository);
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            var project = await WritePackProjectAsync(repository, "Cli/ForgeTrust.AppSurface.Cli/ForgeTrust.AppSurface.Cli.csproj",
                "ForgeTrust.AppSurface.Cli", removeArchiveAfterPack: true);
            var restore = await RunAsync(TestDotnetHost.Resolve(), ["restore", project], repository);
            Assert.True(restore.ExitCode == 0, restore.StandardError);

            var result = await InvokeAsync(PackCandidateFeedArguments(repository, feed, "neutral", noRestore: true));

            Assert.Equal(1, result.ExitCode);
            Assert.Contains("Candidate stage 'pack-ForgeTrust.AppSurface.Cli' did not produce a regular archive for 'ForgeTrust.AppSurface.Cli'.",
                result.StandardError, StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFiles(feed, "ForgeTrust.AppSurface.Cli.1.0.0.nupkg"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("invalid-mode")]
    [InlineData("unsupported-option")]
    [InlineData("missing-host")]
    public async Task PackCandidateFeed_RejectsInvalidDispatchBeforeCreatingOutput(string failure)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-candidate-feed-arguments-").FullName;
        try
        {
            var feed = TestPathUtils.PathUnder(root, "candidate-feed");
            var args = PackCandidateFeedArguments(root, feed, failure == "invalid-mode" ? "invalid" : "neutral").ToList();
            if (failure == "unsupported-option") args.AddRange(["--report", TestPathUtils.PathUnder(root, "unused-report.json")]);
            if (failure == "missing-host") args[args.IndexOf("--dotnet") + 1] = TestPathUtils.PathUnder(root, "missing-dotnet");

            var result = await InvokeAsync(args.ToArray());

            Assert.Equal(2, result.ExitCode);
            Assert.Contains(failure switch { "invalid-mode" => "--mode", "missing-host" => "dotnet", _ => "--report" }, result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(feed));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task LocalPlanRejectsPackedProofFeedBeforeWritingEvidence()
    {
        using var fixture = new NativeCaptureFixture();
        var output = TestPathUtils.PathUnder(fixture.Root, "evidence");
        var result = await InvokeAsync(["local-plan", "--output", output, "--feed", fixture.Root]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--feed", result.StandardError, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task NativeContractVersion_IsRejectedOutsideRepositoryEvidenceRun()
    {
        using var fixture = new NativeCaptureFixture();
        var package = Path.Join(fixture.Root, "candidate.nupkg");
        await File.WriteAllBytesAsync(package, []);
        var output = Path.Join(fixture.Root, "evidence");
        var result = await InvokeAsync(["package-recipe", "--package", package, "--version", "1.0.0", "--source-commit", new string('a', 40),
            "--dotnet", TestDotnetHost.Resolve(), "--output", output, "--mode", "storage", "--scratch-parent", fixture.Root,
            "--native-coverage-contract-version", "3"]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--native-coverage-contract-version", result.StandardError, StringComparison.Ordinal);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CollectCoverage_DispatchesExplicitInputsWithoutClosingAcceptance(bool history, bool relativeHistory)
    {
        using var fixture = new NativeCaptureFixture();
        var output = Path.Join(fixture.Root, "collection");
        var timings = Path.Join(fixture.Root, "prior-timings.json");
        var args = new List<string> { "collect-coverage", "--repository", fixture.Repository,
            "--dotnet", TestDotnetHost.Resolve(), "--output", output };
        if (history) args.AddRange(["--coverage-schedule-timings", relativeHistory ? Path.GetRelativePath(Directory.GetCurrentDirectory(), timings) : timings]);
        RepositoryCheckSettings? observed = null;
        using var cancellation = new CancellationTokenSource();

        var result = await Program.RunAsync(args.ToArray(), cancellation.Token, (settings, token) =>
        {
            observed = settings;
            cancellation.Cancel();
            Assert.True(token.IsCancellationRequested);
            return Task.CompletedTask;
        });

        Assert.Equal(0, result);
        Assert.NotNull(observed);
        Assert.Equal(fixture.Repository, observed.RepositoryRoot);
        Assert.Equal(TestDotnetHost.Resolve(), observed.DotnetPath);
        Assert.Equal(output, observed.OutputDirectory);
        Assert.Equal(history ? timings : null, observed.CoverageScheduleTimingsPath);
        Assert.Null(observed.NativeCoverageDirectory);
        Assert.Null(observed.DiffFile);
        Assert.Null(observed.EvidenceAttempt);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CollectCoverage_ForwardsTheInstalledCliNativeSelectionAndOptionalObservationDirectoryWithoutClosingAcceptance(
        bool includeKeycloak, bool includeObservation)
    {
        using var fixture = new NativeCaptureFixture();
        var output = TestPathUtils.PathUnder(fixture.Root, "collection");
        var host = TestDotnetHost.Resolve();
        var observation = includeObservation ? TestPathUtils.PathUnder(fixture.Root, "observation") : null;
        var args = new List<string> { "collect-coverage", "--repository", fixture.Repository,
            "--dotnet", host, "--coverage-cli", host, "--output", output, "--evidence-attempt", "2" };
        if (includeKeycloak) args.AddRange(["--include-keycloak-native", "true"]);
        if (observation is not null)
        {
            Directory.CreateDirectory(observation);
            args.AddRange(["--observation-coverage-directory", observation]);
        }
        RepositoryCheckSettings? observed = null;

        var result = await Program.RunAsync(args.ToArray(), collectCoverage: (settings, _) =>
        {
            observed = settings;
            return Task.CompletedTask;
        });

        Assert.Equal(0, result);
        Assert.NotNull(observed);
        Assert.Equal(host, observed.CoverageCliPath);
        Assert.Equal(includeKeycloak, observed.IncludeKeycloakNativeCoverage);
        Assert.Equal(2, observed.EvidenceAttempt);
        Assert.Equal(observation, observed.ObservationCoverageDirectory);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("relative observation directory")]
    [InlineData("missing observation directory")]
    [InlineData("missing installed CLI")]
    [InlineData("wrong operation")]
    public async Task CollectCoverage_RejectsInvalidObservationInputsBeforeDispatch(string defect)
    {
        using var fixture = new NativeCaptureFixture();
        var output = TestPathUtils.PathUnder(fixture.Root, "collection");
        var observation = defect == "relative observation directory" ? "." : TestPathUtils.PathUnder(fixture.Root, "observation");
        var host = TestDotnetHost.Resolve();
        var args = new List<string> { defect == "wrong operation" ? "local-plan" : "collect-coverage",
            "--repository", fixture.Repository, "--dotnet", host, "--observation-coverage-directory", observation };
        if (defect is "missing installed CLI" or "wrong operation")
            Directory.CreateDirectory(observation);
        if (defect != "wrong operation")
        {
            args.AddRange(["--output", output]);
            if (defect != "missing installed CLI") args.AddRange(["--coverage-cli", host]);
        }
        var dispatched = false;

        var result = await InvokeAsync(args.ToArray(), collectCoverage: (_, _) =>
        {
            dispatched = true;
            return Task.CompletedTask;
        });

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("--observation-coverage-directory", result.StandardError, StringComparison.Ordinal);
        Assert.False(dispatched);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("unsupported-option")]
    [InlineData("zero-attempt")]
    [InlineData("signed-attempt")]
    [InlineData("text-attempt")]
    [InlineData("missing-repository")]
    [InlineData("missing-host")]
    [InlineData("missing-output")]
    [InlineData("invalid-keycloak-selection")]
    public async Task CollectCoverage_RejectsInvalidOptionsBeforeDispatch(string failure)
    {
        using var fixture = new NativeCaptureFixture();
        var output = Path.Join(fixture.Root, "collection");
        var args = new List<string> { "collect-coverage" };
        if (failure != "missing-repository") args.AddRange(["--repository", fixture.Repository]);
        if (failure != "missing-host") args.AddRange(["--dotnet", TestDotnetHost.Resolve()]);
        if (failure != "missing-output") args.AddRange(["--output", output]);
        if (failure == "unsupported-option") args.AddRange(["--diff-file", "local.patch"]);
        if (failure == "invalid-keycloak-selection") args.AddRange(["--include-keycloak-native", "false"]);
        if (failure == "zero-attempt") args.AddRange(["--evidence-attempt", "0"]);
        if (failure == "signed-attempt") args.AddRange(["--evidence-attempt", "+1"]);
        if (failure == "text-attempt") args.AddRange(["--evidence-attempt", "latest"]);

        var result = await Program.RunAsync(args.ToArray(), collectCoverage: (_, _) =>
            throw new Xunit.Sdk.XunitException("Invalid input must not start collection."));

        Assert.Equal(2, result);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("file")]
    [InlineData("unsupported-option")]
    public async Task Collect_RejectsOutputCollisionOrUnsupportedOptionsWithoutModifyingCallerInput(string failure)
    {
        using var fixture = new NativeCaptureFixture();
        var output = Path.Join(fixture.Root, "collection");
        if (failure == "directory") Directory.CreateDirectory(output);
        if (failure == "file") await File.WriteAllTextAsync(output, "caller-owned");
        var args = new List<string> { "collect", "--repository", fixture.Repository, "--event-file", "event.json",
            "--event-name", "push", "--output", output };
        if (failure == "unsupported-option") args.AddRange(["--scope", "coverage"]);

        var result = await InvokeAsync(args.ToArray());

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(failure == "unsupported-option" ? "--scope" : "--output", result.StandardError, StringComparison.Ordinal);
        if (failure == "file") Assert.Equal("caller-owned", await File.ReadAllTextAsync(output));
        if (failure == "directory") Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        if (failure == "unsupported-option") Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData("local")]
    [InlineData("local-plan")]
    public async Task LocalOperations_DispatchToSharedPolicyAndCompleteAnEmptyInventory(string operation)
    {
        using var fixture = new NativeCaptureFixture();
        var output = Path.Join(fixture.Root, "local-evidence");
        var policy = Path.Join(fixture.Root, "policy.json");
        File.Copy(Path.Join(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), ".github", "evidence.policy.json"), policy);

        var result = await InvokeAsync([operation, "--repository", fixture.Repository,
            "--base", fixture.Commit, "--policy", policy, "--output", output]);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("No local changes", result.StandardOutput, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Join(output, "proof", "evidence-manifest.json")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(output, "native-validation-receipt.json")));
    }

    [Fact]
    public async Task CaptureNative_UsesRealCheckoutAndWritesBoundIdentityReceipt()
    {
        using var fixture = new NativeCaptureFixture();
        var sdk = await RunAsync(TestDotnetHost.Resolve(), ["--version"], fixture.Repository);
        Assert.Equal(0, sdk.ExitCode);
        var runValues = new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = "example/native-capture-tests",
            ["GITHUB_RUN_ID"] = "123456",
            ["GITHUB_RUN_ATTEMPT"] = "2",
        };
        var previous = runValues.ToDictionary(pair => pair.Key, pair => Environment.GetEnvironmentVariable(pair.Key));
        try
        {
            foreach (var (key, value) in runValues) Environment.SetEnvironmentVariable(key, value);
            var result = await InvokeAsync(["capture-native", "--repository", fixture.Repository,
                "--report", fixture.Report, "--raw-report", fixture.RawReport, "--output", fixture.Output,
                "--dotnet", TestDotnetHost.Resolve()]);

            Assert.True(result.ExitCode == 0, result.StandardError);
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(fixture.Output, "manifest.json")));
            var root = manifest.RootElement;
            Assert.Equal(fixture.Commit, root.GetProperty("commit").GetString());
            Assert.Equal(fixture.Tree, root.GetProperty("tree").GetString());
            Assert.Equal(sdk.StandardOutput.Trim(), root.GetProperty("sdk").GetString());
            Assert.Equal("native", root.GetProperty("scope").GetString());
            Assert.Equal(OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Darwin" : "Linux",
                root.GetProperty("platform").GetString());
            Assert.Equal(runValues.Count, root.GetProperty("run").EnumerateObject().Count());
            foreach (var (key, value) in runValues) Assert.Equal(value, root.GetProperty("run").GetProperty(key).GetString());
            Assert.Equal(["collector.cobertura.xml", "coverage.cobertura.xml"],
                root.GetProperty("files").EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
            Assert.True(File.Exists(Path.Join(fixture.Output, "collector.cobertura.xml")));
            Assert.True(File.Exists(Path.Join(fixture.Output, "coverage.cobertura.xml")));
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Theory]
    [InlineData("dirty")]
    [InlineData("missing-host")]
    [InlineData("unsupported-option")]
    [InlineData("missing-project-inventory")]
    public async Task CaptureNative_RejectsInvalidCheckoutOrOptions(string failure)
    {
        using var fixture = new NativeCaptureFixture();
        var runValues = new Dictionary<string, string?>
        {
            ["GITHUB_REPOSITORY"] = "example/native-capture-tests",
            ["GITHUB_RUN_ID"] = "123456",
            ["GITHUB_RUN_ATTEMPT"] = "2",
        };
        var previous = runValues.ToDictionary(pair => pair.Key, pair => Environment.GetEnvironmentVariable(pair.Key));
        var args = new List<string> { "capture-native", "--repository", fixture.Repository,
            "--report", fixture.Report, "--raw-report", fixture.RawReport, "--output", fixture.Output,
            "--dotnet", failure == "missing-host" ? Path.Join(fixture.Root, "missing-dotnet") : TestDotnetHost.Resolve() };
        if (failure == "dirty") await File.WriteAllTextAsync(Path.Join(fixture.Repository, "dirty.txt"), "dirty");
        if (failure == "unsupported-option") args.AddRange(["--scope", "native"]);
        if (failure == "missing-project-inventory")
        {
            await File.WriteAllTextAsync(Path.Join(fixture.Repository, "ForgeTrust.AppSurface.slnx"), "<Solution />");
            fixture.AmendSolutionCommit();
            Assert.Empty(fixture.RunGit("status", "--porcelain"));
            foreach (var (key, value) in runValues) Environment.SetEnvironmentVariable(key, value);
        }

        try
        {
            var result = await InvokeAsync(args.ToArray());

            Assert.Equal(failure is "unsupported-option" or "missing-host" ? 2 : 1, result.ExitCode);
            Assert.Contains(failure switch
            {
                "dirty" => "InvalidOperationException",
                "missing-host" => "--dotnet",
                "unsupported-option" => "--scope",
                "missing-project-inventory" => "ArgumentException",
                _ => throw new ArgumentOutOfRangeException(nameof(failure)),
            }, result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(fixture.Output));
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Theory]
    [InlineData("package-recipe --unknown value", "--unknown")]
    [InlineData("package-recipe --package candidate.nupkg", "--output")]
    [InlineData("package-recipe --package first.nupkg --package second.nupkg", "multiple")]
    [InlineData("package-recipe --package", "--package")]
    public async Task InvalidRecipeArguments_ReturnTwoWithADiagnostic(string commandLine, string diagnostic)
    {
        var result = await InvokeAsync(commandLine.Split(' '));

        Assert.Equal(2, result.ExitCode);
        Assert.Contains(diagnostic, result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExistingOutput_ReturnsTwoAndPreservesCallerFiles()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-output-").FullName;
        try
        {
            var output = TestPathUtils.PathUnder(root, "evidence");
            Directory.CreateDirectory(output);
            var sentinel = TestPathUtils.PathUnder(output, "caller-owned.txt");
            await File.WriteAllTextAsync(sentinel, "preserve me");

            var result = await InvokeAsync(["package-recipe", "--package", TestPathUtils.PathUnder(root, "candidate.nupkg"), "--version", "1.0.0",
                "--source-commit", new string('a', 40), "--dotnet", TestDotnetHost.Resolve(), "--output", output]);

            Assert.Equal(2, result.ExitCode);
            Assert.Contains("--output", result.StandardError, StringComparison.Ordinal);
            Assert.Equal("preserve me", await File.ReadAllTextAsync(sentinel));
            Assert.DoesNotContain("evidence-plan.json", Directory.EnumerateFiles(output).Select(Path.GetFileName));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CanceledInvocation_Returns130AndDoesNotPublishPartialOutput()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-cancel-").FullName;
        try
        {
            await File.WriteAllBytesAsync(Path.Join(root, "candidate.nupkg"), []);
            var output = Path.Join(root, "evidence");
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var result = await InvokeAsync(["package-recipe", "--package", TestPathUtils.PathUnder(root, "candidate.nupkg"), "--version", "1.0.0",
                "--source-commit", new string('a', 40), "--dotnet", TestDotnetHost.Resolve(), "--output", output], cancellation.Token);

            Assert.True(result.ExitCode == 130, result.StandardError);
            Assert.Contains("Validation cancelled; nothing was marked passed.", result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("storage")]
    [InlineData("consumer")]
    public async Task MinimalCandidate_ProducesRecipeReceiptThroughInternalOrchestration(string mode)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-plan-").FullName;
        try
        {
            var package = Path.Join(root, "candidate.nupkg");
            await File.WriteAllBytesAsync(package, []);
            var output = Path.Join(root, "evidence");
            var result = await InvokeAsync(["package-recipe", "--package", package, "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve(), "--output", output, "--mode", mode, "--scratch-parent", root,
                "--maximum-scratch-bytes", "1048576", "--minimum-free-bytes", "0"]);

            Assert.Equal(1, result.ExitCode);
            Assert.True(File.Exists(Path.Join(output, "evidence-plan.json")));
            var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "evidence-plan.json")));
            var receipt = NativeValidationReceiptCodec.Deserialize(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "native-validation-receipt.json")));
            Assert.True(NativeValidationReceiptCodec.Verify(plan, receipt));
            Assert.Equal("failed", receipt.RunOutcome);
            Assert.Equal("none", receipt.EvidenceHostClaim);
            Assert.Equal("none", receipt.EvidenceHostEligibility);
            Assert.False(receipt.EvidenceHostProofProduced);
            Assert.False(File.Exists(TestPathUtils.PathUnder(output, "evidence-manifest.json")));
            Assert.Contains(mode == "storage" ? "packed-storage" : "installed-consumer", result.StandardOutput, StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FanInRequest_AddsRequiredNativeVerificationToTheRecipeReceipt(bool tampered)
    {
        using var fixture = new EvidenceCoverageFanInTests.FanInFixture();
        await fixture.WriteMinimalBundleAsync();
        if (tampered)
        {
            var gate = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(fixture.ComposedGate))!;
            gate["passed"] = false;
            await File.WriteAllTextAsync(fixture.ComposedGate, gate.ToJsonString());
        }
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-fanin-").FullName;
        try
        {
            var package = Path.Join(root, "candidate.nupkg");
            await File.WriteAllBytesAsync(package, []);
            var request = Path.Join(root, "fan-in.json");
            await File.WriteAllTextAsync(request, JsonSerializer.Serialize(fixture.Request, Program.JsonOptions));
            var output = Path.Join(root, "evidence");

            var result = await InvokeAsync(["package-recipe", "--package", package, "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve(), "--output", output, "--mode", "storage", "--scratch-parent", root,
                "--fan-in-request", request]);

            Assert.Equal(1, result.ExitCode); // Invalid storage package must still prevent completion.
            var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(Path.Join(output, "evidence-plan.json")));
            var receipt = NativeValidationReceiptCodec.Deserialize(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output, "native-validation-receipt.json")));
            Assert.True(NativeValidationReceiptCodec.Verify(plan, receipt));
            var native = Assert.Single(receipt.Journeys, producer => producer.ProducerId == "native-fan-in");
            Assert.Equal(tampered ? "failed" : "passed", native.Outcome);
            Assert.Equal(tampered ? [] : new[] { "coverage/verified-native-fan-in@1" }, native.SatisfiedAssertionIds);
            Assert.Equal("failed", receipt.RunOutcome); // Invalid storage package must still prevent success.
            Assert.Equal("none", receipt.EvidenceHostClaim);
            Assert.Equal("none", receipt.EvidenceHostEligibility);
            Assert.False(receipt.EvidenceHostProofProduced);
            Assert.True(File.Exists(Path.Join(output, "artifacts/native-fan-in/proof/result.json")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("--mode", "unknown")]
    [InlineData("--version", " ")]
    [InlineData("--dotnet", "missing-dotnet")]
    [InlineData("--consumer-profile", "null")]
    [InlineData("--fan-in-request", "null")]
    public async Task InvalidExecutionInputs_CannotPublishACompleteClaim(string option, string value)
    {
        var root = Directory.CreateTempSubdirectory("appsurface-native-program-invalid-").FullName;
        try
        {
            var output = Path.Join(root, "evidence");
            var args = new List<string> { "package-recipe", "--package", TestPathUtils.PathUnder(root, "candidate.nupkg"), "--version", "1.0.0", "--source-commit", new string('a', 40),
                "--dotnet", TestDotnetHost.Resolve(), "--output", output };
            if (option is "--consumer-profile" or "--fan-in-request")
            {
                var json = Path.Join(root, "input.json");
                await File.WriteAllTextAsync(json, value);
                args.AddRange([option, json]);
            }
            else if (option == "--dotnet") args[args.IndexOf(option) + 1] = Path.Join(root, value);
            else if (option == "--version") args[args.IndexOf(option) + 1] = value;
            else args.AddRange([option, value]);

            var result = await InvokeAsync(args.ToArray());

            var invalidContent = option is "--consumer-profile" or "--fan-in-request";
            Assert.Equal(invalidContent ? 1 : 2, result.ExitCode);
            Assert.Contains(invalidContent ? "InvalidDataException" : option, result.StandardError, StringComparison.Ordinal);
            Assert.False(Directory.Exists(output));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string[] PackCandidateFeedArguments(string repository, string feed, string mode,
        string? packageArchive = null, bool noRestore = false)
    {
        var arguments = new List<string>
        {
            "pack-candidate-feed", "--mode", mode, "--repository", repository,
            "--output", feed, "--version", "1.0.0", "--source-commit", new string('a', 40),
            "--dotnet", TestDotnetHost.Resolve(),
        };
        if (packageArchive is not null) arguments.AddRange(["--package", packageArchive]);
        if (noRestore) arguments.AddRange(["--no-restore", "true"]);
        return [.. arguments];
    }

    private static async Task<string> WritePackProjectAsync(string repository, string relativeProjectPath,
        string packageId, bool failPack = false, bool removeArchiveAfterPack = false)
    {
        var project = TestPathUtils.PathUnder(repository, relativeProjectPath.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository, "NuGet.Config"),
            "<configuration><packageSources><clear /></packageSources></configuration>");

        var failureTarget = failPack
            ? "<Target Name=\"FailCandidatePack\" BeforeTargets=\"GenerateNuspec\"><Error Text=\"controlled candidate pack failure\" /></Target>"
            : "";
        var outputRemovalTarget = removeArchiveAfterPack
            ? "<Target Name=\"RemoveCandidateArchive\" AfterTargets=\"Pack\"><Delete Files=\"$(PackageOutputPath)/$(PackageId).$(PackageVersion).nupkg\" /></Target>"
            : "";
        // Keep real NuGet targets, archive creation and pack hooks. These dispatch cases need only
        // a content file. The packed consumer journey separately verifies the compiled assemblies.
        var projectContents = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <PackageId>{packageId}</PackageId>
                <NuGetAudit>false</NuGetAudit>
                <NoBuild>true</NoBuild>
                <IncludeBuildOutput>false</IncludeBuildOutput>
                <SuppressDependenciesWhenPacking>true</SuppressDependenciesWhenPacking>
              </PropertyGroup>
              <ItemGroup>
                <None Include="$(MSBuildProjectFullPath)" Pack="true" PackagePath="tools/" />
              </ItemGroup>
              {failureTarget}
              {outputRemovalTarget}
            </Project>
            """;
        await File.WriteAllTextAsync(project, projectContents);
        return project;
    }

    private static async Task<InvocationResult> InvokeAsync(
        string[] args,
        CancellationToken cancellationToken = default,
        CoverageCollector? collectCoverage = null)
    {
        using var console = new FakeInMemoryConsole();
        var exitCode = await Program.RunAsync(args, cancellationToken, collectCoverage, console);
        return new InvocationResult(exitCode, console.ReadOutputString(), console.ReadErrorString());
    }

    private static async Task<ProcessResult> RunAsync(string executable, string[] arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start process.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return new ProcessResult(process.ExitCode, stdout, stderr);
    }

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

    private sealed class NativeCaptureFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("appsurface-native-capture-").FullName;
        public string Repository => Path.Join(Root, "repo");
        public string Report => Path.Join(Root, "normalized.xml");
        public string RawReport => Path.Join(Root, "raw.xml");
        public string Output => Path.Join(Root, "capture");
        public string Commit { get; private set; }
        public string Tree { get; private set; }
        public NativeCaptureFixture()
        {
            Directory.CreateDirectory(Repository);
            File.WriteAllText(Path.Join(Repository, "ForgeTrust.AppSurface.slnx"),
                "<Solution><Project Path=\"tests/Fixture.Tests/Fixture.Tests.csproj\" /></Solution>");
            File.WriteAllText(Path.Join(Repository, "tracked.txt"), "tracked");
            var xml = $"<coverage lines-valid=\"1\" lines-covered=\"1\" branches-valid=\"0\" branches-covered=\"0\"><sources /><packages><package name=\"Fixture\"><classes><class name=\"Fixture\" filename=\"{Path.Join(Repository, "tracked.txt").Replace("\\", "/")}\"><methods /><lines><line number=\"1\" hits=\"1\" /></lines></class></classes></package></packages></coverage>";
            File.WriteAllText(Report, xml);
            File.WriteAllText(RawReport, xml);
            RunGit("init");
            RunGit("config", "user.email", "tests@example.invalid");
            RunGit("config", "user.name", "Evidence Tests");
            RunGit("add", "ForgeTrust.AppSurface.slnx", "tracked.txt");
            RunGit("commit", "-m", "fixture");
            Commit = RunGit("rev-parse", "HEAD").Trim();
            Tree = RunGit("rev-parse", "HEAD^{tree}").Trim();
        }

        public void AmendSolutionCommit()
        {
            RunGit("add", "ForgeTrust.AppSurface.slnx");
            RunGit("commit", "--amend", "--no-edit");
            Commit = RunGit("rev-parse", "HEAD").Trim();
            Tree = RunGit("rev-parse", "HEAD^{tree}").Trim();
        }

        public string RunGit(params string[] args)
        {
            var startInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = Repository,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var argument in args) startInfo.ArgumentList.Add(argument);
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start git.");
            var stdout = process.StandardOutput.ReadToEnd();
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException(stderr);
            return stdout;
        }

        public void Dispose() => NativeEvidenceTestDirectory.Delete(Root);
    }

    private sealed record InvocationResult(int ExitCode, string StandardOutput, string StandardError);
}

[CollectionDefinition("Native evidence program", DisableParallelization = true)]
public sealed class NativeEvidenceProgramCollection;
