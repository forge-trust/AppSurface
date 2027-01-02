using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Validation;
using ForgeTrust.AppSurface.Testing;
using Xunit.Abstractions;
using ValidationProgram = ForgeTrust.AppSurface.Evidence.Validation.Program;

namespace ForgeTrust.AppSurface.Aspire.Tests;

[Trait("TestHost", "candidate-packaging")]
[Collection(CandidatePackagingCollection.Name)]
public sealed class EvidencePackedReuseJourneyTests(ITestOutputHelper output)
{
    private const string DiagnosticsParentVariable = "APPSURFACE_PACKED_JOURNEY_DIAGNOSTICS";
    private const string FeedVariable = "APPSURFACE_PACKED_JOURNEY_FEED";
    private const string VersionVariable = "APPSURFACE_PACKED_JOURNEY_VERSION";

    [Fact]
    public void PhysicalDirectoryPreservesFilesystemRoots()
    {
        var temporaryRoot = new DirectoryInfo(Path.GetTempPath()).Root;
        var applicationRoot = new DirectoryInfo(AppContext.BaseDirectory).Root;

        Assert.Equal(temporaryRoot.FullName, TestPathUtils.ResolveDirectoryAliases(temporaryRoot.FullName));
        Assert.Equal(applicationRoot.FullName, TestPathUtils.ResolveDirectoryAliases(applicationRoot.FullName));
    }

