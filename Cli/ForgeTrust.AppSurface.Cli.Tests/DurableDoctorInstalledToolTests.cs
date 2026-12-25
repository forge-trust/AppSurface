using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Npgsql;
using Xunit.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Runs the cold CLI package build without other CLI test collections competing for build resources.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class InstalledCliToolCollection
{
    internal const string Name = "Installed CLI tool";
}

/// <summary>Proves the exact candidate CLI tool package against the real PostgreSQL doctor fixture.</summary>
[Collection(InstalledCliToolCollection.Name)]
[Trait("TestHost", "evidence-reuse")]
public sealed class DurableDoctorInstalledToolTests(ITestOutputHelper output)
{
    private const string CliPackageId = "ForgeTrust.AppSurface.Cli";
    private const string PostgreSqlPackageId = "ForgeTrust.AppSurface.Durable.PostgreSql";
    private const string ProviderAssemblyName = "ForgeTrust.AppSurface.Durable.PostgreSql.dll";
    private const string ConnectionSecret = DurableDoctorFixture.PasswordSentinel;
    private static readonly TimeSpan PackTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan RestoreTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DoctorTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void FailureOutputRedactsShortDiagnostics()
    {
        Assert.Equal("Build failed: <redacted-password>", FormatFailureOutput("Build failed: " + ConnectionSecret));
    }

    [Fact]
    public void FailureOutputKeepsRecentDiagnosticsAndRedactsBeforeTruncating()
    {
        const string truncationNotice = "[earlier output truncated]\n";
        const string redactedPassword = "<redacted-password>";
        const string finalDiagnostic = "\nFinal compiler diagnostic.";
        var recentOutput = new string('x', 2_000 - truncationNotice.Length - redactedPassword.Length - finalDiagnostic.Length)
            + finalDiagnostic;
        var output = "Initial build progress that should be omitted.\n" + ConnectionSecret + recentOutput;

        Assert.Equal(truncationNotice + redactedPassword + recentOutput, FormatFailureOutput(output));
    }

    // Value: protects=installed doctor classifies independently bracketed ages and a synchronized live D04 observation;
    // fails_when=reported clock/age chooses its own expectation or a fresh live heartbeat is misclassified;
    // why_new=the two merged proofs cover distinct near-boundary and definitely-current child observations;
    // seam=none; no_claim=real PostgreSQL and the installed candidate prove this fixture, not arbitrary deployment timing.
    [Fact(Timeout = 600_000)]
    public async Task Installed_candidate_matches_exact_package_bytes_and_runs_the_real_diagnosis_matrix()
    {
        using var testDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(9));
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var cliProject = TestPathUtils.PathUnder(
            repositoryRoot, "Cli", "ForgeTrust.AppSurface.Cli", "ForgeTrust.AppSurface.Cli.csproj");
        var sourceProjects = FindProjectReferenceClosure(repositoryRoot, cliProject, out var packageProjects);
        var protectedInputs = CaptureProtectedInputs(repositoryRoot, sourceProjects);
        var temporaryRoot = TestPathUtils.PathUnder(Path.GetTempPath(), $"appsurface-issue801-tool-{Guid.NewGuid():N}");
        var artifactsPath = TestPathUtils.PathUnder(temporaryRoot, "artifacts");
        var feedPath = TestPathUtils.PathUnder(temporaryRoot, "feed");
        var toolPath = TestPathUtils.PathUnder(temporaryRoot, "tool");
        var packagesPath = TestPathUtils.PathUnder(temporaryRoot, "packages");
        var cliHomePath = TestPathUtils.PathUnder(temporaryRoot, "cli-home");
        var nuGetConfigPath = TestPathUtils.PathUnder(temporaryRoot, "NuGet.Config");
        Directory.CreateDirectory(temporaryRoot);
        Directory.CreateDirectory(feedPath);
        Directory.CreateDirectory(toolPath);
        Directory.CreateDirectory(packagesPath);
        Directory.CreateDirectory(cliHomePath);

        try
        {
            var baseEnvironment = CreateBaseProcessEnvironment(cliHomePath, packagesPath);
            string candidateVersion;
            string builtProviderHash;
            if (Environment.GetEnvironmentVariable("APPSURFACE_DOCTOR_CANDIDATE_FEED") is { } source)
            {
                var importTimer = Stopwatch.StartNew();
                var identity = (await EvidenceGitTestRunner.RunAsync(repositoryRoot, "rev-parse", "HEAD", "HEAD^{tree}"))
                    .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(2, identity.Length);
                Assert.Equal(Environment.GetEnvironmentVariable("COVERAGE_SOURCE_COMMIT"), identity[0]);
                candidateVersion = Environment.GetEnvironmentVariable("COVERAGE_CLI_CANDIDATE_VERSION") ?? "";
                builtProviderHash = CopyDoctorCandidate(source, feedPath, candidateVersion, identity[0], identity[1],
                    Environment.GetEnvironmentVariable("COVERAGE_SDK_VERSION") ?? "");
                ReportStage(importTimer, "candidate verification and copy");
            }
            else
            {
                candidateVersion = $"0.1.0-issue801.g{Guid.NewGuid():N}";
                await PackCandidateAsync(repositoryRoot, cliProject, artifactsPath, feedPath, baseEnvironment,
                    candidateVersion, packageProjects, testDeadline.Token);
                builtProviderHash = ReadBuiltProviderHash(artifactsPath);
            }

            await InstallCandidateAsync(repositoryRoot, feedPath, toolPath, nuGetConfigPath, baseEnvironment,
                candidateVersion, testDeadline.Token);

            var stage = Stopwatch.StartNew();

            AssertProtectedInputsUnchanged(protectedInputs, CaptureProtectedInputs(repositoryRoot, sourceProjects));

            VerifyInstalledPackageIdentityAndDependencyBytes(
                feedPath,
                toolPath,
                packagesPath,
                builtProviderHash,
                candidateVersion);

            ReportStage(stage, "input and package verification");
            await AssertInstalledCoverageStorageLifecycleAsync(
                temporaryRoot,
                toolPath,
                packagesPath,
                cliHomePath,
                testDeadline.Token);

            ReportStage(stage, "coverage storage commands");
            await using var fixture = await DurableDoctorFixture.CreateAsync();
            await fixture.TrapPruneFunctionBodyAsync(testDeadline.Token);

            var matrixRows = DurableDoctorV1Matrix.Load();
            var installedExecutable = GetInstalledExecutable(toolPath);
            var customConnectionName = $"ISSUE801_{Guid.NewGuid():N}_CONNECTION";
            var customEpochName = $"ISSUE801_{Guid.NewGuid():N}_EPOCH";
            var processEnvironment = CreateBaseProcessEnvironment(cliHomePath, packagesPath);

            var executableCases = new[]
            {
                new InstalledScenario("D01", null, null, null, false),
                new InstalledScenario("D02", DurableDoctorFixture.RuntimeWorkerId, null, null, false),
                new InstalledScenario("D03", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.FromSeconds(5), null, false),
                // Value: D04 proves both a 14-second seeded heartbeat bracketed by PostgreSQL's clock and a synchronized
                // fresh-heartbeat observation after the child starts; exact equality remains the pure-matrix boundary.
                new InstalledScenario("D04", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.FromSeconds(14), null, false),
                new InstalledScenario("D05", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.FromSeconds(17), null, false),
                new InstalledScenario("D06", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.Zero, null, true),
                new InstalledScenario("D07", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.Zero, OtherEpoch, false, OtherEpoch),
                new InstalledScenario("D08", null, null, null, false, OtherEpoch),
                new InstalledScenario("D09", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.Zero, OtherEpoch, false),
                new InstalledScenario("D10", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.FromSeconds(-2), null, false),
                new InstalledScenario("D24", null, null, null, false, null, true),
                new InstalledScenario("D25", DurableDoctorFixture.RuntimeWorkerId, TimeSpan.Zero, null, false, null, true),
            };
            Assert.Equal(Enumerable.Range(1, 10).Select(static number => $"D{number:00}"),
                executableCases.Take(10).Select(static scenario => scenario.MatrixId));

            foreach (var scenario in executableCases)
            {
                testDeadline.Token.ThrowIfCancellationRequested();
                var row = Assert.Single(matrixRows, candidate => candidate.Id == scenario.MatrixId);
                await ConfigureScenarioAsync(fixture, scenario, testDeadline.Token);
                var before = await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token);
                var connectionString = scenario.Unavailable
                    ? CreateUnavailableConnectionString(fixture.RuntimeConnectionString)
                    : fixture.RuntimeConnectionString;
                // Exact 15s equality belongs to the pure matrix. A real child can cross the
                // boundary after seeding; bracket its observation with the same database clock.
                var boundaryHeartbeat = scenario.MatrixId == "D04"
                    ? await fixture.ReadHeartbeatAsync(cancellationToken: testDeadline.Token)
                    : null;
                DateTimeOffset? earliestObservation = scenario.MatrixId == "D04"
                    ? await fixture.ReadDatabaseTimeAsync(testDeadline.Token)
                    : null;
                var run = await RunDoctorAsync(
                    installedExecutable,
                    toolPath,
                    processEnvironment,
                    customConnectionName,
                    customEpochName,
                    connectionString,
                    fixture.RuntimeEpoch,
                    scenario.WorkerId,
                    json: true,
                    extraArguments: [],
                    testDeadline.Token);

                if (scenario.MatrixId == "D04")
                {
                    var latestObservation = await fixture.ReadDatabaseTimeAsync(testDeadline.Token);
                    row = AssertBoundaryHeartbeatOutput(
                        run, matrixRows, Assert.IsType<DurableDoctorHeartbeat>(boundaryHeartbeat),
                        earliestObservation!.Value, latestObservation);
                }
                AssertDoctorProcessOutput(run, row, connectionString, "json", customConnectionName, customEpochName,
                    scenario.WorkerId is null ? null : TimeSpan.FromSeconds(15));
                var after = await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token);
                Assert.Equal(before, after);

