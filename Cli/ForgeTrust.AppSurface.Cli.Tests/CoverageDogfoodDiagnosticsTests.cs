extern alias DogfoodAssembly;

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using CoverageDogfood = DogfoodAssembly::CoverageDogfood;
using CoverageDogfoodPolicyWriter = DogfoodAssembly::CoverageDogfoodPolicyWriter;
using CoverageDogfoodShadowProofWriter = DogfoodAssembly::CoverageDogfoodShadowProofWriter;
using DogfoodProducerInventory = DogfoodAssembly::ForgeTrust.AppSurface.Coverage.NativeInventory.NativeCoverageProducerInventory;
using InvocationMeasurements = DogfoodAssembly::InvocationMeasurements;
using NativeCoverageCaptureInputs = DogfoodAssembly::NativeCoverageCaptureInputs;
using OperationAccounting = DogfoodAssembly::OperationAccounting;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Checks safe user-facing option diagnostics from the Dogfood executable.</summary>
public sealed class CoverageDogfoodDiagnosticsTests
{
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 5)]
    public void HostedInventoryMatchesTheDogfoodSupplementPolicy(bool includeKeycloak, int expectedCount)
    {
        using var inventory = JsonDocument.Parse(NativeCoverageProducerInventory.SerializeWorkflowInventory(includeKeycloak));
        // Match the fields projected by verify-coverage-v3-fanin.sh.
        var expected = inventory.RootElement.GetProperty("producers").EnumerateArray().Select(producer => new
        {
            id = producer.GetProperty("id").GetString(),
            platform = producer.GetProperty("nativePlatform").GetString(),
            filter = producer.GetProperty("filter").GetString(),
            testProjects = producer.GetProperty("testProjects"),
        }).OrderBy(producer => producer.id, StringComparer.Ordinal).ToArray();
        var supplements = DogfoodProducerInventory.Create(includeKeycloak).Select(producer => producer.ToSupplement())
            .OrderBy(supplement => supplement.Id, StringComparer.Ordinal).ToArray();

        Assert.Equal(expectedCount, supplements.Length);
        Assert.Equal("solution", Assert.Single(supplements, supplement => supplement.Id == "linux").Filter);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected),
            JsonSerializer.SerializeToElement(supplements, CoverageDogfoodPolicyWriter.Json)));
    }

    [Theory]
    [InlineData(CoverageFanInReportProfiles.CoverletCobertura)]
    [InlineData(CoverageFanInReportProfiles.CoverletCoberturaAsync)]
    public void VersionedPolicyWriterAcceptsEachSupportedV3ReportProfile(string profileId)
    {
        var policy = CoverageFanInPolicyTests.Policy() with
        {
            ContractVersion = 3,
            ReportProfileId = profileId,
            DiffPolicyId = CoverageFanInPolicy.VisualBaselinePngDiffPolicyId
        };

        var snapshot = CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(policy, 3);
        var projection = JsonSerializer.SerializeToElement(snapshot, CoverageDogfoodPolicyWriter.Json);

        Assert.Equal(profileId, projection.GetProperty("reportProfileId").GetString());
        var decoded = JsonSerializer.Deserialize<CoverageFanInPolicy>(projection, CoverageDogfoodPolicyWriter.Json);
        Assert.NotNull(decoded);
        Assert.Equal(profileId, decoded.ReportProfileId);
        Assert.Equal(policy.DiffPolicyId, decoded.DiffPolicyId);
        Assert.Equal(CoveragePolicyEncoding.Digest(policy), CoveragePolicyEncoding.Digest(decoded));
    }

    [Fact]
    public void VersionedPolicyWriterRejectsAnUnknownV3ReportProfile()
    {
        var policy = CoverageFanInPolicyTests.Policy() with
        {
            ContractVersion = 3,
            ReportProfileId = "coverlet-collector-cobertura-typo-v1"
        };

        Assert.Throws<InvalidDataException>(() =>
            CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(policy, 3));
    }

    [Fact]
    public void VersionedPolicyWriterKeepsV2ProjectionFreeOfV3ProfileFields()
    {
        var policy = CoverageFanInPolicyTests.Policy();
        var snapshot = CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(policy, 2);
        var projection = JsonSerializer.SerializeToElement(snapshot, CoverageDogfoodPolicyWriter.Json);

        Assert.False(projection.TryGetProperty("contractVersion", out _));
        Assert.False(projection.TryGetProperty("reportProfileId", out _));
        Assert.False(projection.TryGetProperty("diffPolicyId", out _));
        var decoded = JsonSerializer.Deserialize<CoverageFanInPolicy>(projection, CoverageDogfoodPolicyWriter.Json);
        Assert.NotNull(decoded);
        Assert.Equal(2, decoded.ContractVersion);
        Assert.Null(decoded.ReportProfileId);
        Assert.Equal(["tests/First.csproj", "tests/Second.csproj"], decoded.TestProjects);
        Assert.Equal(new CoverageInstrumentation(), decoded.Instrumentation);
        Assert.Equal(new CoverageOperationLimits(), decoded.Limits);
        Assert.Equal(CoveragePolicyEncoding.Digest(policy), CoveragePolicyEncoding.Digest(decoded));
    }

    [Fact]
    public void VersionedPolicyWriterRejectsDuplicatePathsFromTheSolutionInventory()
    {
        using var temp = TestDirectory.Create();
        var solution = TestPathUtils.PathUnder(temp.Path, "Sample.slnx");
        File.WriteAllText(solution, """
            <Solution>
              <Folder Name="/Tests/">
                <Project Path="tests\Sample.Tests.csproj" />
                <Project Path="tests/Other.IntegrationTests.csproj" />
                <Project Path="tests/Sample.Tests.csproj" />
                <Project Path="tests/Ignored.tests.csproj" />
              </Folder>
              <Project Path="src/Library.csproj" />
              <Project />
            </Solution>
            """);
        var projects = CoverageSolutionTestProjects.Read(solution);
        Assert.Equal(["tests/Sample.Tests.csproj", "tests/Other.IntegrationTests.csproj", "tests/Sample.Tests.csproj"], projects);

        var policy = CoverageFanInPolicyTests.Policy() with
        {
            TestProjects = projects
        };

        var exception = Assert.Throws<InvalidDataException>(() =>
            CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(policy, 2));

        Assert.Equal("testProjects", Assert.IsType<ArgumentException>(exception.InnerException).ParamName);
    }

    [Fact]
    public void VersionedPolicyWriterRejectsAnEnvelopeVersionMismatch()
    {
        Assert.Throws<InvalidDataException>(() =>
            CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(CoverageFanInPolicyTests.Policy(), 3));
    }

    [Theory]
    [InlineData(2, null, false)]
    [InlineData(3, CoverageFanInReportProfiles.CoverletCobertura, false)]
    [InlineData(3, CoverageFanInReportProfiles.CoverletCoberturaAsync, true)]
    public void TypedDogfoodRequestsRoundTripThroughTheStrictCliReader(int contractVersion, string? profile, bool patch)
    {
        using var temp = TestDirectory.Create();
        var root = temp.Path;
        var primary = TestPathUtils.PathUnder(root, "primary");
        var composed = TestPathUtils.PathUnder(root, "composed");
        var accepted = TestPathUtils.PathUnder(root, "accepted");
        var policy = CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(CoverageFanInPolicyTests.Policy() with
        {
            ContractVersion = contractVersion,
            ReportProfileId = profile,
            Gate = patch ? new(CoverageGateMode.AggregateAndPatch, DiffBase: new string('c', 40))
                : new(CoverageGateMode.AggregateOnly)
        }, contractVersion);
        var assembly = TestPathUtils.PathUnder(root, "TestAssembly.dll");
        var symbols = profile == CoverageFanInReportProfiles.CoverletCoberturaAsync ? new[] { assembly } : null;
        var patchSha256 = patch ? new string('d', 64) : null;
        (string Operation, object Request)[] requests =
        [
            ("capture", new CoverageCaptureRequest(policy, root, primary, "primary",
                TestPathUtils.PathUnder(root, "coverage.xml"), TestPathUtils.PathUnder(root, "timings.json"))
                { CompilerSymbolAssemblies = symbols }),
            ("collect", new CoverageCollectRequest(policy, root, primary,
                TestPathUtils.PathUnder(root, "collection"), "primary", 30) { CompilerSymbolAssemblies = symbols }),
            ("compose", new CoverageComposeRequest(policy, root, primary, [], composed)),
            ("accept", new CoverageAcceptRequest(policy, root, primary, [], composed, accepted)
                { ExpectedPatchSha256 = patchSha256 }),
            ("verify", new CoverageVerifyRequest(policy, root, primary, [], composed, accepted))
        ];

        foreach (var (operation, request) in requests)
        {
            var (serializedOperation, bytes) = CoverageDogfood.SerializeRequest(contractVersion, request);
            var parsed = CoverageFanInRequestReader.Parse(bytes);
            CoverageFanInRequestReader.ValidateOperationRequest(parsed);
            CoverageFanInRequestReader.ValidateCanonicalPolicy(parsed);
            Assert.Equal(contractVersion, parsed.ContractVersion);
            Assert.Equal(operation, serializedOperation);
            Assert.Equal(operation, parsed.Operation);
            Assert.IsType(request.GetType(), parsed.Request);

            using var envelope = JsonDocument.Parse(bytes);
            var fields = envelope.RootElement.GetProperty("request");
            var wirePolicy = fields.GetProperty("policy");
            Assert.Equal(contractVersion == 3, wirePolicy.TryGetProperty("contractVersion", out _));
            Assert.Equal(contractVersion == 3, wirePolicy.TryGetProperty("reportProfileId", out _));
            if (symbols is not null && operation is ("capture" or "collect"))
                Assert.Equal(assembly, Assert.Single(fields.GetProperty("compilerSymbolAssemblies").EnumerateArray()).GetString());
            else
                Assert.False(fields.TryGetProperty("compilerSymbolAssemblies", out _));

            if (patch && operation == "accept")
                Assert.Equal(patchSha256, fields.GetProperty("expectedPatchSha256").GetString());
            else
                Assert.False(fields.TryGetProperty("expectedPatchSha256", out _));
        }
    }

    [Fact]
    public async Task NativeAndFanInShadowProofWritersKeepTheirOperationAndSerializationContracts()
    {
        using var temp = TestDirectory.Create();
        byte[] manifestBytes = Encoding.UTF8.GetBytes("{\n  \"producer\": \"linux\"\n}\n");
        var nativeOutput = TestPathUtils.PathUnder(temp.Path, "native-output");
        Directory.CreateDirectory(nativeOutput);
        var manifestPath = TestPathUtils.PathUnder(nativeOutput, "capture", "manifest.json");
        Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);
        await File.WriteAllBytesAsync(manifestPath, manifestBytes);
        var expectedHash = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        var binding = CoverageDogfoodShadowProofWriter.ReadCaptureBinding(manifestPath, "linux-x64", manifestBytes.Length);
        Assert.Equal(expectedHash, binding.ManifestSha256);
        var totalBytesLimit = 1024L;
        var policy = CoverageFanInPolicyTests.Policy() with
        {
            ContractVersion = 3,
            ReportProfileId = CoverageFanInReportProfiles.CoverletCobertura,
            Limits = new CoverageOperationLimits(TotalBytes: totalBytesLimit)
        };
        var accounting = new OperationAccounting("capture", 0, totalBytesLimit,
            0, 0, 0, 0, 0, 0);
        var measurements = new InvocationMeasurements();
        await CoverageDogfoodShadowProofWriter.WriteNativeShadowProofAsync(nativeOutput, policy, "git version 2.0",
            measurements, [accounting], null, binding);
        var nativePath = TestPathUtils.PathUnder(nativeOutput, "shadow-proof.json");

        using var native = JsonDocument.Parse(await File.ReadAllBytesAsync(nativePath));
        var nativeRoot = native.RootElement;
        Assert.Equal("native", nativeRoot.GetProperty("operation").GetString());
        Assert.Equal(totalBytesLimit, nativeRoot.GetProperty("limits").GetProperty("totalBytes").GetInt64());
        Assert.True(nativeRoot.GetProperty("accounting").GetProperty("logicalOperationBudgetWithinTotalBytes").GetBoolean());
        var nativeBinding = nativeRoot.GetProperty("captureBinding");
        Assert.Equal("linux-x64", nativeBinding.GetProperty("producerId").GetString());
        Assert.Equal(expectedHash, nativeBinding.GetProperty("manifestSha256").GetString());
        Assert.Equal(expectedHash.ToLowerInvariant(), nativeBinding.GetProperty("manifestSha256").GetString());
        Assert.Equal(JsonValueKind.Null, nativeRoot.GetProperty("diff").GetProperty("expectedPatchSha256").ValueKind);
        Assert.True(nativeRoot.GetProperty("process").TryGetProperty("peakWorkingSetBytes", out var peakWorkingSet));
        Assert.True(peakWorkingSet.ValueKind is JsonValueKind.Number or JsonValueKind.Null);

        var fanInOutput = TestPathUtils.PathUnder(temp.Path, "fanin-output");
        Directory.CreateDirectory(fanInOutput);
        await CoverageDogfoodShadowProofWriter.WriteFanInShadowProofAsync(fanInOutput, policy, "git version 2.0",
            measurements, [accounting], null);
        var fanInPath = TestPathUtils.PathUnder(fanInOutput, "shadow-proof.json");
        var fanInBytes = await File.ReadAllBytesAsync(fanInPath);
        using var fanIn = JsonDocument.Parse(fanInBytes);
        Assert.Equal("fanin", fanIn.RootElement.GetProperty("operation").GetString());
        Assert.Equal(totalBytesLimit, fanIn.RootElement.GetProperty("limits").GetProperty("totalBytes").GetInt64());
        Assert.False(fanIn.RootElement.TryGetProperty("captureBinding", out _));
        Assert.Equal(JsonValueKind.Null, fanIn.RootElement.GetProperty("diff").GetProperty("expectedPatchSha256").ValueKind);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(fanIn.RootElement, CoverageDogfoodPolicyWriter.Json), fanInBytes);
    }

    [Fact]
    public async Task ShadowProofRejectsAccountingWithDifferentPolicyLimit()
    {
        using var temp = TestDirectory.Create();
        var policy = CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(CoverageFanInPolicyTests.Policy() with
        {
            ContractVersion = 3,
            ReportProfileId = CoverageFanInReportProfiles.CoverletCobertura,
            Limits = new CoverageOperationLimits(TotalBytes: 1024)
        }, 3);
        var accounting = new OperationAccounting("capture", 0, 2048, 0, 0, 0, 0, 0, 0);

        await Assert.ThrowsAsync<InvalidDataException>(() => CoverageDogfoodShadowProofWriter.WriteFanInShadowProofAsync(
            temp.Path, policy, "git version 2.0", new InvocationMeasurements(), [accounting], null));

        Assert.False(File.Exists(TestPathUtils.PathUnder(temp.Path, "shadow-proof.json")));
    }

    [Theory]
    [InlineData("grouped-duplicate")]
    [InlineData("ungrouped-duplicate")]
    [InlineData("case-varied-second-group")]
    [InlineData("outside-framework-group")]
    public async Task PackageProofRejectsInvalidPrivatePinsBeforeCreatingOutput(string defect)
    {
        using var temp = TestDirectory.Create();
        const string packageId = "ForgeTrust.AppSurface.Coverage";
        const string privateId = "ForgeTrust.AppSurface.Evidence.Coverage";
        const string version = "0.0.0-private-pin-test";
        var feed = TestPathUtils.PathUnder(temp.Path, "feed");
        var output = TestPathUtils.PathUnder(temp.Path, "proof");
        Directory.CreateDirectory(feed);
        var pin = new XElement("dependency", new XAttribute("id", privateId), new XAttribute("version", $"[{version}]"));
        var group = new XElement("group", new XAttribute("targetFramework", "net10.0"), pin);
        var dependencies = new XElement("dependencies", group);
        switch (defect)
        {
            case "grouped-duplicate":
                group.Add(new XElement(pin));
                break;
            case "ungrouped-duplicate":
                dependencies.ReplaceNodes(new XElement(pin), new XElement(pin));
                break;
            case "case-varied-second-group":
                dependencies.Add(new XElement("group", new XAttribute("targetFramework", "net9.0"),
                    new XElement("dependency", new XAttribute("id", privateId.ToLowerInvariant()), new XAttribute("version", $"[{version}]"))));
                break;
            case "outside-framework-group":
                dependencies.Add(new XElement(pin));
                break;
        }
        var metadata = new XElement("metadata", new XElement("id", packageId), new XElement("version", version),
            new XElement("repository", new XAttribute("commit", "0123456789abcdef0123456789abcdef01234567")), dependencies);
        using (var archive = ZipFile.Open(TestPathUtils.PathUnder(feed, $"{packageId}.{version}.nupkg"), ZipArchiveMode.Create))
        using (var specification = archive.CreateEntry($"{packageId}.nuspec").Open())
            new XDocument(new XElement("package", metadata)).Save(specification);

        var repository = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var result = await RunPackageProofAsync(repository, temp.Path, feed, version, output);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("coverage.private-dependency-invalid", result.StandardError, StringComparison.Ordinal);
        Assert.False(Path.Exists(output));
    }

    [Fact]
    public async Task PackageProofRejectsOversizedCandidateBeforeReadingItsZipDirectory()
    {
        using var temp = TestDirectory.Create();
        const string version = "0.0.0-private-pin-test";
        var feed = TestPathUtils.PathUnder(temp.Path, "feed");
        var output = TestPathUtils.PathUnder(temp.Path, "proof");
        Directory.CreateDirectory(feed);
        var candidate = TestPathUtils.PathUnder(feed, $"ForgeTrust.AppSurface.Coverage.{version}.nupkg");
        using (var stream = File.Create(candidate))
            stream.SetLength(512L * 1024 * 1024 + 1);

        var repository = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var result = await RunPackageProofAsync(repository, temp.Path, feed, version, output);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("coverage.candidate-archive-limit", result.StandardError, StringComparison.Ordinal);
        Assert.False(Path.Exists(output));
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("malformed")]
    [InlineData("dtd")]
    public async Task PackageProofRejectsInvalidNuspecBeforeCreatingOutput(string defect)
    {
        using var temp = TestDirectory.Create();
        const string packageId = "ForgeTrust.AppSurface.Coverage";
        const string version = "0.0.0-private-pin-test";
        var feed = TestPathUtils.PathUnder(temp.Path, "feed");
        var output = TestPathUtils.PathUnder(temp.Path, "proof");
        Directory.CreateDirectory(feed);
        var contents = defect switch
        {
            "oversized" => "<package><metadata/></package>" + new string(' ', 1024 * 1024),
            "malformed" => "<package><metadata/>",
            "dtd" => "<!DOCTYPE package><package><metadata/></package>",
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };
        using (var archive = ZipFile.Open(TestPathUtils.PathUnder(feed, $"{packageId}.{version}.nupkg"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry($"{packageId}.nuspec").Open()))
            writer.Write(contents);

        var repository = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var result = await RunPackageProofAsync(repository, temp.Path, feed, version, output);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("coverage.candidate-nuspec-invalid", result.StandardError, StringComparison.Ordinal);
        Assert.False(Path.Exists(output));
    }

    private static async Task<CoverageRunProcessResult> RunPackageProofAsync(
        string repository, string workingDirectory, string feed, string version, string output)
    {
        var (assembly, _) = FindDogfoodAssembly(repository);
        var dotnet = TestDotnetHost.ResolveExisting();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new CoverageRunProcessRequest(dotnet,
            [assembly, "--package-proof", "--feed", feed, "--version", version, "--output", output, "--dotnet", dotnet],
            workingDirectory, null, null, CoverageRunProcessLease.Detached());
        return await new CliWrapCoverageRunProcessRunner().RunAsync(request, deadline.Token);
    }

    [Fact]
    public void CollectionInputsSelectExactProjectsAndPreserveOriginalReportBytes()
    {
        using var temp = TestDirectory.Create();
        var collection = TestPathUtils.PathUnder(temp.Path, "collection");
        Directory.CreateDirectory(collection);
        const string alpha = "projects/alpha/coverage.cobertura.xml";
        const string beta = "projects/beta/coverage.cobertura.xml";
        var alphaPath = TestPathUtils.PathUnder(collection, alpha);
        var betaPath = TestPathUtils.PathUnder(collection, beta);
        Directory.CreateDirectory(Path.GetDirectoryName(alphaPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(betaPath)!);
        byte[] alphaBytes = [0, 1, 2, 255];
        byte[] betaBytes = [7, 8, 9];
        File.WriteAllBytes(alphaPath, alphaBytes);
        File.WriteAllBytes(betaPath, betaBytes);
        var timings = TestPathUtils.PathUnder(collection, "timings.json");
        File.WriteAllText(timings, $$"""{"projects":[{"project":"A.Tests","coverageFile":"{{alpha}}"},{"project":"B.Tests","coverageFile":"{{beta}}"}]}""");

        var inputs = NativeCoverageCaptureInputs.FromCollection(collection, ["A.Tests", "B.Tests"], 4096);

        Assert.Equal(timings, inputs.TimingsPath);
        Assert.Equal(2, inputs.RawCoveragePaths.Count);
        Assert.Equal(alphaPath, inputs.RawCoveragePaths["A.Tests"]);
        Assert.Equal(betaPath, inputs.RawCoveragePaths["B.Tests"]);
        Assert.Equal(alphaBytes, File.ReadAllBytes(inputs.RawCoveragePaths["A.Tests"]));
        Assert.Equal(betaBytes, File.ReadAllBytes(inputs.RawCoveragePaths["B.Tests"]));
    }

    [Theory]
    [InlineData("{\"projects\":[{\"project\":\"A.Tests\",\"coverageFile\":\"a.xml\"},{\"project\":\"A.Tests\",\"coverageFile\":\"b.xml\"}]}")]
    [InlineData("{\"projects\":[{\"project\":\"A.Tests\",\"coverageFile\":\"a.xml\"}]}")]
    [InlineData("{\"projects\":[{\"project\":\"A.Tests\",\"coverageFile\":\"a.xml\"},{\"project\":\"B.Tests\",\"coverageFile\":\"b.xml\"},{\"project\":\"Extra.Tests\",\"coverageFile\":\"extra.xml\"}]}")]
    [InlineData("{\"projects\":[{\"project\":\"A.Tests\",\"coverageFile\":\"a.xml\"},{\"project\":\"b.tests\",\"coverageFile\":\"b.xml\"}]}")]
    [InlineData("""{"projects":[{"project":"A.Tests","coverageFile":"a.xml"},{"project":"B.Tests"}]}""")]
    public void CollectionInputsRejectDuplicateMissingExtraAndCaseChangedProjects(string json)
    {
        using var temp = TestDirectory.Create();
        var collection = TestPathUtils.PathUnder(temp.Path, "collection");
        Directory.CreateDirectory(collection);
        File.WriteAllText(TestPathUtils.PathUnder(collection, "timings.json"), json);

        Assert.Throws<InvalidDataException>(() => NativeCoverageCaptureInputs.FromCollection(
            collection, ["A.Tests", "B.Tests"], 4096));
    }

    [Fact]
    public void CollectionInputsRejectTimingsExceedingTheConfiguredLimit()
    {
        using var temp = TestDirectory.Create();
        var collection = TestPathUtils.PathUnder(temp.Path, "collection");
        Directory.CreateDirectory(collection);
        File.WriteAllText(TestPathUtils.PathUnder(collection, "timings.json"), "{\"projects\":[]}");

        Assert.Throws<InvalidDataException>(() => NativeCoverageCaptureInputs.FromCollection(collection, ["A.Tests"], 2));
    }

    [Fact]
    public void CollectionInputsRejectEscapingCoveragePaths()
    {
        using var temp = TestDirectory.Create();
        var collection = TestPathUtils.PathUnder(temp.Path, "collection");
        Directory.CreateDirectory(collection);
        File.WriteAllText(TestPathUtils.PathUnder(collection, "timings.json"),
            "{\"projects\":[{\"project\":\"A.Tests\",\"coverageFile\":\"../outside.xml\"}]}");

        Assert.ThrowsAny<ArgumentException>(() => NativeCoverageCaptureInputs.FromCollection(
            collection, ["A.Tests"], 4096));
    }

    [Fact]
    public void SolutionCollectionNarrowsVerifiedTimingsWithoutChangingSelectedEntries()
    {
        using var temp = TestDirectory.Create();
        var original = SolutionTimings();
        var timings = temp.WriteFile("collection/timings.json", original);
        var collection = Path.GetDirectoryName(timings)!;
        var output = TestPathUtils.PathUnder(temp.Path, "output");
        var selectedPath = TestPathUtils.PathUnder(output, "selection/timings.json");

        var (inputs, bytes) = NativeCoverageCaptureInputs.FromSolutionCollection(collection,
            ["A.Tests", "B.Tests", "C.Tests"], ["A.Tests", "C.Tests"], "Release", 4096, output);

        Assert.Equal(selectedPath, inputs.TimingsPath);
        Assert.False(File.Exists(selectedPath));
        Assert.Equal(["A.Tests", "C.Tests"], inputs.RawCoveragePaths.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(TestPathUtils.PathUnder(collection, "C.Tests.xml"), inputs.RawCoveragePaths["C.Tests"]);
        using var before = JsonDocument.Parse(original);
        using var after = JsonDocument.Parse(bytes);
        var selected = after.RootElement.GetProperty("projects").EnumerateArray().ToArray();
        var source = before.RootElement.GetProperty("projects").EnumerateArray().ToArray();
        Assert.Equal(2, selected.Length);
        Assert.True(JsonElement.DeepEquals(source[0], selected[0]));
        Assert.True(JsonElement.DeepEquals(source[2], selected[1]));
        Assert.Equal(2, after.RootElement.GetProperty("artifacts").GetProperty("coverageFiles").GetInt32());
        var origin = after.RootElement.GetProperty("selectedFrom");
        Assert.Equal(3, origin.GetProperty("projectCount").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(timings))),
            origin.GetProperty("timingsSha256").GetString());
        Assert.Equal(original, File.ReadAllText(timings));
    }

    [Theory]
    [InlineData("unselected-failed")]
    [InlineData("missing-solution-project")]
    [InlineData("native-outside-solution")]
    [InlineData("configuration")]
    [InlineData("oversized")]
    public void SolutionCollectionRejectsIncompleteRunsBeforeNarrowing(string defect)
    {
        using var temp = TestDirectory.Create();
        var timings = temp.WriteFile("collection/timings.json", SolutionTimings(defect == "unselected-failed" ? 1 : 0));
        string[] solution = defect == "missing-solution-project"
            ? ["A.Tests", "B.Tests", "C.Tests", "D.Tests"] : ["A.Tests", "B.Tests", "C.Tests"];
        string[] native = defect == "native-outside-solution" ? ["A.Tests", "Other.Tests"] : ["A.Tests"];

        Assert.Throws<InvalidDataException>(() => NativeCoverageCaptureInputs.FromSolutionCollection(
            Path.GetDirectoryName(timings)!, solution, native, defect == "configuration" ? "Debug" : "Release",
            defect == "oversized" ? 2 : 4096, TestPathUtils.PathUnder(temp.Path, "output")));
    }

    private static string SolutionTimings(int unselectedExitCode = 0) => JsonSerializer.Serialize(new
    {
        configuration = "Release",
        coverageDriver = "collector",
        merge = new { exitCode = 0 },
        artifacts = new { coverageFiles = 3 },
        projects = new[] { "A.Tests", "B.Tests", "C.Tests" }.Select(project => new
        {
            project,
            exitCode = project == "B.Tests" ? unselectedExitCode : 0,
            executionStatus = "completed",
            coverageArtifactStatus = "produced",
            coverageFile = project + ".xml"
        })
    });

    [Theory]
    [InlineData("native", "Linux", "--collection-root", null)]
    [InlineData("native", "Windows", "--solution-collection-root", null)]
    [InlineData("native", "Darwin", "--solution-collection-root", null)]
    [InlineData("native", "Linux", "--solution-collection-root", "--collection-root")]
    [InlineData("native", "Linux", "--solution-collection-root", "--raw-index")]
    [InlineData("native", "Linux", "--solution-collection-root", "--timings")]
    [InlineData("fanin", "Linux", "--solution-collection-root", null)]
    public async Task CollectionSelectorsMustMatchThePlatformScope(string operation, string platform, string selector, string? extra)
    {
        using var temp = TestDirectory.Create();
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var (assembly, configuration) = FindDogfoodAssembly(repositoryRoot);
        var output = TestPathUtils.PathUnder(temp.Path, "result");
        var arguments = new List<string>
        {
            assembly, "--operation", operation, "--repository", TestPathUtils.PathUnder(temp.Path, "missing-source"),
            "--cli", TestPathUtils.PathUnder(temp.Path, "appsurface"), "--output", output, "--configuration", configuration,
            "--native-platform", platform, selector, TestPathUtils.PathUnder(temp.Path, "collection")
        };
        if (extra is not null) arguments.AddRange([extra, TestPathUtils.PathUnder(temp.Path, "extra")]);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new CoverageRunProcessRequest("dotnet", arguments, repositoryRoot, null, null, CoverageRunProcessLease.Detached());
        var result = await new CliWrapCoverageRunProcessRunner().RunAsync(request, deadline.Token);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("ASCOV311 Dogfood failed at options (ArgumentException).", result.StandardError);
        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void ReplayInputsRetainExplicitIndexAndTimingsPaths()
    {
        using var temp = TestDirectory.Create();
        var index = TestPathUtils.PathUnder(temp.Path, "raw-index.json");
        var timings = TestPathUtils.PathUnder(temp.Path, "timings.json");
        File.WriteAllText(index, "{\"A.Tests\":\"report.xml\"}");
        File.WriteAllText(timings, "{}");

        var inputs = NativeCoverageCaptureInputs.FromReplay(index, timings);

        Assert.Equal(timings, inputs.TimingsPath);
        Assert.Equal("report.xml", inputs.RawCoveragePaths["A.Tests"]);
    }

    [Fact]
    public void NativeProjectsMatchTheOrderedEmbeddedProjectInventory()
    {
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var projectPath = TestPathUtils.PathUnder(repositoryRoot,
            ".github", "workflows", "native-coverage-test-projects.txt");
        string[] expected =
        [
            "Aspire/ForgeTrust.AppSurface.Aspire.Tests/ForgeTrust.AppSurface.Aspire.Tests.csproj",
            "Cli/ForgeTrust.AppSurface.Cli.Tests/ForgeTrust.AppSurface.Cli.Tests.csproj",
            "Caching/ForgeTrust.AppSurface.Caching.Tests/ForgeTrust.AppSurface.Caching.Tests.csproj",
            "Web/ForgeTrust.AppSurface.Docs.Tests/ForgeTrust.AppSurface.Docs.Tests.csproj",
        ];

        Assert.Equal(expected, File.ReadAllLines(projectPath));
        Assert.Equal(expected, NativeCoverageTestInventory.ReadNativeProjects());
    }

    [Fact]
    public void LifecycleCliSelectorsAndTestGroupTraitsNameTheSameClasses()
    {
        // CI selects the lifecycle-cli lane from the selector file; the TestGroup trait names the same set for evidence
        // policies. Nothing else ties the two together, so a class added to one and not the other fails here.
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var selectorPath = TestPathUtils.PathUnder(repositoryRoot,
            ".github", "workflows", "native-coverage-test-selectors.txt");
        var selected = File.ReadAllLines(selectorPath)
            .Select(line => line.Split('\t', 2))
            .Where(entry => entry[0] == "lifecycle-cli")
            .Select(entry => entry[1]["FullyQualifiedName~".Length..])
            .Order(StringComparer.Ordinal);
        var grouped = typeof(CoverageDogfoodDiagnosticsTests).Assembly.GetTypes()
            .Where(type => type.GetCustomAttributesData().Any(attribute =>
                attribute.AttributeType.FullName == "Xunit.TraitAttribute"
                && attribute.ConstructorArguments is [{ Value: "TestGroup" }, { Value: "lifecycle-cli" }]))
            .Select(type => type.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(selected, grouped);
    }

    [Theory]
    [InlineData("native")]
    [InlineData("shared-cli")]
    [InlineData("lifecycle-cli")]
    [InlineData("lifecycle-aspire")]
    public async Task PrintTestFilterWritesTheOrderedSelectionToStandardOutput(string lane)
    {
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var selectorPath = TestPathUtils.PathUnder(repositoryRoot,
            ".github", "workflows", "native-coverage-test-selectors.txt");
        var selectors = File.ReadAllLines(selectorPath)
            .Select(line => line.Split('\t', 2))
            .Where(entry => entry[0] == lane || (lane != "lifecycle-aspire" && entry[0] == "shared-cli"))
            .Select(entry => entry[1]);

        var (assembly, _) = FindDogfoodAssembly(repositoryRoot);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new CoverageRunProcessRequest("dotnet", [assembly, "--print-test-filter", lane],
            repositoryRoot, null, null, CoverageRunProcessLease.Detached());
        var result = await new CliWrapCoverageRunProcessRunner().RunAsync(request, deadline.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.Empty(result.StandardError);
        Assert.Equal(string.Join("|", selectors), result.StandardOutput?.TrimEnd('\r', '\n'));
    }

    [Theory]
    [InlineData("2", "appsurface-visual-baseline-png-v1", "diff-policy-version",
        "Pass --contract-version 3 when using --diff-policy-id.")]
    [InlineData("3", "private-selector-value", "unsupported-diff-policy-id",
        "Use appsurface-visual-baseline-png-v1 for --diff-policy-id.")]
    [InlineData("private-version-value", null, "ArgumentException",
        "Inspect retained native command result files and correct the explicit repository policy/configuration.")]
    public async Task RunAsyncReportsSafeOptionDiagnostics(string contractVersion, string? diffPolicyId,
        string expectedReason, string expectedRecovery)
    {
        using var temp = TestDirectory.Create();
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var (dogfoodAssembly, configuration) = FindDogfoodAssembly(repositoryRoot);

        var arguments = new List<string>
        {
            dogfoodAssembly, "--operation", "fanin", "--repository", repositoryRoot,
            "--cli", Path.Join(repositoryRoot, "appsurface"), "--output", Path.Join(temp.Path, "result"),
            "--configuration", configuration, "--contract-version", contractVersion
        };
        if (diffPolicyId is not null)
            arguments.AddRange(["--diff-policy-id", diffPolicyId]);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new CoverageRunProcessRequest("dotnet", arguments, repositoryRoot, null, null, CoverageRunProcessLease.Detached());
        var result = await new CliWrapCoverageRunProcessRunner().RunAsync(request, deadline.Token);
        var error = result.StandardError;
        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"ASCOV311 Dogfood failed at options ({expectedReason}).", error);
        Assert.Contains(expectedRecovery, error);
        Assert.DoesNotContain("private-", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fanin", null)]
    [InlineData("native", "--raw-index")]
    [InlineData("native", "--timings")]
    [InlineData("native", "--collection")]
    [InlineData("native", "--native-producer")]
    public async Task CollectionRootRejectsFanInAndConflictingReplayInputs(string operation, string? conflictingOption)
    {
        using var temp = TestDirectory.Create();
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var (dogfoodAssembly, configuration) = FindDogfoodAssembly(repositoryRoot);
        var output = TestPathUtils.PathUnder(temp.Path, "result");
        var arguments = new List<string>
        {
            dogfoodAssembly, "--operation", operation, "--repository", repositoryRoot,
            "--cli", TestPathUtils.PathUnder(repositoryRoot, "appsurface"), "--output", output,
            "--configuration", configuration, "--contract-version", "2",
            "--collection-root", TestPathUtils.PathUnder(temp.Path, "collection")
        };
        if (conflictingOption is not null)
            arguments.AddRange([conflictingOption, TestPathUtils.PathUnder(temp.Path, "replay.json")]);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new CoverageRunProcessRequest("dotnet", arguments, repositoryRoot, null, null, CoverageRunProcessLease.Detached());
        var result = await new CliWrapCoverageRunProcessRunner().RunAsync(request, deadline.Token);

        Assert.Equal(1, result.ExitCode);
        Assert.False(Directory.Exists(output));
        Assert.Contains("ASCOV311 Dogfood failed at options (ArgumentException).", result.StandardError);
    }

    [Theory]
    [InlineData("native", true, "--native-platform")]
    [InlineData("native", false, "--native-platform")]
    [InlineData("native", false, "--raw-index")]
    [InlineData("native", false, "--timings")]
    [InlineData("fanin", false, "--primary")]
    [InlineData("fanin", false, "--timings")]
    [InlineData("fanin", false, "--native-inputs")]
    public async Task MissingOperationArgumentsFailBeforeReadingSourceOrCreatingOutput(string operation,
        bool useCollection, string omittedOption)
    {
        using var temp = TestDirectory.Create();
        var repositoryRoot = GitRepositoryRootResolver.FindRepositoryRoot(AppContext.BaseDirectory);
        var (assembly, configuration) = FindDogfoodAssembly(repositoryRoot);
        var output = TestPathUtils.PathUnder(temp.Path, "result");
        // A missing checkout distinguishes option rejection from a source-inventory failure.
        var arguments = new List<string>
        {
            assembly, "--operation", operation, "--repository", TestPathUtils.PathUnder(temp.Path, "missing-source"),
            "--cli", TestPathUtils.PathUnder(temp.Path, "appsurface"), "--output", output,
            "--configuration", configuration, "--run-scope", "tests", "--run-id", "missing-option", "--attempt", "1"
        };
        string[] modeOptions = operation switch
        {
            "fanin" => ["--primary", "--timings", "--native-inputs"],
            _ when useCollection => ["--native-platform", "--collection-root"],
            _ => ["--native-platform", "--raw-index", "--timings"]
        };
        foreach (var option in modeOptions.Where(option => option != omittedOption))
        {
            arguments.Add(option);
            arguments.Add(option == "--native-platform" ? "Windows" : TestPathUtils.PathUnder(temp.Path, option[2..]));
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new CoverageRunProcessRequest("dotnet", arguments, repositoryRoot, null, null, CoverageRunProcessLease.Detached());
        var result = await new CliWrapCoverageRunProcessRunner().RunAsync(request, deadline.Token);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("ASCOV311 Dogfood failed at options (ArgumentException).", result.StandardError);
        Assert.False(Directory.Exists(output));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task SourceTreeIsBoundToCapturedCommitWhenHeadMoves(int contractVersion)
    {
        using var temp = TestDirectory.Create();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runner = new CliWrapCoverageRunProcessRunner();

        async Task<string> Git(params string[] arguments)
        {
            var request = new CoverageRunProcessRequest("git", arguments, temp.Path, null, null,
                CoverageRunProcessLease.Detached());
            var result = await runner.RunAsync(request, deadline.Token);
            Assert.True(result.ExitCode == 0, result.StandardError);
            return (result.StandardOutput ?? result.Output).Trim();
        }

        await Git("init", "--quiet");
        await Git("config", "user.name", "Fixture");
        await Git("config", "user.email", "fixture@example.invalid");
        await Git("config", "commit.gpgsign", "false");
        await Git("config", "core.hooksPath", TestPathUtils.PathUnder(temp.Path, "no-hooks"));
        var file = TestPathUtils.PathUnder(temp.Path, "source.txt");
        await File.WriteAllTextAsync(file, "first\n", deadline.Token);
        await Git("add", "source.txt");
        await Git("commit", "--quiet", "-m", "first");
        var first = await Git("rev-parse", "HEAD");
        var firstTree = await Git("rev-parse", "HEAD^{tree}");
        await File.WriteAllTextAsync(file, "second\n", deadline.Token);
        await Git("add", "source.txt");
        await Git("commit", "--quiet", "-m", "second");
        var second = await Git("rev-parse", "HEAD");
        var secondTree = await Git("rev-parse", "HEAD^{tree}");
        Assert.NotEqual(firstTree, secondTree);
        await Git("update-ref", "HEAD", first);

        var stages = new List<string>();
        var identity = await CoverageDogfood.ResolveSourceIdentityAsync(contractVersion,
            async (attributeSource, arguments, stage) =>
            {
                stages.Add(stage);
                if (contractVersion == 3 && stage == "source-tree")
                    Assert.Equal(first, attributeSource);
                var result = await Git(arguments);
                if (stage == "source-commit")
                    await Git("update-ref", "HEAD", second);
                return result;
            });

        Assert.Equal(new[] { "source-commit", "source-tree" }, stages);
        Assert.Equal(second, await Git("rev-parse", "HEAD"));
        Assert.Equal(first, identity.Commit);
        Assert.Equal(firstTree, identity.Tree);
    }

    private static (string Assembly, string Configuration) FindDogfoodAssembly(string repositoryRoot)
    {
        var testOutputDirectory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var configuration = testOutputDirectory.Parent?.Name ?? throw new DirectoryNotFoundException("Could not determine the test configuration.");
        var dogfoodAssembly = TestPathUtils.PathUnder(repositoryRoot,
            $"tools/ForgeTrust.AppSurface.Coverage.Dogfood/bin/{configuration}/{testOutputDirectory.Name}/ForgeTrust.AppSurface.Coverage.Dogfood.dll");
        Assert.True(File.Exists(dogfoodAssembly), $"The Dogfood executable was not built: {dogfoodAssembly}");
        return (dogfoodAssembly, configuration);
    }
}