    [Fact]
    public void DiagnosticsParentRejectsRelativeMissingAndCheckoutDirectories()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        Assert.Throws<ArgumentException>(() => CreateScratchDirectory(repository, "relative-diagnostics"));
        Assert.Throws<ArgumentException>(() => CreateScratchDirectory(repository,
            Path.Join(Path.GetTempPath(), "missing-diagnostics-" + Guid.NewGuid().ToString("N"))));
        Assert.Throws<ArgumentException>(() => CreateScratchDirectory(repository, repository));
        Assert.Throws<ArgumentException>(() => CreateScratchDirectory(repository, AppContext.BaseDirectory));
    }

    [Fact]
    public void DiagnosticsContainmentUsesDirectoryIdentityOnTheActualVolume()
    {
        var root = Directory.CreateTempSubdirectory("packed-case-containment-").FullName;
        try
        {
            var checkout = Directory.CreateDirectory(Path.Join(root, "CheckoutMixedCase")).FullName;
            var alias = Directory.CreateDirectory(Path.Join(root, "checkoutmixedcase")).FullName;
            using var checkoutLease = CoverageRunOutputLease.AcquireArtifactDirectory(checkout, false, false)!;
            using var aliasLease = CoverageRunOutputLease.AcquireArtifactDirectory(alias, false, false)!;
            if (checkoutLease.ArtifactDirectoryIdentity == aliasLease.ArtifactDirectoryIdentity)
            {
                Assert.Throws<ArgumentException>(() => CreateScratchDirectory(checkout, alias));
                var child = Directory.CreateDirectory(Path.Join(alias, "nested")).FullName;
                Assert.Throws<ArgumentException>(() => CreateScratchDirectory(checkout, child));
            }
            else
            {
                var scratch = CreateScratchDirectory(checkout, alias);
                Assert.True(Directory.Exists(scratch));
                NativeEvidenceTestDirectory.Delete(scratch);
            }
        }
        finally
        {
            NativeEvidenceTestDirectory.Delete(root);
        }
    }

    [Fact]
    public void DiagnosticsParentReceivesUniquePrivateChildrenAndPreservesExistingFiles()
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var parent = Directory.CreateTempSubdirectory("packed-diagnostics-parent-").FullName;
        try
        {
            var sentinel = Path.Join(parent, "sentinel.txt");
            File.WriteAllText(sentinel, "caller-owned");
            var first = CreateScratchDirectory(repository, parent);
            var second = CreateScratchDirectory(repository, parent);
            Assert.NotEqual(first, second);
            Assert.Equal(TestPathUtils.ResolveDirectoryAliases(parent), Directory.GetParent(first)!.FullName);
            Assert.True(Directory.Exists(first));
            Assert.True(Directory.Exists(second));
            if (OperatingSystem.IsWindows())
            {
                var security = new DirectoryInfo(first).GetAccessControl();
                Assert.True(security.AreAccessRulesProtected);
                Assert.Equal(WindowsIdentity.GetCurrent().User, security.GetOwner(typeof(SecurityIdentifier)));
                var rule = Assert.Single(security.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
                Assert.Equal(WindowsIdentity.GetCurrent().User, rule.IdentityReference);
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
                Assert.Equal(InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, rule.InheritanceFlags);
            }
            else
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(first));
            }
            NativeEvidenceTestDirectory.Delete(first);
            NativeEvidenceTestDirectory.Delete(second);
            Assert.Equal("caller-owned", File.ReadAllText(sentinel));
        }
        finally
        {
            NativeEvidenceTestDirectory.Delete(parent);
        }
    }

    [Fact]
    public async Task RejectedPreparedFeedReportsExitCodeAndDiagnosticsWithoutAProofReport()
    {
        var scratch = Directory.CreateTempSubdirectory("rejected-packed-journey-").FullName;
        try
        {
            var feed = Directory.CreateDirectory(TestPathUtils.PathUnder(scratch, "empty-feed")).FullName;
            var proofRoot = TestPathUtils.PathUnder(scratch, "proof");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var result = await ValidationProgram.RunAsync(
                ["reuse-package-proof", "--feed", feed, "--version", "0.1.0-test",
                    "--output", proofRoot, "--dotnet", TestDotnetHost.ResolveExisting(), "--source-commit",
                    "0123456789abcdef0123456789abcdef01234567"], deadline.Token);

            Assert.Equal(1, result);
            Assert.False(Directory.Exists(proofRoot));
            var reportPath = TestPathUtils.PathUnder(proofRoot, "proof.json");
            var failure = await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(
                () => ReadJourneyReportAsync(result, reportPath, scratch, deadline.Token));
            Assert.Contains("Packed journey exited with code 1.", failure.Message, StringComparison.Ordinal);
            Assert.Contains(scratch, failure.Message, StringComparison.Ordinal);
        }
        finally
        {
            NativeEvidenceTestDirectory.Delete(scratch);
        }
    }

    [PinnedSdkFact]
    public async Task ActualPackedConsumersRestoreTheOriginalReportsAndSkipWarmHostStartup()
    {
        var started = Stopwatch.GetTimestamp();
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        // Assembly.Location uses the physical path on macOS; pin scratch to the same spelling
        // before the proof compares the independently loaded consumer assemblies to their root.
        var scratch = CreateScratchDirectory(repository, Environment.GetEnvironmentVariable(DiagnosticsParentVariable));
        var work = TestPathUtils.PathUnder(scratch, "work");
        var proofRoot = TestPathUtils.PathUnder(work, "proof");
        var dotnet = TestDotnetHost.ResolveExisting();
        using var progress = PackedProofProgress.TryCreate(TestPathUtils.PathUnder(scratch, "fixture-progress.jsonl"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var passed = false;
        try
        {
            Directory.CreateDirectory(work);
            var git = PackedProofProcess.CreateStartInfo("git", ["rev-parse", "HEAD"], repository);
            var source = await PackedProofProcess.RunAsync("source", git, TestPathUtils.PathUnder(scratch, "source.log"), deadline.Token);
            Assert.True(source.ExitCode == 0, $"Source lookup failed. Retained logs: {scratch}");
            var commit = source.StandardOutput.Trim();
            var feed = Environment.GetEnvironmentVariable(FeedVariable);
            var feedSource = feed is null ? "local" : "prepared";
            var version = Environment.GetEnvironmentVariable(VersionVariable);
            var builtCommit = Environment.GetEnvironmentVariable("APPSURFACE_PACKED_JOURNEY_BUILT_COMMIT");
            if (builtCommit is not null && (feed is not null || version is not null))
                throw new InvalidOperationException("The solution build cannot be combined with a prepared packed feed.");
            if (feed is null && version is null)
            {
                feed = TestPathUtils.PathUnder(work, "feed");
                version = "0.0.0-packed-test." + Guid.NewGuid().ToString("N");
                // The test project's reference graph already restored the package projects.
                await PackedCandidateFeed.PrepareAsync(new(repository, dotnet, feed, version, commit,
                    PackedCandidateFeed.Mode.Reuse, LogDirectory: scratch, NoRestore: true)
                {
                    BuiltReleaseCommit = builtCommit,
                }, deadline.Token);
            }
            else if (feed is null || !Path.IsPathFullyQualified(feed) || string.IsNullOrWhiteSpace(version))
                throw new InvalidOperationException($"Set {FeedVariable} to an absolute feed path and {VersionVariable} to its version.");

            var proofStarted = Stopwatch.GetTimestamp();
            progress?.Record("consumer-proof", "started");
            var result = await ValidationProgram.RunAsync(
                ["reuse-package-proof", "--feed", feed, "--version", version,
                    "--output", proofRoot, "--dotnet", dotnet, "--source-commit", commit], deadline.Token);
            var validationStarted = Stopwatch.GetTimestamp();
            progress?.Record("consumer-proof", "completed", result);
            var reportPath = TestPathUtils.PathUnder(proofRoot, "proof.json");
            progress?.Record("test-proof-validation", "started");
            var report = await ReadJourneyReportAsync(result, reportPath, scratch, deadline.Token);
            AssertJourneyProof(report, proofRoot, commit);
            progress?.Record("test-proof-validation", "completed");
            output.WriteLine($"Packed journey ({feedSource} feed) " +
                $"setup {Stopwatch.GetElapsedTime(started, proofStarted).TotalMilliseconds:F0} ms, " +
                $"consumer proof {Stopwatch.GetElapsedTime(proofStarted, validationStarted).TotalMilliseconds:F0} ms, " +
                $"report checks {Stopwatch.GetElapsedTime(validationStarted).TotalMilliseconds:F0} ms.");
            passed = true;
        }
        finally
        {
            if (passed)
            {
                var cleanupStarted = Stopwatch.GetTimestamp();
                // Keep the marker outside the payload being removed so a watchdog can retain it.
                progress?.Record("fixture-cleanup", "started");
                NativeEvidenceTestDirectory.Delete(work);
                progress?.Record("fixture-cleanup", "completed");
                progress?.Dispose();
                NativeEvidenceTestDirectory.Delete(scratch);
                output.WriteLine($"Packed journey cleanup {Stopwatch.GetElapsedTime(cleanupStarted).TotalMilliseconds:F0} ms.");
            }
            else output.WriteLine("Retained packed consumer diagnostics: " + scratch);
        }
    }

    /// <summary>Skips the exact-SDK proof on contributor hosts without the pinned version, but never in GitHub Actions.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    private sealed class PinnedSdkFactAttribute : FactAttribute
    {
        public PinnedSdkFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true"
                && !TestSdkSelection.HasPinnedSdk(TestDotnetHost.ResolveExisting()))
                Skip = "Requires the exact SDK version pinned in global.json; newer SDKs are rejected by design.";
        }
    }

    private static async Task<string> ReadJourneyReportAsync(
        int exitCode, string reportPath, string scratch, CancellationToken cancellationToken)
    {
        if (exitCode == 0)
            return await File.ReadAllTextAsync(reportPath, cancellationToken);

        var failure = $"Packed journey exited with code {exitCode}. Retained diagnostics are in {scratch}.";
        try
        {
            var report = await File.ReadAllTextAsync(reportPath, cancellationToken);
            failure += $"{Environment.NewLine}Report from {reportPath}{Environment.NewLine}{report}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // A refused feed may never produce a report. Optional diagnostics cannot replace its exit code.
        }

        throw new Xunit.Sdk.XunitException(failure);
    }

    private void AssertJourneyProof(string report, string proofRoot, string expectedCommit)
    {
        using var document = JsonDocument.Parse(report);
        var proof = document.RootElement;
        Assert.True(proof.GetProperty("passed").GetBoolean());
        Assert.Equal(expectedCommit, proof.GetProperty("expectedSourceCommit").GetString());
        var packages = proof.GetProperty("packages");
        Assert.Equal(9, packages.GetArrayLength());
        var core = Assert.Single(packages.EnumerateArray(),
            package => package.GetProperty("Id").GetString() == PackedCandidatePackages.CoreId);
        var installedCore = Assert.Single(proof.GetProperty("installedTool").GetProperty("assemblies").EnumerateArray(),
            assembly => assembly.GetProperty("Name").GetString() == PackedCandidatePackages.CoreId);
        Assert.Equal(core.GetProperty("AssemblySha256").GetString(), installedCore.GetProperty("Sha256").GetString());
        var stages = proof.GetProperty("stages").EnumerateArray().ToArray();
        // The native acceptance workflow has its own proof. Keep this test's process
        // durations in its JUnit result after the successful scratch tree is removed.
        output.WriteLine("Packed journey subprocess times (ms) " + string.Join(", ", stages.Select(stage =>
            $"{stage.GetProperty("Stage").GetString()}={stage.GetProperty("ElapsedMilliseconds").GetInt64()}")));
        Assert.Equal(["host-restore", "host-publish", "host-run", "host-published-run"],
            stages.Select(stage => stage.GetProperty("Stage").GetString())
                .Where(name => name is "host-restore" or "host-build" or "host-publish" or "host-run" or "host-published-run"));
        Assert.Equal(["host-run", "host-published-run", "cli-fresh", "cli-warm", "restored-coverage-reader", "cli-audit",
                "cli-reload-enabled", "cli-reload-disabled", "cli-test-default", "cli-test-reload-enabled"],
            stages.Where(stage => stage.GetProperty("SyntheticLocal").GetBoolean())
                .Select(stage => stage.GetProperty("Stage").GetString()));
        var negatives = proof.GetProperty("negatives").EnumerateArray().ToArray();
        Assert.Equal(["tool-graph-version", "host-private-edge"],
            negatives.Select(item => item.GetProperty("kind").GetString()));
        Assert.Equal(
            ["Native validation contract failed: packed-reuse/tool-bundled-graph-version",
                "Native validation contract failed: packed-reuse/exact-private-edge-in-every-framework-group"],
            negatives.Select(item => item.GetProperty("contract").GetString()));
        Assert.All(negatives, item =>
        {
            Assert.Equal(1, item.GetProperty("exitCode").GetInt32());
            Assert.False(item.GetProperty("outputCreated").GetBoolean());
            var rejectedOutput = Path.Join(proofRoot, "negative-" + item.GetProperty("kind").GetString(), "must-not-exist");
            Assert.False(Directory.Exists(rejectedOutput));
            Assert.False(File.Exists(rejectedOutput));
            Assert.False(File.Exists(rejectedOutput + ".packed-reuse.claim"));
        });
        var hostModes = proof.GetProperty("host");
        foreach (var host in new[] { "built", "publish" }.Select(hostModes.GetProperty))
        {
            Assert.Equal(1, host.GetProperty("firstFactoryCount").GetInt32());
            Assert.Equal(0, host.GetProperty("secondFactoryCount").GetInt32());
            Assert.Equal(1, host.GetProperty("cleanedApplications").GetInt32());
            Assert.Equal("Reused", host.GetProperty("secondOutcome").GetString());
        }

        var cli = proof.GetProperty("cli");
        var inputs = cli.GetProperty("inputs").EnumerateObject().Select(entry => entry.Name).ToArray();
        Assert.Contains(".gitignore", inputs);
        Assert.Contains("Consumer.Alpha.Tests/packages.lock.json", inputs);
        Assert.DoesNotContain(inputs, path => path.Split('/').Any(part => part is "bin" or "obj" or ".git"));
        AssertCliRuns(cli.GetProperty("runs"));
    }

    private static void AssertCliRuns(JsonElement runs)
    {
        // The expected order and identities are independent of the producer's case definitions.
        // A warm hit has no reload observation. Test-only runs have no coverage key.
        (string Mode, string Outcome, bool? Reload, string? CoverageGroup)[] expected =
        [
            ("fresh", "Passed", false, "default"),
            ("warm", "Reused", null, "default"),
            ("audit", "Passed", false, "default"),
            ("reload-enabled", "Passed", true, "enabled"),
            ("reload-disabled", "Passed", false, "disabled"),
            ("test-default", "Passed", false, null),
            ("test-reload-enabled", "Passed", true, null),
        ];
        Assert.Equal(expected.Select(item => item.Mode), runs.EnumerateArray().Select(run => run.GetProperty("mode").GetString()));
        var byMode = runs.EnumerateArray().ToDictionary(run => run.GetProperty("mode").GetString()!, StringComparer.Ordinal);
        var keys = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (mode, outcome, reload, coverageGroup) in expected)
        {
            var run = byMode[mode];
            Assert.Equal(outcome, run.GetProperty("outcome").GetString());
            if (reload is { } enabled)
                AssertReload(run.GetProperty("reload"), enabled);
            else
                Assert.Equal(JsonValueKind.Null, run.GetProperty("reload").ValueKind);

            if (coverageGroup is null)
            {
                AssertTestReceipt(run.GetProperty("receipt"));
                continue;
            }

            AssertCoverageArtifacts(run);
            var key = run.GetProperty("producerKey").GetString();
            if (!keys.TryAdd(coverageGroup, key))
                Assert.Equal(keys[coverageGroup], key);
        }

        Assert.Distinct(keys.Values);
        Assert.Equal(byMode["fresh"].GetProperty("coverageSha256").GetString(), byMode["warm"].GetProperty("coverageSha256").GetString());
    }

    private static void AssertCoverageArtifacts(JsonElement run)
    {
        Assert.Equal(6, run.GetProperty("testCaseCount").GetInt32());
        Assert.Equal(2, run.GetProperty("testProjectCount").GetInt32());
        var inventory = run.GetProperty("inventory").EnumerateArray().ToArray();
        Assert.True(run.GetProperty("artifactCount").GetInt32() > 5);
        Assert.Equal(inventory.Sum(artifact => artifact.GetProperty("LengthBytes").GetInt64()),
            run.GetProperty("artifactBytes").GetInt64());
        var coverage = Assert.Single(inventory,
            artifact => artifact.GetProperty("RelativePath").GetString() == "coverage/coverage.cobertura.xml");
        Assert.Equal(coverage.GetProperty("Sha256").GetString(), run.GetProperty("coverageSha256").GetString());
    }

    private static void AssertReload(JsonElement reload, bool enabled)
    {
        Assert.Equal("Consumer.Alpha.Tests.AlphaDecisionTests.DescribesNonNegativeValue", reload.GetProperty("testIdentity").GetString());
        Assert.Equal(enabled ? "true" : "false", reload.GetProperty("dotNetReload").GetString());
        Assert.Equal(enabled, reload.GetProperty("sourceReloadOnChange").GetBoolean());
        Assert.Equal("before", reload.GetProperty("initialValue").GetString());
        Assert.Equal("after", reload.GetProperty("fileValue").GetString());
        Assert.Equal("after", reload.GetProperty("observedEdit").GetString());
        Assert.Equal(enabled ? "after" : "before", reload.GetProperty("finalValue").GetString());
    }

    private static void AssertTestReceipt(JsonElement receipt)
    {
        Assert.Equal(1, receipt.GetProperty("schemaVersion").GetInt32());
        var project = Assert.Single(receipt.GetProperty("projects").EnumerateArray());
        Assert.Equal("Consumer.Alpha.Tests/Consumer.Alpha.Tests.csproj", project.GetProperty("path").GetString());
        const string filter = "FullyQualifiedName=Consumer.Alpha.Tests.AlphaDecisionTests.DescribesNonNegativeValue";
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(filter))), project.GetProperty("filterSha256").GetString());
        Assert.Equal(1, project.GetProperty("discovered").GetInt32());
        Assert.Equal(1, project.GetProperty("executed").GetInt32());
        Assert.Equal(1, project.GetProperty("passed").GetInt32());
        Assert.Equal(0, project.GetProperty("failed").GetInt32());
        Assert.Equal(0, project.GetProperty("skipped").GetInt32());
        Assert.Equal("Complete", project.GetProperty("reason").GetString());
    }

    /// <summary>Creates private test scratch, optionally beneath an existing diagnostics parent outside the checkout.</summary>
    /// <remarks>
    /// A configured parent receives a random private child (Unix mode 0700 or protected current-user Windows ACL),
    /// including when runner diagnostics and platform temporary storage occupy different volumes.
    /// Successful journeys delete only their child; failures retain it. Without a parent, BCL temporary creation is used.
    /// <see cref="TestPathUtils.ResolveDirectoryAliases"/> follows aliases in each component with a 40-level recursion limit.
    /// Physical paths reject a diagnostics parent that resolves into the checkout. This is trusted runner setup,
    /// not an adversarial filesystem sandbox. The caller owns cleanup and must not treat retained logs as acceptance.
    /// </remarks>
    internal static string CreateScratchDirectory(string repository, string? diagnosticsParent)
    {
        string? parent = null;
        if (!string.IsNullOrEmpty(diagnosticsParent))
        {
            if (!Path.IsPathFullyQualified(diagnosticsParent) || !Directory.Exists(diagnosticsParent))
                throw new ArgumentException("Packed journey diagnostics require an existing absolute parent.", nameof(diagnosticsParent));
            parent = TestPathUtils.ResolveDirectoryAliases(diagnosticsParent);
            var checkout = Path.TrimEndingDirectorySeparator(TestPathUtils.ResolveDirectoryAliases(repository));
            using var checkoutLease = CoverageRunOutputLease.AcquireArtifactDirectory(checkout, false, false)
                ?? throw new IOException("The checkout identity is unavailable.");
            for (var ancestor = new DirectoryInfo(parent); ancestor is not null; ancestor = ancestor.Parent)
            {
                using var ancestorLease = CoverageRunOutputLease.AcquireArtifactDirectory(ancestor.FullName, false, false)
                    ?? throw new IOException("A diagnostics ancestor identity is unavailable.");
                if (ancestorLease.ArtifactDirectoryIdentity == checkoutLease.ArtifactDirectoryIdentity)
                    throw new ArgumentException("Packed journey diagnostics must be outside the checkout.", nameof(diagnosticsParent));
            }
        }

        if (parent is null) return TestPathUtils.ResolveDirectoryAliases(Directory.CreateTempSubdirectory("evidence-packed-journey-").FullName);
        var destination = TestPathUtils.PathUnder(parent, "evidence-packed-journey-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
        {
            var owner = WindowsIdentity.GetCurrent().User ?? throw new IOException("Current Windows user has no security identifier.");
            var security = new DirectorySecurity();
            security.SetOwner(owner);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(destination).Create(security);
        }
        else Directory.CreateDirectory(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return TestPathUtils.ResolveDirectoryAliases(destination);
    }
}