                if (scenario.MatrixId == "D04")
                {
                    var synchronized = await RunFreshBoundaryDoctorAsync(
                        fixture,
                        installedExecutable,
                        toolPath,
                        processEnvironment,
                        customConnectionName,
                        customEpochName,
                        fixture.RuntimeConnectionString,
                        fixture.RuntimeEpoch,
                        scenario.WorkerId!,
                        testDeadline.Token);
                    var exactBoundaryRow = Assert.Single(matrixRows, static candidate => candidate.Id == "D04");
                    AssertDoctorProcessOutput(
                        synchronized.Run,
                        exactBoundaryRow,
                        synchronized.ConnectionString,
                        "json",
                        customConnectionName,
                        customEpochName,
                        TimeSpan.FromSeconds(15));
                    Assert.Equal(
                        synchronized.Before,
                        await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token));
                }

                if (scenario.MatrixId is "D01" or "D06")
                {
                    var textRun = await RunDoctorAsync(
                        installedExecutable,
                        toolPath,
                        processEnvironment,
                        customConnectionName,
                        customEpochName,
                        fixture.RuntimeConnectionString,
                        fixture.RuntimeEpoch,
                        scenario.WorkerId,
                        json: false,
                        extraArguments: [],
                        testDeadline.Token);
                    AssertTextProcessOutput(textRun, row, fixture.RuntimeConnectionString, customConnectionName, customEpochName);
                    Assert.Equal(before, await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token));
                }
            }

            var invalidRow = Assert.Single(matrixRows, static row => row.Id == "D28");
            var invalidBefore = await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token);
            var invalidRun = await RunDoctorAsync(
                installedExecutable,
                toolPath,
                processEnvironment,
                customConnectionName,
                customEpochName,
                fixture.RuntimeConnectionString,
                fixture.RuntimeEpoch,
                workerId: null,
                json: true,
                extraArguments: ["--unknown-option"],
                testDeadline.Token);
            AssertDoctorProcessOutput(invalidRun, invalidRow, fixture.RuntimeConnectionString, "json", customConnectionName, customEpochName, null);
            Assert.Equal(invalidBefore, await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token));

            var invalidTextRun = await RunDoctorAsync(
                installedExecutable, toolPath, processEnvironment,
                customConnectionName, customEpochName, fixture.RuntimeConnectionString, fixture.RuntimeEpoch,
                workerId: null, json: false, extraArguments: ["--unknown-issue801-sentinel"], testDeadline.Token);
            Assert.False(invalidTextRun.TimedOut);
            Assert.Equal(invalidRow.ExitCode, invalidTextRun.ExitCode);
            AssertOutputDoesNotExposeSecrets(invalidTextRun, fixture.RuntimeConnectionString);
            Assert.Empty(invalidTextRun.StandardError);
            Assert.StartsWith("Diagnosis: invalid-input (exit 3)\n", invalidTextRun.StandardOutput, StringComparison.Ordinal);
            Assert.EndsWith("\n", invalidTextRun.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("ASDUR413", invalidTextRun.StandardOutput, StringComparison.Ordinal);
            Assert.Contains("'appsurface' 'durable' 'doctor' '--help'", invalidTextRun.StandardOutput, StringComparison.Ordinal);
            Assert.DoesNotContain("--unknown-issue801-sentinel", invalidTextRun.StandardOutput, StringComparison.Ordinal);
            Assert.Equal(invalidBefore, await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token));

            var contractRow = Assert.Single(matrixRows, static row => row.Id == "D27");
            await fixture.MutateAsync(
                "ALTER TABLE appsurface_durable.store_metadata RENAME COLUMN minimum_reader_version TO issue801_reader_contract_break",
                testDeadline.Token);
            try
            {
                var contractBefore = await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token);
                var contractRun = await RunDoctorAsync(
                    installedExecutable,
                    toolPath,
                    processEnvironment,
                    customConnectionName,
                    customEpochName,
                    fixture.RuntimeConnectionString,
                    fixture.RuntimeEpoch,
                    workerId: null,
                    json: true,
                    extraArguments: [],
                    testDeadline.Token);
                AssertDoctorProcessOutput(contractRun, contractRow, fixture.RuntimeConnectionString, "json", customConnectionName, customEpochName, null);
                AssertTerminalCategories(contractRun.StandardOutput, contractRow);
                Assert.Equal(contractBefore, await fixture.ReadDurableStateFingerprintAsync(testDeadline.Token));
            }
            finally
            {
                await fixture.MutateAsync(
                    "ALTER TABLE appsurface_durable.store_metadata RENAME COLUMN issue801_reader_contract_break TO minimum_reader_version",
                    testDeadline.Token);
            }

            ReportStage(stage, "doctor scenarios");
            await AssertInstalledFindingsAsync(
                matrixRows,
                installedExecutable,
                toolPath,
                processEnvironment,
                customConnectionName,
                customEpochName,
                testDeadline.Token);

            ReportStage(stage, "doctor findings");
            await AssertCallerCancellationAsync(
                fixture,
                installedExecutable,
                toolPath,
                processEnvironment,
                customConnectionName,
                customEpochName,
                testDeadline.Token);

            AssertProtectedInputsUnchanged(protectedInputs, CaptureProtectedInputs(repositoryRoot, sourceProjects));
            ReportStage(stage, "cancellation and final input verification");
        }
        finally
        {
            TryDeleteTemporaryDirectory(temporaryRoot);
        }
    }

    private void ReportStage(Stopwatch timer, string stage)
    {
        output.WriteLine($"Installed candidate {stage} took {timer.ElapsedMilliseconds} ms.");
        timer.Restart();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("commit")]
    [InlineData("tree")]
    [InlineData("sdk")]
    [InlineData("version")]
    [InlineData("packageSha256")]
    [InlineData("providerSha256")]
    [InlineData("providerAssemblySha512")]
    public void DoctorCandidateRequiresMatchingSourceAndBothPrivateArchives(string? changed)
    {
        using var directory = TestDirectory.Create();
        var source = Directory.CreateDirectory(TestPathUtils.PathUnder(directory.Path, "source")).FullName;
        var doctor = Directory.CreateDirectory(TestPathUtils.PathUnder(source, "doctor")).FullName;
        var feed = Directory.CreateDirectory(TestPathUtils.PathUnder(directory.Path, "private")).FullName;
        const string version = "0.1.0-ci.1";
        const string sdk = "10.0.405";
        var commit = new string('a', 40);
        var tree = new string('b', 40);
        byte[] assembly = [1, 2, 3];
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 1,
            ["commit"] = commit,
            ["tree"] = tree,
            ["sdk"] = sdk,
            ["version"] = version,
            ["packageSha256"] = WritePackage(source, CliPackageId, "tools"),
            ["providerSha256"] = WritePackage(doctor, PostgreSqlPackageId, "lib"),
            ["providerAssemblySha512"] = Convert.ToHexStringLower(SHA512.HashData(assembly)),
        };
        if (changed is not null) manifest[changed] = new string('0', manifest[changed]!.GetValue<string>().Length);
        File.WriteAllText(TestPathUtils.PathUnder(source, "candidate.json"), manifest.ToJsonString());
        if (changed is not null)
        {
            Assert.Throws<Xunit.Sdk.EqualException>(() => CopyDoctorCandidate(source, feed, version, commit, tree, sdk));
            return;
        }

        Assert.Equal(Convert.ToHexString(SHA512.HashData(assembly)), CopyDoctorCandidate(source, feed, version, commit, tree, sdk));
        Assert.Equal(HashFile(FindPackage(source, CliPackageId, version)), HashFile(FindPackage(feed, CliPackageId, version)));
        Assert.Equal(HashFile(FindPackage(doctor, PostgreSqlPackageId, version)), HashFile(FindPackage(feed, PostgreSqlPackageId, version)));

        string WritePackage(string root, string id, string prefix)
        {
            var path = TestPathUtils.PathUnder(root, $"{id}.{version}.nupkg");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using (var spec = zip.CreateEntry(id + ".nuspec").Open())
                    new XDocument(new XElement("package", new XElement("metadata", new XElement("id", id),
                        new XElement("version", version), new XElement("repository", new XAttribute("commit", commit))))).Save(spec);
                using var library = zip.CreateEntry($"{prefix}/net10.0/{ProviderAssemblyName}").Open();
                library.Write(assembly);
            }
            return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        }
    }

    // A supplied feed is mandatory once selected. Never hide a stale or incomplete producer by rebuilding.
    private static string CopyDoctorCandidate(
        string source, string feedPath, string version, string commit, string tree, string sdk)
    {
        Assert.True(Path.IsPathFullyQualified(source));
        Assert.True(version.Length is > 0 and <= 128 &&
            version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+'));
        Assert.NotEmpty(sdk);
        using var document = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(source, "candidate.json")));
        var manifest = document.RootElement;
        Assert.Equal(1, manifest.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(commit, manifest.GetProperty("commit").GetString());
        Assert.Equal(tree, manifest.GetProperty("tree").GetString());
        Assert.Equal(sdk, manifest.GetProperty("sdk").GetString());
        Assert.Equal(version, manifest.GetProperty("version").GetString());
        var providerHash = manifest.GetProperty("providerAssemblySha512").GetString();
        Assert.NotNull(providerHash);
        Assert.Equal(128, providerHash.Length);
        Assert.True(providerHash.All(char.IsAsciiHexDigit));

        var cli = CopyPackage(source, CliPackageId, "packageSha256", "tools/");
        Assert.DoesNotContain(ReadPackageDependencyIds(cli), id => id.StartsWith("ForgeTrust.", StringComparison.OrdinalIgnoreCase));
        CopyPackage(TestPathUtils.PathUnder(source, "doctor"), PostgreSqlPackageId, "providerSha256", "lib/");
        return providerHash.ToUpperInvariant();

        XDocument CopyPackage(string directory, string id, string hashField, string prefix)
        {
            var archive = FindPackage(directory, id, version);
            var copy = TestPathUtils.PathUnder(feedPath, Path.GetFileName(archive));
            File.Copy(archive, copy);
            using var stream = File.OpenRead(copy);
            Assert.Equal(manifest.GetProperty(hashField).GetString(), Convert.ToHexStringLower(SHA256.HashData(stream)));
            var nuspec = VerifyNupkgIdentity(copy, id, version);
            var repository = Assert.Single(nuspec.Descendants(), element => element.Name.LocalName == "repository");
            Assert.Equal(commit, (string?)repository.Attribute("commit"));
            Assert.Equal(providerHash, HashProviderAssembly(copy, prefix), ignoreCase: true);
            return nuspec;
        }
    }

    private async Task PackCandidateAsync(
        string repositoryRoot,
        string cliProject,
        string artifactsPath,
        string feedPath,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string candidateVersion,
        IReadOnlyDictionary<string, string> packageProjects,
        CancellationToken cancellationToken)
    {
        var stage = Stopwatch.StartNew();
        var restore = CreateDotnetStartInfo(repositoryRoot, baseEnvironment);
        // Evaluate shared references once in the isolated restore graph.
        AddArguments(restore,
            "restore", cliProject,
            "--artifacts-path", artifactsPath,
            "--verbosity", "quiet",
            "--locked-mode",
            "-p:RestoreUseStaticGraphEvaluation=true",
            "--disable-parallel",
            "-m:1", "-nr:false",
            "-p:UseSharedCompilation=false");
        AssertProcessSucceeded(
            "isolated CLI candidate restore",
            await RunProcessAsync(restore, RestoreTimeout, cancellationToken));
        ReportStage(stage, "locked restore");

        var pack = CreateDotnetStartInfo(repositoryRoot, baseEnvironment);
        // Build independent project references concurrently within the isolated artifacts directory.
        AddArguments(pack,
            "pack", cliProject,
            "--configuration", "Release",
            "--no-restore",
            "--artifacts-path", artifactsPath,
            "--output", feedPath,
            "--verbosity", "minimal",
            "-m:2", "-nr:false",
            "-p:PackageVersion=" + candidateVersion,
            "-p:Version=" + candidateVersion,
            "-p:UseSharedCompilation=false");
        AssertProcessSucceeded(
            "isolated CLI candidate pack",
            await RunProcessAsync(pack, PackTimeout, cancellationToken));
        ReportStage(stage, "build and pack");

        var packagePath = FindPackage(feedPath, CliPackageId, candidateVersion);
        var manifest = VerifyNupkgIdentity(packagePath, CliPackageId, candidateVersion);
        await PackRequiredSourcePackagesAsync(
            repositoryRoot,
            packageProjects,
            manifest,
            artifactsPath,
            feedPath,
            baseEnvironment,
            candidateVersion,
            cancellationToken);

        ReportStage(stage, "dependency packs");
    }

    private async Task InstallCandidateAsync(
        string repositoryRoot,
        string feedPath,
        string toolPath,
        string nuGetConfigPath,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string candidateVersion,
        CancellationToken cancellationToken)
    {
        var stage = Stopwatch.StartNew();
        var nugetConfig = new XDocument(
            new XElement("configuration",
                new XElement("packageSources",
                    new XElement("clear"),
                    new XElement("add", new XAttribute("key", "issue801-candidate-feed"), new XAttribute("value", feedPath)),
                    new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json"))),
                new XElement("packageSourceMapping",
                    new XElement("packageSource", new XAttribute("key", "issue801-candidate-feed"),
                        new XElement("package", new XAttribute("pattern", "ForgeTrust.*"))),
                    new XElement("packageSource", new XAttribute("key", "nuget.org"),
                        new XElement("package", new XAttribute("pattern", "*"))))));
        nugetConfig.Save(nuGetConfigPath);

        var install = CreateDotnetStartInfo(repositoryRoot, baseEnvironment);
        AddArguments(install,
            "tool", "install", CliPackageId,
            "--tool-path", toolPath,
            "--version", candidateVersion,
            "--configfile", nuGetConfigPath);
        AssertProcessSucceeded(
            "isolated candidate tool install",
            await RunProcessAsync(install, InstallTimeout, cancellationToken));
        ReportStage(stage, "tool install");
    }

    private static IReadOnlyList<string> FindProjectReferenceClosure(
        string repositoryRoot, string rootProject, out Dictionary<string, string> packageProjects)
    {
        var visited = new HashSet<string>(PathComparer);
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(rootProject));
        packageProjects = new Dictionary<string, string>(PathComparer);

        while (pending.TryPop(out var project))
        {
            if (!visited.Add(project))
            {
                continue;
            }

            var document = XDocument.Load(project);
            foreach (var include in document.Descendants()
                         .Where(static element => element.Name.LocalName == "ProjectReference")
                         .Select(static element => (string?)element.Attribute("Include")))
            {
                if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal))
                {
                    continue;
                }

                var normalizedInclude = include.Replace('\\', '/');
                var reference = ResolveProjectReference(repositoryRoot, Path.GetDirectoryName(project)!, normalizedInclude);
                if (!File.Exists(reference))
                {
                    continue;
                }

                pending.Push(reference);
            }

            if (!PathComparer.Equals(project, rootProject) && IsPackableSourceProject(project, repositoryRoot, document))
            {
                packageProjects.Add(GetProjectPackageId(project, document), project);
            }
        }

        return visited
            .OrderBy(static project => project, StringComparer.Ordinal)
            .ToArray();
    }

    private static string ResolveProjectReference(string repositoryRoot, string projectDirectory, string include)
    {
        if (Path.IsPathRooted(include))
        {
            throw new InvalidDataException("A source ProjectReference escaped its repository-relative form.");
        }

        var projectRelativeDirectory = Path.GetRelativePath(repositoryRoot, projectDirectory).Replace('\\', '/');
        var segments = projectRelativeDirectory == "."
            ? new List<string>()
            : projectRelativeDirectory.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var segment in include.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }
            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    throw new InvalidDataException("A source ProjectReference escaped the repository root.");
                }
                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return TestPathUtils.PathUnder(repositoryRoot, segments.ToArray());
    }

    private static bool IsPackableSourceProject(string project, string repositoryRoot, XDocument document)
    {
        var relative = Path.GetRelativePath(repositoryRoot, project).Replace('\\', '/');
        if (relative.StartsWith("tests/", StringComparison.OrdinalIgnoreCase)
            || relative.Contains(".Tests/", StringComparison.OrdinalIgnoreCase)
            || relative.StartsWith("examples/", StringComparison.OrdinalIgnoreCase)
            || relative.Contains("/benchmarks/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var falsePackability = document.Descendants()
            .Where(static element => element.Name.LocalName == "IsPackable")
            .Any(static element => bool.TryParse(element.Value.Trim(), out var isPackable) && !isPackable);
        if (falsePackability)
        {
            return false;
        }

        // RazorWire.Cli is a library project reference unless its independent tool-packaging switch is enabled.
        return !relative.Equals("Web/ForgeTrust.RazorWire.Cli/ForgeTrust.RazorWire.Cli.csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task PackRequiredSourcePackagesAsync(
        string repositoryRoot,
        IReadOnlyDictionary<string, string> packageProjects,
        XDocument cliManifest,
        string artifactsPath,
        string feedPath,
        IReadOnlyDictionary<string, string> environment,
        string candidateVersion,
        CancellationToken cancellationToken)
    {
        await PackInstallGraphAsync(cliManifest, PackAsync, cancellationToken);

        async Task<XDocument> PackAsync(string packageId)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existing = TestPathUtils.PathUnder(feedPath, $"{packageId}.{candidateVersion}.nupkg");
            if (File.Exists(existing))
                return VerifyNupkgIdentity(existing, packageId, candidateVersion);

            if (!packageProjects.TryGetValue(packageId, out var project))
            {
                throw new InvalidDataException($"The candidate CLI package depends on source package '{packageId}', but no matching project exists in its reference closure.");
            }

            // The candidate pack already built the Release reference closure with this version
            // in the private artifacts tree. Package those exact outputs without rebuilding them.
            var pack = CreateDotnetStartInfo(repositoryRoot, environment);
            AddArguments(pack,
                "pack", project,
                "--configuration", "Release",
                "--no-build",
                "--artifacts-path", artifactsPath,
                "--output", feedPath,
                "--verbosity", "quiet",
                "-m:1", "-nr:false",
                "-p:PackageVersion=" + candidateVersion,
                "-p:Version=" + candidateVersion,
                "-p:UseSharedCompilation=false");
            AssertProcessSucceeded(
                $"isolated dependency pack for {packageId}",
                await RunProcessAsync(pack, PackTimeout, cancellationToken));

            var dependencyPackage = FindPackage(feedPath, packageId, candidateVersion);
            return VerifyNupkgIdentity(dependencyPackage, packageId, candidateVersion);
        }
    }

    private static async Task PackInstallGraphAsync(
        XDocument cliManifest, Func<string, Task<XDocument>> pack, CancellationToken cancellationToken)
    {
        var pending = new Queue<string>(ReadPackageDependencyIds(cliManifest));
        var packed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (pending.TryDequeue(out var packageId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!packageId.StartsWith("ForgeTrust.", StringComparison.OrdinalIgnoreCase)
                || !packed.Add(packageId))
                continue;

            var manifest = await pack(packageId);
            foreach (var dependencyId in ReadPackageDependencyIds(manifest))
                pending.Enqueue(dependencyId);
        }

        // The tool normally bundles its provider DLL. In that case the provider package is a
        // byte reference only. Traverse its dependencies only if the CLI actually installs it.
        if (!packed.Contains(PostgreSqlPackageId))
            await pack(PostgreSqlPackageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderDependenciesArePackedOnlyWhenNeededForInstallation(bool installsProvider)
    {
        const string dependency = "ForgeTrust.Dependency";
        const string transitive = "ForgeTrust.Transitive";
        var calls = new List<string>();
        var cli = installsProvider ? Manifest(dependency, dependency) : Manifest("ThirdParty");

        await PackInstallGraphAsync(cli, PackAsync, CancellationToken.None);

        string[] expected = installsProvider ? [dependency, PostgreSqlPackageId, transitive] : [PostgreSqlPackageId];
        Assert.Equal(expected, calls);

        Task<XDocument> PackAsync(string id)
        {
            calls.Add(id);
            return Task.FromResult(id switch
            {
                dependency => Manifest(PostgreSqlPackageId),
                PostgreSqlPackageId => Manifest(transitive, "ThirdParty"),
                transitive => Manifest(dependency),
                _ => throw new InvalidOperationException(id),
            });
        }

        static XDocument Manifest(params string[] ids) => new(new XElement("dependencies",
            ids.Select(id => new XElement("dependency", new XAttribute("id", id)))));
    }

    private static string GetProjectPackageId(string project, XDocument document)
    {
        var packageId = document.Descendants()
            .FirstOrDefault(static element => element.Name.LocalName == "PackageId")
            ?.Value.Trim();
        return string.IsNullOrWhiteSpace(packageId) ? Path.GetFileNameWithoutExtension(project) : packageId;
    }

    private static IReadOnlyList<string> ReadPackageDependencyIds(XDocument nuspec)
    {
        return nuspec.Descendants()
            .Where(static element => element.Name.LocalName == "dependency")
            .Select(static element => (string?)element.Attribute("id"))
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string ReadBuiltProviderHash(string artifactsPath)
    {
        // Match the SDK's lowercase artifact pivot exactly, even on a case-insensitive host filesystem.
        var providerBuildRoot = TestPathUtils.PathUnder(artifactsPath, "bin", "ForgeTrust.AppSurface.Durable.PostgreSql");
        var providerReleaseDirectory = Assert.Single(Directory.EnumerateDirectories(providerBuildRoot),
            static directory => string.Equals(Path.GetFileName(directory), "release", StringComparison.Ordinal));
        var builtProviderAssembly = Directory.GetFiles(providerReleaseDirectory, ProviderAssemblyName, SearchOption.AllDirectories)
            .Single();
        return HashFile(builtProviderAssembly);
    }

    private static void VerifyInstalledPackageIdentityAndDependencyBytes(
        string feedPath,
        string toolPath,
        string packagesPath,
        string builtProviderHash,
        string candidateVersion)
    {
        var cliPackage = FindPackage(feedPath, CliPackageId, candidateVersion);
        VerifyPackageHashRoundTrip(cliPackage, packagesPath, CliPackageId, candidateVersion);

        var providerPackage = FindPackage(feedPath, PostgreSqlPackageId, candidateVersion);
        VerifyNupkgIdentity(providerPackage, PostgreSqlPackageId, candidateVersion);

        Assert.Equal(builtProviderHash, HashProviderAssembly(cliPackage, "tools/"));
        Assert.Equal(builtProviderHash, HashProviderAssembly(providerPackage, "lib/"));

        var installedProviderAssembly = Directory.GetFiles(toolPath, ProviderAssemblyName, SearchOption.AllDirectories).Single();
        Assert.Equal(builtProviderHash, HashFile(installedProviderAssembly));
    }

    private static async Task AssertInstalledCoverageStorageLifecycleAsync(
        string temporaryRoot,
        string toolPath,
        string packagesPath,
        string cliHomePath,
        CancellationToken cancellationToken)
    {
        var executable = GetInstalledExecutable(toolPath);
        var freshParent = TestPathUtils.PathUnder(temporaryRoot, "coverage-storage-proof");
        var freshRoot = TestPathUtils.PathUnder(freshParent, "fresh-domain");
        Directory.CreateDirectory(freshParent);
        var baseEnvironment = CreateBaseProcessEnvironment(cliHomePath, packagesPath);
        var oldDomain = TestPathUtils.PathUnder(temporaryRoot, "unproven-old-domain");
        var repository = TestPathUtils.PathUnder(temporaryRoot, "coverage-storage-repository");
        var output = TestPathUtils.PathUnder(repository, "coverage-output");
        Directory.CreateDirectory(output);
        var currentReport = TestPathUtils.PathUnder(output, "coverage.cobertura.xml");
        var reportBytes = System.Text.Encoding.UTF8.GetBytes("<coverage line-rate=\"1\" />");
        File.WriteAllBytes(currentReport, reportBytes);
        var run = new CoverageArtifactCurrentRun(
            new CoverageArtifactRunManifest
            {
                RunId = "89900000000040008000000000000001",
                Outcome = "success",
                CreatedAtUtc = DateTimeOffset.UnixEpoch,
                Version = "installed-consumer-fixture"
            },
            [new("coverage.cobertura.xml", reportBytes.Length, Convert.ToHexString(SHA256.HashData(reportBytes)).ToLowerInvariant())],
            output,
            repository);
        using (var store = CoverageArtifactStore.Open(oldDomain))
        {
            await store.RegisterAsync(run, cancellationToken);
            await store.SnapshotAsync(run, pin: true, automatic: false, cancellationToken);
        }

        var markerPath = TestPathUtils.PathUnder(oldDomain, "store.json");
        SetFixtureMarkerIdentityMismatch(markerPath);
        var oldBytes = CaptureDirectoryBytes(oldDomain);
        var currentReportBytes = File.ReadAllBytes(currentReport);
        AssertPrivateStoreMetadata(oldDomain);

        var preview = await RunInstalledStorageCommandAsync(
            executable, toolPath, baseEnvironment, oldDomain,
            ["coverage", "storage", "new-domain", "--output", freshRoot, "--json"], cancellationToken);
        AssertStoragePreview(preview, freshRoot);
        Assert.False(Directory.Exists(freshRoot));
        AssertDirectoryBytesEqual(oldBytes, CaptureDirectoryBytes(oldDomain));

        var apply = await RunInstalledStorageCommandAsync(
            executable, toolPath, baseEnvironment, oldDomain,
            ["coverage", "storage", "new-domain", "--output", freshRoot, "--apply", "--json"], cancellationToken);
        AssertStorageCreated(apply, freshRoot);
        Assert.True(Directory.Exists(freshRoot));
        AssertDirectoryBytesEqual(oldBytes, CaptureDirectoryBytes(oldDomain));
        using (var store = CoverageArtifactStore.OpenReadOnly(freshRoot))
        {
            Assert.Equal(0, store.GetStatus().RegisteredRuns);
            Assert.Equal(0, store.GetStatus().ArchivedRuns);
        }
        AssertPrivateStoreMetadata(freshRoot);

        var selectedEnvironment = CreateBaseProcessEnvironment(cliHomePath, packagesPath);
        selectedEnvironment["APPSURFACE_ARTIFACT_HOME"] = freshRoot;
        var status = await RunInstalledStorageCommandAsync(
            executable, toolPath, selectedEnvironment, freshRoot,
            ["coverage", "storage", "status", "--json"], cancellationToken);
        AssertStorageStatus(status);
        var emptyMarker = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(freshRoot, "store.json")));
        Assert.Equal(1, emptyMarker.RootElement.GetProperty("SchemaVersion").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(emptyMarker.RootElement.GetProperty("PhysicalIdentity").GetString()));
        using (emptyMarker)
        using (var emptyRegistry = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(freshRoot, "registry.json"))))
        {
            Assert.Equal(1, emptyRegistry.RootElement.GetProperty("SchemaVersion").GetInt32());
            Assert.Empty(emptyRegistry.RootElement.GetProperty("Registrations").EnumerateArray());
            Assert.Empty(emptyRegistry.RootElement.GetProperty("Reservations").EnumerateArray());
        }

        var unavailable = await RunInstalledStorageCommandAsync(
            executable, toolPath, baseEnvironment, oldDomain,
            ["coverage", "storage", "status", "--json"], cancellationToken);
        AssertStorageIdentityRefusal(unavailable);
        AssertDirectoryBytesEqual(oldBytes, CaptureDirectoryBytes(oldDomain));
        Assert.Equal(currentReportBytes, File.ReadAllBytes(currentReport));
        AssertPrivateStoreMetadata(oldDomain);
        AssertPrivateStoreMetadata(freshRoot);
    }

    private static async Task<ProcessResult> RunInstalledStorageCommandAsync(
        string executable,
        string workingDirectory,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string artifactHome,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (name, value) in baseEnvironment) startInfo.Environment[name] = value;
        startInfo.Environment["APPSURFACE_ARTIFACT_HOME"] = artifactHome;
        AddArguments(startInfo, arguments.ToArray());
        return await RunProcessAsync(startInfo, DoctorTimeout, cancellationToken);
    }

    private static void SetFixtureMarkerIdentityMismatch(string markerPath)
    {
        // This metadata alteration is limited to the private temporary installed-consumer fixture.
        // It simulates an already-persisted schema-v1 mismatch; it is never a consumer recovery instruction.
        var marker = JsonNode.Parse(File.ReadAllText(markerPath))!;
        marker["PhysicalIdentity"] = "FileObjectIdentity { DeviceOrVolume = 18446744073709551614, FileId = 18446744073709551613 }";
        TestFileSystem.WritePrivateFile(markerPath, marker.ToJsonString());
    }

    private static void AssertStoragePreview(ProcessResult run, string destination)
    {
        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.StandardError);
        using var document = JsonDocument.Parse(run.StandardOutput);
        var result = document.RootElement;
        Assert.Equal("complete", result.GetProperty("status").GetString());
        Assert.Equal("none", result.GetProperty("sideEffects").GetString());
        Assert.Equal("new-domain", result.GetProperty("observation").GetProperty("scope").GetString());
        Assert.False(result.GetProperty("data").GetProperty("created").GetBoolean());
        Assert.False(result.GetProperty("data").GetProperty("historyTransferred").GetBoolean());
        Assert.False(result.GetProperty("data").GetProperty("configurationChanged").GetBoolean());
        Assert.DoesNotContain(destination, run.StandardOutput, StringComparison.Ordinal);
    }

    private static void AssertStorageCreated(ProcessResult run, string destination)
    {
        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.StandardError);
        using var document = JsonDocument.Parse(run.StandardOutput);
        var result = document.RootElement;
        Assert.Equal("complete", result.GetProperty("status").GetString());
        Assert.Equal("complete", result.GetProperty("sideEffects").GetString());
        Assert.Equal("new-domain", result.GetProperty("observation").GetProperty("scope").GetString());
        Assert.True(result.GetProperty("data").GetProperty("created").GetBoolean());
        Assert.False(result.GetProperty("data").GetProperty("historyTransferred").GetBoolean());
        Assert.False(result.GetProperty("data").GetProperty("configurationChanged").GetBoolean());
        Assert.DoesNotContain(destination, run.StandardOutput, StringComparison.Ordinal);
    }

    private static void AssertStorageStatus(ProcessResult run)
    {
        Assert.False(run.TimedOut);
        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.StandardError);
        using var document = JsonDocument.Parse(run.StandardOutput);
        var result = document.RootElement;
        Assert.Equal("complete", result.GetProperty("status").GetString());
        Assert.Equal("none", result.GetProperty("sideEffects").GetString());
        Assert.Equal(0, result.GetProperty("data").GetProperty("registeredRuns").GetInt32());
        Assert.Equal(0, result.GetProperty("data").GetProperty("archivedRuns").GetInt32());
    }

    private static void AssertStorageIdentityRefusal(ProcessResult run)
    {
        Assert.False(run.TimedOut);
        Assert.Equal(1, run.ExitCode);
        Assert.Contains("Coverage storage operation failed", run.StandardError, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(run.StandardOutput);
        var result = document.RootElement;
        Assert.Equal("failed", result.GetProperty("status").GetString());
        Assert.Equal("none", result.GetProperty("sideEffects").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("data").ValueKind);
        Assert.False(result.GetProperty("observation").GetProperty("complete").GetBoolean());
        var diagnostic = result.GetProperty("diagnostics")[0];
        Assert.Equal("ASCOV201", diagnostic.GetProperty("code").GetString());
        Assert.True(diagnostic.GetProperty("reason").GetString() is "IdentityMismatch" or "VolumeIdentityMismatch");
        Assert.DoesNotContain("18446744073709551614", run.StandardOutput, StringComparison.Ordinal);
        Assert.DoesNotContain("18446744073709551613", run.StandardOutput, StringComparison.Ordinal);
    }

    private static Dictionary<string, byte[]> CaptureDirectoryBytes(string root)
        => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(root, path), File.ReadAllBytes, StringComparer.Ordinal);

    private static void AssertDirectoryBytesEqual(IReadOnlyDictionary<string, byte[]> expected, IReadOnlyDictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, bytes) in expected) Assert.Equal(bytes, actual[path]);
    }

    private static void AssertPrivateStoreMetadata(string root)
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).Append(root))
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory) & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file) & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
    }

    private static void VerifyPackageHashRoundTrip(string sourcePackage, string packagesPath, string packageId, string version)
    {
        var cachedPackage = FindCachedPackage(Path.GetDirectoryName(packagesPath)!, packagesPath, packageId, version);
        VerifyNupkgIdentity(cachedPackage, packageId, version);
        // Compare the archives themselves instead of treating NuGet cache metadata as candidate bytes.
        Assert.Equal(HashFile(sourcePackage), HashFile(cachedPackage));
    }

    private static string FindCachedPackage(string temporaryRoot, string packagesPath, string packageId, string version)
    {
        var expectedName = $"{packageId}.{version}.nupkg";
        var candidates = Directory.Exists(packagesPath)
            ? Directory.GetFiles(packagesPath, "*.nupkg", SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetFileName(path), expectedName, StringComparison.OrdinalIgnoreCase))
                .ToArray()
            : [];
        if (candidates.Length == 0 && Directory.Exists(temporaryRoot))
        {
            var feedPath = TestPathUtils.PathUnder(temporaryRoot, "feed");
            candidates = Directory.GetFiles(temporaryRoot, "*.nupkg", SearchOption.AllDirectories)
                .Where(path => string.Equals(Path.GetFileName(path), expectedName, StringComparison.OrdinalIgnoreCase))
                .Where(path => !path.StartsWith(feedPath + Path.DirectorySeparatorChar, PathComparison))
                .ToArray();
        }

        return Assert.Single(candidates);
    }

    private static XDocument VerifyNupkgIdentity(string packagePath, string expectedId, string expectedVersion)
    {
        var nuspec = ReadNuspec(packagePath);
        XNamespace namespaceName = nuspec.Root?.Name.Namespace ?? XNamespace.None;
        var metadata = Assert.IsType<XElement>(nuspec.Root?.Element(namespaceName + "metadata"));
        Assert.Equal(expectedId, (string?)metadata.Element(namespaceName + "id"));
        Assert.Equal(expectedVersion, (string?)metadata.Element(namespaceName + "version"));
        return nuspec;
    }

    private static string HashProviderAssembly(string packagePath, string prefix)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        // Keep the duplicate-entry check without expanding the rest of the bundled CLI.
        var entries = archive.Entries.ToDictionary(entry => entry.FullName, StringComparer.Ordinal);
        var assembly = Assert.Single(entries.Values, entry =>
            entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && string.Equals(entry.Name, ProviderAssemblyName, StringComparison.Ordinal));
        using var stream = assembly.Open();
        return Convert.ToHexString(SHA512.HashData(stream));
    }

    private static XDocument ReadNuspec(string packagePath)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        var entry = Assert.Single(archive.Entries, static candidate => candidate.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }

    private static string FindPackage(string feedPath, string packageId, string version)
    {
        var path = TestPathUtils.PathUnder(feedPath, $"{packageId}.{version}.nupkg");
        Assert.True(File.Exists(path), $"The isolated feed is missing {packageId}/{version}.");
        return path;
    }

    private static string GetInstalledExecutable(string toolPath)
    {
        var name = OperatingSystem.IsWindows() ? "appsurface.exe" : "appsurface";
        var executable = TestPathUtils.PathUnder(toolPath, name);
        Assert.True(File.Exists(executable), "The isolated candidate install did not create the appsurface tool shim.");
        return executable;
    }

    private static IReadOnlyDictionary<string, string> CaptureProtectedInputs(
        string repositoryRoot,
        IReadOnlyList<string> sourceProjects)
    {
        var paths = new HashSet<string>(sourceProjects, PathComparer);
        var scanned = new HashSet<string>(PathComparer);
        foreach (var project in sourceProjects)
        {
            // The same directory can own several projects. Its JSON inputs include packages.lock.json.
            var projectDirectory = Path.GetDirectoryName(project)!;
            var pendingDirectories = new Stack<string>();
            pendingDirectories.Push(projectDirectory);
            while (pendingDirectories.TryPop(out var directory))
            {
                if (!scanned.Add(directory))
                    continue;

                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    var name = Path.GetFileName(child);
                    if (name is not ("bin" or "obj" or ".git" or ".vs" or "node_modules" or "TestResults" or "artifacts"))
                    {
                        pendingDirectories.Push(child);
                    }
                }

                foreach (var source in Directory.EnumerateFiles(directory))
                {
                    var extension = Path.GetExtension(source);
                    if (extension is ".cs" or ".csproj" or ".props" or ".targets" or ".json" or ".sql" or ".resx"
                        or ".xml" or ".config" or ".md" or ".txt")
                    {
                        paths.Add(source);
                    }
                }
            }
        }

        foreach (var path in new[]
        {
            "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "NuGet.Config", "global.json",
        }.Select(relativePath => TestPathUtils.PathUnder(repositoryRoot, relativePath)))
        {
            if (File.Exists(path))
            {
                paths.Add(path);
            }
        }

        return paths.ToDictionary(static path => path, HashFile, PathComparer);
    }

    private static void AssertProtectedInputsUnchanged(
        IReadOnlyDictionary<string, string> before,
        IReadOnlyDictionary<string, string> after)
    {
        Assert.Equal(before.Keys.Order(PathComparer), after.Keys.Order(PathComparer));
        foreach (var (path, hash) in before)
        {
            Assert.Equal(hash, after[path]);
        }
    }

    // Only share a database when the next setup replaces every prior change. Keep independent
    // databases for the changed checksum, function, index and privileges so findings cannot mask one another.
    private static async Task AssertInstalledFindingsAsync(
        IReadOnlyList<DurableDoctorMatrixRow> matrixRows,
        string executable,
        string toolPath,
        IReadOnlyDictionary<string, string> environment,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        CancellationToken cancellationToken)
    {
        await using (var schema = await CreateStoreAsync())
        {
            await schema.TrapPruneFunctionBodyAsync(cancellationToken);
            await schema.MutateAsync("""
                UPDATE appsurface_durable.store_metadata
                SET minimum_reader_version = 1, maximum_reader_version = 10,
                    minimum_writer_version = 1, maximum_writer_version = 10 WHERE singleton
                """, cancellationToken);
            await CheckRowsAsync(schema, "D15", "D16");

            // The downgrade overwrites all four compatibility bounds from the preceding case.
            await schema.MutateAsync("""
                DELETE FROM appsurface_durable.schema_migration WHERE version = 12;
                UPDATE appsurface_durable.store_metadata
                SET schema_version = 11, minimum_reader_version = 11, maximum_reader_version = 11,
                    minimum_writer_version = 11, maximum_writer_version = 11 WHERE singleton
                """, cancellationToken);
            await CheckRowsAsync(schema, "D13", "D14");
        }

        await using (var migration = await CreateStoreAsync())
        {
            await migration.TrapPruneFunctionBodyAsync(cancellationToken);
            await migration.MutateAsync(
                "UPDATE appsurface_durable.schema_migration SET sha256 = repeat('f', 64) WHERE version = 11",
                cancellationToken);
            await CheckRowsAsync(migration, "D17", "D18");

            // Dropping the entire schema also removes the damaged migration.
            await migration.MutateAsync("DROP SCHEMA appsurface_durable CASCADE", cancellationToken);
            await CheckRowsAsync(migration, "D11", "D12");
        }

        await using (var function = await CreateStoreAsync())
        {
            await function.TrapPruneFunctionBodyAsync(cancellationToken);
            await function.MutateAsync(
                "ALTER FUNCTION appsurface_durable.prune_runtime_heartbeats(interval,integer,text,uuid) RENAME TO issue801_missing_prune",
                cancellationToken);
            await CheckRowsAsync(function, "D19");
        }

        await using (var retention = await CreateStoreAsync())
        {
            await retention.TrapPruneFunctionBodyAsync(cancellationToken);
            await retention.MutateAsync("DROP INDEX appsurface_durable.ix_runtime_heartbeat_retention", cancellationToken);
            await retention.SeedHeartbeatAsync(age: TimeSpan.FromSeconds(10), cancellationToken: cancellationToken);
            await CheckRowsAsync(retention, "D20");

            await retention.MutateAsync("""
                DELETE FROM appsurface_durable.runtime_heartbeat;
                CREATE INDEX ix_runtime_heartbeat_retention ON appsurface_durable.runtime_heartbeat (last_heartbeat_at DESC, worker_id)
                """, cancellationToken);
            await CheckRowsAsync(retention, "D21");
        }

        await using (var credential = await CreateStoreAsync())
        {
            await credential.TrapPruneFunctionBodyAsync(cancellationToken);
            await credential.MutateAsync(
                $"GRANT DELETE ON appsurface_durable.runtime_heartbeat TO \"{credential.RuntimeRole}\"", cancellationToken);
            await CheckRowsAsync(credential, "D22", "D23");
        }

        Task<DurableDoctorFixture> CreateStoreAsync()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DurableDoctorFixture.CreateAsync();
        }

        async Task CheckRowsAsync(DurableDoctorFixture fixture, params string[] ids)
        {
            // A paired row starts with the state just verified after the unpaired invocation.
            var before = await fixture.ReadDurableStateFingerprintAsync(cancellationToken);
            foreach (var id in ids)
            {
                var row = Assert.Single(matrixRows, candidate => candidate.Id == id);
                await AssertInstalledMatrixRowAsync(fixture, row, executable, toolPath, environment,
                    connectionEnvironmentName, epochEnvironmentName, cancellationToken);
                Assert.Equal(before, await fixture.ReadDurableStateFingerprintAsync(cancellationToken));
            }
        }
    }

    private static async Task AssertInstalledMatrixRowAsync(
        DurableDoctorFixture fixture,
        DurableDoctorMatrixRow row,
        string executable,
        string toolPath,
        IReadOnlyDictionary<string, string> environment,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        CancellationToken cancellationToken)
    {
        var connectionString = fixture.RuntimeConnectionString;
        var run = await RunDoctorAsync(
            executable,
            toolPath,
            environment,
            connectionEnvironmentName,
            epochEnvironmentName,
            connectionString,
            fixture.RuntimeEpoch,
            row.WorkerPair ? DurableDoctorFixture.RuntimeWorkerId : null,
            json: true,
            extraArguments: [],
            cancellationToken);
        AssertDoctorProcessOutput(
            run,
            row,
            connectionString,
            "json",
            connectionEnvironmentName,
            epochEnvironmentName,
            row.WorkerPair ? TimeSpan.FromSeconds(15) : null);
        if (row.TerminalCategories.Count != 0)
        {
            AssertTerminalCategories(run.StandardOutput, row);
        }
    }

    private static async Task ConfigureScenarioAsync(
        DurableDoctorFixture fixture,
        InstalledScenario scenario,
        CancellationToken cancellationToken)
    {
        var epoch = scenario.StoreEpoch ?? fixture.RuntimeEpoch;
        await fixture.MutateAsync(
            $"DELETE FROM appsurface_durable.runtime_heartbeat; UPDATE appsurface_durable.store_metadata SET active_runtime_epoch = '{epoch:D}' WHERE singleton",
            cancellationToken);

        if (scenario.WorkerId is not null && scenario.Age is { } age)
        {
            await fixture.SeedHeartbeatAsync(
                scenario.WorkerId,
                age,
                scenario.RuntimeEpoch,
                scenario.Draining,
                cancellationToken);
        }
    }

    /// <summary>Arranges a live heartbeat after process startup, before the doctor's read-only snapshot.</summary>
    /// <remarks>The existing ten-second work deadline is shorter than the unchanged fifteen-second freshness
    /// threshold. Exact equality remains covered by the pure D04 matrix, independent of process scheduling.</remarks>
    private static async Task<(ProcessResult Run, string Before, string ConnectionString)> RunFreshBoundaryDoctorAsync(
        DurableDoctorFixture fixture,
        string executable,
        string toolPath,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        string connectionString,
        Guid runtimeEpoch,
        string workerId,
        CancellationToken cancellationToken)
    {
        var applicationName = $"doctor-installed-d04-{Guid.NewGuid():N}";
        var identifiedConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = applicationName,
        }.ConnectionString;
        await using var fenceConnection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(fixture.AdministrativeConnectionString)
        {
            Pooling = false,
        }.ConnectionString);
        await fenceConnection.OpenAsync(cancellationToken);
        await using (var fenceCommand = new NpgsqlCommand("SELECT pg_catalog.pg_advisory_lock(@key)", fenceConnection))
        {
            fenceCommand.Parameters.AddWithValue("key", DurableDoctorService.MigrationAdvisoryLock);
            await fenceCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var doctorTask = RunDoctorAsync(
                executable,
                toolPath,
                baseEnvironment,
                connectionEnvironmentName,
                epochEnvironmentName,
                identifiedConnectionString,
                runtimeEpoch,
                workerId,
                json: true,
                extraArguments: [],
                cancellationToken);
        string before;
        ProcessResult result;
        try
        {
            await WaitForAdvisoryLockWaiterAsync(
                fixture,
                applicationName,
                TimeSpan.FromSeconds(7),
                cancellationToken);
            await fixture.SeedHeartbeatAsync(workerId, TimeSpan.Zero, runtimeEpoch, draining: false, cancellationToken);
            before = await fixture.ReadDurableStateFingerprintAsync(cancellationToken);
        }
        finally
        {
            try
            {
                await UnlockAndCloseFenceAsync(fenceConnection);
            }
            finally
            {
                // RunDoctorAsync already owns the original process and kill deadlines. Always join it.
                result = await doctorTask;
            }
        }

        return (result, before, identifiedConnectionString);
    }

    private static async Task UnlockAndCloseFenceAsync(NpgsqlConnection connection)
    {
        if (connection.FullState == System.Data.ConnectionState.Closed)
        {
            return;
        }

        try
        {
            using var cleanup = new CancellationTokenSource(KillWaitTimeout);
            await using var unlock = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_unlock(@key)", connection);
            unlock.Parameters.AddWithValue("key", DurableDoctorService.MigrationAdvisoryLock);
            Assert.True(await unlock.ExecuteScalarAsync(cleanup.Token) is true,
                "The installed doctor fixture did not release its owned migration fence.");
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    /// <summary>Checks the actual child observation, then selects the exact current/stale matrix expectations.</summary>
    /// <remarks>
    /// The seeded row and independent PostgreSQL clock bracket prevent a reported age or status from choosing its own
    /// expectation. The pure matrix separately requires success at 15 seconds and failure one tick later.
    /// </remarks>
    private static DurableDoctorMatrixRow AssertBoundaryHeartbeatOutput(
        ProcessResult run,
        IReadOnlyList<DurableDoctorMatrixRow> matrixRows,
        DurableDoctorHeartbeat heartbeat,
        DateTimeOffset earliestObservation,
        DateTimeOffset latestObservation)
    {
        Assert.False(run.TimedOut, "The installed boundary doctor exceeded its finite timeout.");
        using var document = JsonDocument.Parse(run.StandardOutput);
        var root = document.RootElement;
        var observedAt = root.GetProperty("observedAtUtc").GetDateTimeOffset();
        Assert.InRange(observedAt, earliestObservation, latestObservation);
        var worker = root.GetProperty("worker");
        Assert.True(worker.GetProperty("found").GetBoolean());
        Assert.Equal(DurableDoctorFixture.RuntimeWorkerId, worker.GetProperty("workerId").GetString());
        Assert.Equal(heartbeat.RuntimeEpoch, worker.GetProperty("runtimeEpoch").GetGuid());
        Assert.False(worker.GetProperty("isDraining").GetBoolean());
        Assert.Equal(heartbeat.LastHeartbeatAtUtc, worker.GetProperty("lastHeartbeatAtUtc").GetDateTimeOffset());
        var age = Math.Max(0L, (observedAt - heartbeat.LastHeartbeatAtUtc!.Value).Ticks);
        Assert.Equal(age, worker.GetProperty("ageTicks").GetInt64());
        var staleAfter = DurableDoctorFixture.ReferenceStaleAfter.Ticks;
        Assert.Equal(staleAfter, worker.GetProperty("staleAfterTicks").GetInt64());
        var stale = age > staleAfter;
        Assert.Equal(stale ? "stale" : "current", worker.GetProperty("state").GetString());
        return Assert.Single(matrixRows, candidate => candidate.Id == (stale ? "D05" : "D04"));
    }

    private static string CreateUnavailableConnectionString(string baseConnectionString) =>
        new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Host = "127.0.0.1",
            Port = 1,
            Pooling = false,
            Timeout = 1,
            CommandTimeout = 1,
        }.ConnectionString;

    private static async Task<ProcessResult> RunDoctorAsync(
        string executable,
        string workingDirectory,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        string connectionString,
        Guid runtimeEpoch,
        string? workerId,
        bool json,
        IReadOnlyList<string> extraArguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (name, value) in baseEnvironment)
        {
            startInfo.Environment[name] = value;
        }

        startInfo.Environment.Remove("APPSURFACE_DURABLE_CONNECTION");
        startInfo.Environment.Remove("APPSURFACE_DURABLE_RUNTIME_EPOCH");
        startInfo.Environment[connectionEnvironmentName] = connectionString;
        startInfo.Environment[epochEnvironmentName] = runtimeEpoch.ToString("D");

        AddArguments(startInfo,
            "durable", "doctor",
            "--connection-env", connectionEnvironmentName,
            "--runtime-epoch-env", epochEnvironmentName,
            "--format", json ? "json" : "text",
            "--timeout", "10s");
        if (workerId is not null)
        {
            AddArguments(startInfo, "--worker-id", workerId, "--stale-after", "15s");
        }
        AddArguments(startInfo, extraArguments.ToArray());

        Assert.DoesNotContain(connectionString, startInfo.ArgumentList, StringComparer.Ordinal);
        Assert.DoesNotContain(ConnectionSecret, startInfo.ArgumentList, StringComparer.Ordinal);
        return await RunProcessAsync(startInfo, DoctorTimeout, cancellationToken);
    }

    private static void AssertDoctorProcessOutput(
        ProcessResult run,
        DurableDoctorMatrixRow row,
        string connectionString,
        string format,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        TimeSpan? staleAfter)
    {
        Assert.False(run.TimedOut, "The installed doctor child process exceeded its finite timeout and was terminated.");
        Assert.True(row.ExitCode == run.ExitCode,
            $"Installed doctor matrix row {row.Id} ({row.Scenario}) expected exit {row.ExitCode}, actual {run.ExitCode}.");
        AssertOutputDoesNotExposeSecrets(run, connectionString);
        Assert.True(string.IsNullOrWhiteSpace(run.StandardError), "The installed doctor emitted unexpected stderr output.");
        Assert.True(run.StandardOutput.EndsWith('\n'), "The installed doctor output must end with a newline.");

        if (format == "text")
        {
            foreach (var code in row.ExpectedCodes)
            {
                Assert.Contains(code, run.StandardOutput, StringComparison.Ordinal);
            }
            if (row.NextAction == "verify")
            {
                Assert.Contains("Next action: Run the application's composition verifier", run.StandardOutput, StringComparison.Ordinal);
                Assert.Contains("  Required input: consumer verifier command\n", run.StandardOutput, StringComparison.Ordinal);
                Assert.Contains("  Documentation: https://github.com/forge-trust/AppSurface/blob/main/start-here/durable-worker.md\n",
                    run.StandardOutput, StringComparison.Ordinal);
            }
            return;
        }

        using var document = JsonDocument.Parse(run.StandardOutput);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(row.Scenario == "caller-canceled" ? "canceled" : StatusForExit(row.ExitCode),
            root.GetProperty("status").GetString());
        Assert.Equal(row.ExitCode, root.GetProperty("exitCode").GetInt32());
        Assert.Equal(row.ExpectedChecks.Select(ToStatus).ToArray(),
            root.GetProperty("requestedChecks").EnumerateArray()
                .Select(static check => check.GetProperty("status").GetString()!)
                .ToArray());
        Assert.Equal(row.WorkerPair,
            root.GetProperty("requestedChecks").EnumerateArray().Last().GetProperty("requested").GetBoolean());
        Assert.Equal(row.ExpectedCodes,
            root.GetProperty("findings").EnumerateArray()
                .Select(static finding => finding.GetProperty("code").GetString()!)
                .ToArray());
        AssertNextAction(
            row,
            root.GetProperty("nextAction"),
            connectionEnvironmentName,
            epochEnvironmentName,
            staleAfter,
            format);
        if (row.TerminalCategories.Count != 0)
        {
            AssertTerminalCategories(run.StandardOutput, row);
        }
    }

    private static void AssertTextProcessOutput(
        ProcessResult run,
        DurableDoctorMatrixRow row,
        string connectionString,
        string connectionEnvironmentName,
        string epochEnvironmentName)
    {
        Assert.False(run.TimedOut, "The installed text-mode doctor child process exceeded its finite timeout and was terminated.");
        Assert.Equal(row.ExitCode, run.ExitCode);
        AssertOutputDoesNotExposeSecrets(run, connectionString);
        Assert.True(string.IsNullOrWhiteSpace(run.StandardError), "The installed text-mode doctor emitted unexpected stderr output.");
        Assert.True(run.StandardOutput.EndsWith('\n'), "The installed text-mode doctor output must end with a newline.");
        foreach (var code in row.ExpectedCodes)
        {
            Assert.Contains(code, run.StandardOutput, StringComparison.Ordinal);
        }
        if (row.NextAction == "verify")
        {
            Assert.Contains("Next action: Run the application's composition verifier", run.StandardOutput, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(connectionEnvironmentName, run.StandardOutput, StringComparison.Ordinal);
            Assert.Contains(epochEnvironmentName, run.StandardOutput, StringComparison.Ordinal);
        }
    }

    private static void AssertNextAction(
        DurableDoctorMatrixRow row,
        JsonElement action,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        TimeSpan? staleAfter,
        string format)
    {
        var expectedKind = row.NextAction == "verify" ? "application-verifier" : "command";
        Assert.Equal(expectedKind, action.GetProperty("kind").GetString());
        var command = action.GetProperty("command");
        if (row.NextAction == "verify")
        {
            Assert.Equal(JsonValueKind.Null, command.ValueKind);
            Assert.Equal(["consumer verifier command"],
                action.GetProperty("requiredInputs").EnumerateArray().Select(static input => input.GetString()));
            Assert.Equal("https://github.com/forge-trust/AppSurface/blob/main/start-here/durable-worker.md",
                action.GetProperty("documentationUrl").GetString());
            return;
        }

        Assert.Equal("appsurface", command.GetProperty("executable").GetString());
        var arguments = command.GetProperty("arguments").EnumerateArray()
            .Select(static argument => argument.GetString()!).ToArray();
        if (row.NextAction == "status")
        {
            Assert.Equal(["durable", "schema", "status", "--connection-env", connectionEnvironmentName], arguments);
            return;
        }
        if (row.NextAction == "help")
        {
            Assert.Equal(["durable", "doctor", "--help"], arguments);
            return;
        }

        Assert.Contains("durable", arguments);
        Assert.Contains("doctor", arguments);
        AssertArgumentPair(arguments, "--connection-env", connectionEnvironmentName);
        AssertArgumentPair(arguments, "--runtime-epoch-env", epochEnvironmentName);
        AssertArgumentPair(arguments, "--format", format);
        AssertArgumentPair(arguments, "--timeout", "10s");
        if (row.WorkerPair)
        {
            AssertArgumentPair(arguments, "--worker-id", DurableDoctorFixture.RuntimeWorkerId);
            AssertArgumentPair(arguments, "--stale-after", FormatSeconds(staleAfter
                ?? throw new Xunit.Sdk.XunitException("A paired matrix row requires a stale threshold.")));
        }
    }

    private static void AssertArgumentPair(IReadOnlyList<string> arguments, string name, string value)
    {
        var index = -1;
        for (var candidate = 0; candidate < arguments.Count; candidate++)
        {
            if (string.Equals(arguments[candidate], name, StringComparison.Ordinal))
            {
                index = candidate;
                break;
            }
        }
        Assert.True(index >= 0 && index + 1 < arguments.Count, $"The installed doctor's suggested command omitted {name}.");
        Assert.Equal(value, arguments[index + 1]);
    }

    private static void AssertTerminalCategories(string json, DurableDoctorMatrixRow row)
    {
        using var document = JsonDocument.Parse(json);
        var categories = document.RootElement.GetProperty("findings")[0]
            .GetProperty("failedChecks").EnumerateArray()
            .Select(static category => category.GetString()!).ToArray();
        Assert.NotEmpty(categories);
        Assert.All(categories, category => Assert.Contains(category, row.TerminalCategories));
    }

    private static string StatusForExit(int exitCode) => exitCode switch
    {
        0 => "passed",
        1 => "failed",
        2 => "findings",
        3 => "invalid-input",
        4 => "unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(exitCode)),
    };

    private static string ToStatus(string state) => state switch
    {
        "P" => "passed",
        "F" => "finding",
        "NC" => "not-checked",
        "NR" => "not-requested",
        _ => throw new InvalidDataException("The shared doctor matrix contains an unknown check state."),
    };

    private static void AssertOutputDoesNotExposeSecrets(ProcessResult run, string connectionString)
    {
        var output = run.StandardOutput + run.StandardError;
        Assert.False(output.Contains(ConnectionSecret, StringComparison.Ordinal), "An installed doctor process stream exposed the password sentinel.");
        Assert.False(output.Contains(connectionString, StringComparison.Ordinal), "An installed doctor process stream exposed its connection string.");
        Assert.False(output.Contains("durable-doctor-prune-invocation-sentinel", StringComparison.Ordinal), "An installed doctor process exposed the prune trap exception.");
        Assert.False(output.Contains("CliFx", StringComparison.Ordinal), "An installed doctor process exposed a framework parser error.");
    }

    private static async Task AssertCallerCancellationAsync(
        DurableDoctorFixture fixture,
        string executable,
        string toolPath,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        CancellationToken cancellationToken)
    {
        Assert.False(OperatingSystem.IsWindows(),
            "The installed SIGINT proof requires the Unix release-evidence lane; a skipped interrupt cannot prove D26.");

        var matrixRow = Assert.Single(DurableDoctorV1Matrix.Load(), static row => row.Id == "D26");
        var applicationName = $"doctor-installed-cancel-{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.RuntimeConnectionString)
        {
            ApplicationName = applicationName,
        }.ConnectionString;
        var fingerprintBefore = await fixture.ReadDurableStateFingerprintAsync(cancellationToken);
        await using var lockConnection = new NpgsqlConnection(fixture.AdministrativeConnectionString);
        await lockConnection.OpenAsync(cancellationToken);
        await using (var lockCommand = new NpgsqlCommand(
            "SELECT pg_catalog.pg_advisory_lock(@key)", lockConnection))
        {
            lockCommand.Parameters.AddWithValue("key", DurableDoctorService.MigrationAdvisoryLock);
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        var startInfo = CreateDoctorStartInfo(
            executable,
            toolPath,
            baseEnvironment,
            connectionEnvironmentName,
            epochEnvironmentName,
            connectionString,
            fixture.RuntimeEpoch,
            workerId: null,
            json: true);
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        Assert.True(process.Start(), "The installed doctor cancellation child process could not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            await WaitForAdvisoryLockWaiterAsync(
                fixture,
                applicationName,
                TimeSpan.FromSeconds(7),
                cancellationToken);
            var interrupt = new ProcessStartInfo("kill")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            AddArguments(interrupt, "-INT", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var interruptResult = await RunProcessAsync(interrupt, TimeSpan.FromSeconds(5), cancellationToken);
            Assert.False(interruptResult.TimedOut, "The installed doctor interrupt signal helper timed out.");
            Assert.Equal(0, interruptResult.ExitCode);

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            wait.CancelAfter(DoctorTimeout);
            try
            {
                await process.WaitForExitAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                throw new Xunit.Sdk.XunitException("The installed doctor did not finish after caller cancellation.");
            }

            var output = await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(KillWaitTimeout, cancellationToken);
            var canceledRun = new ProcessResult(process.ExitCode, output[0], output[1], TimedOut: false);
            AssertDoctorProcessOutput(
                canceledRun,
                matrixRow,
                connectionString,
                "json",
                connectionEnvironmentName,
                epochEnvironmentName,
                staleAfter: null);
            Assert.Equal(fingerprintBefore, await fixture.ReadDurableStateFingerprintAsync(cancellationToken));
        }
        finally
        {
            if (!process.HasExited)
            {
                TryKill(process);
                using var stopWait = new CancellationTokenSource(KillWaitTimeout);
                try
                {
                    await process.WaitForExitAsync(stopWait.Token);
                }
                catch (OperationCanceledException)
                {
                    // The process was killed; do not strand an owned child if its runtime cannot be reaped.
                }
            }
        }
    }

    private static async Task WaitForAdvisoryLockWaiterAsync(
        DurableDoctorFixture fixture,
        string applicationName,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(fixture.AdministrativeConnectionString);
        await connection.OpenAsync(cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        while (true)
        {
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS
                (
                    SELECT 1
                    FROM pg_catalog.pg_stat_activity AS activity
                    JOIN pg_catalog.pg_locks AS lock ON lock.pid = activity.pid
                    WHERE activity.application_name = @application_name
                      AND activity.datname = current_database()
                      AND lock.locktype = 'advisory'
                      AND NOT lock.granted
                )
                """, connection);
            command.Parameters.AddWithValue("application_name", applicationName);
            if (await command.ExecuteScalarAsync(deadline.Token) is true)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), deadline.Token);
        }
    }

    private static ProcessStartInfo CreateDoctorStartInfo(
        string executable,
        string workingDirectory,
        IReadOnlyDictionary<string, string> baseEnvironment,
        string connectionEnvironmentName,
        string epochEnvironmentName,
        string connectionString,
        Guid runtimeEpoch,
        string? workerId,
        bool json)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (name, value) in baseEnvironment)
        {
            startInfo.Environment[name] = value;
        }
        startInfo.Environment.Remove("APPSURFACE_DURABLE_CONNECTION");
        startInfo.Environment.Remove("APPSURFACE_DURABLE_RUNTIME_EPOCH");
        startInfo.Environment[connectionEnvironmentName] = connectionString;
        startInfo.Environment[epochEnvironmentName] = runtimeEpoch.ToString("D");
        AddArguments(startInfo,
            "durable", "doctor",
            "--connection-env", connectionEnvironmentName,
            "--runtime-epoch-env", epochEnvironmentName,
            "--format", json ? "json" : "text",
            "--timeout", "10s");
        if (workerId is not null)
        {
            AddArguments(startInfo, "--worker-id", workerId, "--stale-after", "15s");
        }
        Assert.DoesNotContain(connectionString, startInfo.ArgumentList, StringComparer.Ordinal);
        Assert.DoesNotContain(ConnectionSecret, startInfo.ArgumentList, StringComparer.Ordinal);
        return startInfo;
    }

    private static async Task<ProcessResult> RunProcessAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
        {
            throw new InvalidOperationException("A bounded installed-tool child process did not start.");
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        var timedOut = false;
        try
        {
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutSource.Token);
            }
            catch (OperationCanceledException) when (!process.HasExited)
            {
                timedOut = true;
                TryKill(process);
                using var reap = new CancellationTokenSource(KillWaitTimeout);
                try
                {
                    await process.WaitForExitAsync(reap.Token);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException("An installed-tool child process could not be reaped after termination.");
                }
            }

            var output = await Task.WhenAll(stdoutTask, stderrTask).WaitAsync(KillWaitTimeout, cancellationToken);
            return new ProcessResult(process.ExitCode, output[0], output[1], timedOut);
        }
        catch
        {
            if (!process.HasExited)
            {
                TryKill(process);
                using var reap = new CancellationTokenSource(KillWaitTimeout);
                try
                {
                    await process.WaitForExitAsync(reap.Token);
                }
                catch (OperationCanceledException)
                {
                    // Preserve the original process/test failure after making a bounded kill attempt.
                }
            }
            throw;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process exited between the state check and Kill.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The process is already exiting or the platform declined a duplicate kill.
        }
    }

    private static void AssertProcessSucceeded(string description, ProcessResult result)
    {
        Assert.False(result.TimedOut, $"The {description} child process exceeded its finite timeout and was terminated. Output: {FormatFailureOutput(result.StandardOutput)} Error: {FormatFailureOutput(result.StandardError)}");
        Assert.True(result.ExitCode == 0, $"The {description} child process failed with exit code {result.ExitCode}. Output: {FormatFailureOutput(result.StandardOutput)} Error: {FormatFailureOutput(result.StandardError)}");
    }

    private static ProcessStartInfo CreateDotnetStartInfo(string workingDirectory, IReadOnlyDictionary<string, string> environment)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var (name, value) in environment)
        {
            startInfo.Environment[name] = value;
        }
        startInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        startInfo.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        return startInfo;
    }

    private static Dictionary<string, string> CreateBaseProcessEnvironment(string cliHomePath, string packagesPath) => new(StringComparer.Ordinal)
    {
        ["DOTNET_CLI_HOME"] = cliHomePath,
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
        ["DOTNET_NOLOGO"] = "1",
        ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
        ["NUGET_PACKAGES"] = packagesPath,
        ["NUGET_HTTP_CACHE_PATH"] = TestPathUtils.PathUnder(Path.GetDirectoryName(packagesPath)!, "http-cache"),
    };

    private static void AddArguments(ProcessStartInfo startInfo, params string[] arguments)
    {
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA512.HashData(stream));
    }

    private static string FormatSeconds(TimeSpan value) =>
        value.Ticks % TimeSpan.TicksPerSecond == 0
            ? $"{value.Ticks / TimeSpan.TicksPerSecond}s"
            : $"{value.TotalSeconds.ToString("0.#######", System.Globalization.CultureInfo.InvariantCulture)}s";

    /// <summary>Redacts the fixture credential and keeps the most recent diagnostics within the per-stream output limit.</summary>
    internal static string FormatFailureOutput(string value)
    {
        const int maximumCharacters = 2_000;
        const string truncationNotice = "[earlier output truncated]\n";
        var sanitized = value.Replace(ConnectionSecret, "<redacted-password>", StringComparison.Ordinal);
        return sanitized.Length <= maximumCharacters
            ? sanitized
            : truncationNotice + sanitized[^(maximumCharacters - truncationNotice.Length)..];
    }

    private static void TryDeleteTemporaryDirectory(string path)
    {
        if (!Directory.Exists(path)
            || !Path.GetFileName(path).StartsWith("appsurface-issue801-tool-", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup after all child processes have been reaped.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup after all child processes have been reaped.
        }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly Guid OtherEpoch = Guid.Parse("d6e5279f-1c12-447c-a44d-3d4c5b45998d");

    private sealed record InstalledScenario(
        string MatrixId,
        string? WorkerId,
        TimeSpan? Age,
        Guid? RuntimeEpoch,
        bool Draining,
        Guid? StoreEpoch = null,
        bool Unavailable = false);

    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut);
}
