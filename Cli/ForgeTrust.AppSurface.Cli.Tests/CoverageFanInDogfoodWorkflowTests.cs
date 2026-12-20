extern alias DogfoodAssembly;

using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using CoverageDogfood = DogfoodAssembly::CoverageDogfood;
using DogfoodCommand = DogfoodAssembly::CoverageDogfoodCommand;
using DogfoodProducerInventory = DogfoodAssembly::ForgeTrust.AppSurface.Coverage.NativeInventory.NativeCoverageProducerInventory;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises the versioned Dogfood adapter workflow in process through controlled child boundaries.</summary>
public sealed class CoverageFanInDogfoodWorkflowTests
{
    private static readonly string[] BaselineCaptureIds = ["primary", "linux", "windows", "darwin"];
    private static readonly string[] KeycloakCaptureIds = [.. BaselineCaptureIds, "darwin-arm64-keycloak", "linux-arm64-keycloak"];
    private static readonly string[] AggregatePreparationStages =
        ["git-version", "source-commit", "source-tree", "sdk-version", "collector-profile"];
    private static readonly string[] PatchPreparationStages =
        ["git-version", "source-commit", "source-tree", "sdk-version", "object-format", "resolve-diff-base",
            "collector-profile", "expected-patch-diff"];

    [Theory]
    [InlineData(2, "replay", "linux")]
    [InlineData(3, "replay", "linux")]
    [InlineData(3, "collection", "darwin")]
    [InlineData(3, "solution", "linux")]
    public async Task Native_capture_retains_selected_project_inventory_and_versioned_proof(
        int contractVersion, string inputKind, string producerId)
    {
        using var temp = TestDirectory.Create();
        var fixture = await WorkflowFixture.CreateAsync(temp.Path);
        var processRunner = new ControlledProcessRunner();
        var commandRunner = new ControlledCommandRunner(fixture, processRunner, "native");

        var exitCode = await CoverageDogfood.RunAsync(fixture.NativeArguments(contractVersion, inputKind),
            commandRunner.RunAsync, processRunner);

        Assert.Equal(0, exitCode);
        Assert.Equal(["capture"], commandRunner.Operations);
        AssertRequestPolicies(commandRunner, contractVersion);
        var capture = Assert.IsType<CoverageCaptureRequest>(Assert.Single(commandRunner.ParsedRequests).Request);
        Assert.Equal(producerId, capture.ProducerId);
        var producer = Assert.Single(DogfoodProducerInventory.Create(false), item => item.Id == producerId);
        Assert.Equal(producer.TestProjects.Order(StringComparer.Ordinal),
            capture.RawCoveragePaths!.Keys.Order(StringComparer.Ordinal));
        if (inputKind == "solution")
            Assert.Equal(TestPathUtils.PathUnder(fixture.Output, "selection", "timings.json"), capture.TimingsPath);

        if (contractVersion == 2)
        {
            Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Output, "shadow-proof.json")));
            return;
        }

        using var proof = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Output, "shadow-proof.json")));
        AssertV3Proof(proof.RootElement, "native", ["capture"], [.. AggregatePreparationStages, "fanin-native"]);
        AssertNativeBinding(proof.RootElement, producerId, commandRunner.ManifestSha256);
    }

    [Fact]
    public async Task V3_keycloak_native_collects_observed_coverage_and_binds_its_manifest()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64
            || RuntimeInformation.OSArchitecture != Architecture.Arm64
            || !(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()))
            return;

        using var temp = TestDirectory.Create();
        var fixture = await WorkflowFixture.CreateAsync(temp.Path, includeKeycloak: true);
        var processRunner = new ControlledProcessRunner();
        var commandRunner = new ControlledCommandRunner(fixture, processRunner, "native");
        var producerId = OperatingSystem.IsMacOS() ? "darwin-arm64-keycloak" : "linux-arm64-keycloak";

        var exitCode = await CoverageDogfood.RunAsync(fixture.NativeArguments(3, "keycloak"),
            commandRunner.RunAsync, processRunner);

        Assert.Equal(0, exitCode);
        Assert.Equal(["collect"], commandRunner.Operations);
        AssertRequestPolicies(commandRunner, 3);
        var collection = Assert.IsType<CoverageCollectRequest>(Assert.Single(commandRunner.ParsedRequests).Request);
        Assert.Equal(producerId, collection.ProducerId);
        Assert.True(collection.NoRestore);
        Assert.Equal(3, collection.CompilerSymbolAssemblies!.Count);

        using var proof = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Output, "shadow-proof.json")));
        AssertV3Proof(proof.RootElement, "native", ["collect"], [.. AggregatePreparationStages, "fanin-native"]);
        AssertNativeBinding(proof.RootElement, producerId, commandRunner.ManifestSha256);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Aggregate_fan_in_imports_all_producers_in_declared_order(int contractVersion)
    {
        using var temp = TestDirectory.Create();
        var fixture = await WorkflowFixture.CreateAsync(temp.Path);
        var processRunner = new ControlledProcessRunner();
        var commandRunner = new ControlledCommandRunner(fixture, processRunner, "fanin");

        var exitCode = await CoverageDogfood.RunAsync(fixture.FanInArguments(contractVersion),
            commandRunner.RunAsync, processRunner);

        Assert.Equal(0, exitCode);
        AssertRequestPolicies(commandRunner, contractVersion);
        AssertFanInOrder(commandRunner, BaselineCaptureIds);
        if (contractVersion == 2)
        {
            Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Output, "shadow-proof.json")));
            return;
        }

        using var proof = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Output, "shadow-proof.json")));
        AssertV3Proof(proof.RootElement, "fanin", commandRunner.Operations,
            [.. AggregatePreparationStages, .. FanInCommandStages(BaselineCaptureIds)]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task V3_patch_fan_in_binds_the_pinned_diff_and_preserves_producer_order(bool includeKeycloak)
    {
        using var temp = TestDirectory.Create();
        var fixture = await WorkflowFixture.CreateAsync(temp.Path, includeKeycloak);
        var processRunner = new ControlledProcessRunner();
        var commandRunner = new ControlledCommandRunner(fixture, processRunner, "fanin");

        var exitCode = await CoverageDogfood.RunAsync(fixture.FanInArguments(3, patch: true),
            commandRunner.RunAsync, processRunner);

        Assert.Equal(0, exitCode);
        AssertRequestPolicies(commandRunner, 3);
        var captureIds = includeKeycloak ? KeycloakCaptureIds : BaselineCaptureIds;
        AssertFanInOrder(commandRunner, captureIds);
        using var proof = JsonDocument.Parse(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(fixture.Output, "shadow-proof.json")));
        AssertV3Proof(proof.RootElement, "fanin", commandRunner.Operations,
            [.. PatchPreparationStages, .. FanInCommandStages(captureIds)]);

        var accept = Assert.IsType<CoverageAcceptRequest>(commandRunner.ParsedRequests[^2].Request);
        var diff = proof.RootElement.GetProperty("diff");
        Assert.Equal(fixture.BaseCommit, diff.GetProperty("baseCommit").GetString());
        Assert.Matches("^[a-f0-9]{64}$", accept.ExpectedPatchSha256!);
        Assert.Equal(accept.ExpectedPatchSha256, diff.GetProperty("expectedPatchSha256").GetString());
        if (includeKeycloak)
        {
            var capture = Assert.IsType<CoverageCaptureRequest>(commandRunner.ParsedRequests[0].Request);
            Assert.Equal(3, capture.CompilerSymbolAssemblies!.Count);
        }
    }

    [Fact]
    public async Task V3_fan_in_rejects_a_failed_child_result_before_writing_its_proof()
    {
        using var temp = TestDirectory.Create();
        var fixture = await WorkflowFixture.CreateAsync(temp.Path);
        var processRunner = new ControlledProcessRunner();
        var commandRunner = new ControlledCommandRunner(fixture, processRunner, "fanin")
        {
            FailedResultOperation = "accept"
        };

        var exitCode = await CoverageDogfood.RunAsync(fixture.FanInArguments(3), commandRunner.RunAsync, processRunner);

        Assert.Equal(1, exitCode);
        Assert.Equal(["capture", "capture", "capture", "capture", "compose", "accept"], commandRunner.Operations);
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Output, "shadow-proof.json")));
    }

    private static void AssertRequestPolicies(ControlledCommandRunner runner, int contractVersion)
    {
        Assert.All(runner.ParsedRequests, request =>
        {
            Assert.Equal(contractVersion, request.ContractVersion);
            CoverageFanInRequestReader.ValidateOperationRequest(request);
            CoverageFanInRequestReader.ValidateCanonicalPolicy(request);
        });
    }

    private static void AssertFanInOrder(ControlledCommandRunner runner, IReadOnlyList<string> captureIds)
    {
        string[] expectedOperations = [.. Enumerable.Repeat("capture", captureIds.Count), "compose", "accept", "verify"];
        Assert.Equal(expectedOperations, runner.Operations);
        Assert.Equal(captureIds, runner.ParsedRequests.Select(request => request.Request)
            .OfType<CoverageCaptureRequest>().Select(capture => capture.ProducerId));
    }

    private static string[] FanInCommandStages(IEnumerable<string> captureIds) =>
        [.. captureIds.Select(id => "fanin-" + id), "fanin-compose", "fanin-accept", "fanin-verify"];

    private static void AssertV3Proof(JsonElement proof, string mode, IEnumerable<string> expectedOperations,
        IReadOnlyList<string> expectedCommandStages)
    {
        Assert.Equal(mode, proof.GetProperty("operation").GetString());
        var accounting = proof.GetProperty("accounting");
        Assert.True(accounting.GetProperty("logicalOperationBudgetWithinTotalBytes").GetBoolean());
        Assert.Equal(expectedOperations, accounting.GetProperty("operations").EnumerateArray()
            .Select(item => item.GetProperty("operation").GetString()));
        Assert.Equal(expectedCommandStages, proof.GetProperty("process").GetProperty("commands").EnumerateArray()
            .Select(item => item.GetProperty("stage").GetString()));
    }

    private static void AssertNativeBinding(JsonElement proof, string producerId, string manifestSha256)
    {
        var binding = proof.GetProperty("captureBinding");
        Assert.Equal(producerId, binding.GetProperty("producerId").GetString());
        Assert.Equal(manifestSha256, binding.GetProperty("manifestSha256").GetString());
    }

    private sealed class WorkflowFixture(string tempRoot, bool includeKeycloak)
    {
        internal string Root { get; } = TestPathUtils.PathUnder(tempRoot, "repository");
        internal string Output { get; } = TestPathUtils.PathUnder(tempRoot, "output");
        internal string Cli { get; } = TestPathUtils.PathUnder(tempRoot, "installed-appsurface");
        internal string BaseCommit { get; private set; } = string.Empty;

        private string InputRoot => TestPathUtils.PathUnder(Root, "inputs");
        private string RawIndex => TestPathUtils.PathUnder(InputRoot, "raw-index.json");
        private string Timings => TestPathUtils.PathUnder(InputRoot, "timings.json");
        private string Primary => TestPathUtils.PathUnder(InputRoot, "primary.xml");
        private string NativeInputs => TestPathUtils.PathUnder(InputRoot, "native");

        internal static async Task<WorkflowFixture> CreateAsync(string tempRoot, bool includeKeycloak = false)
        {
            var fixture = new WorkflowFixture(tempRoot, includeKeycloak);
            var root = fixture.Root;
            Directory.CreateDirectory(root);
            var inventory = DogfoodProducerInventory.Create(includeKeycloak);
            var projects = inventory.SelectMany(producer => producer.TestProjects)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            foreach (var project in projects)
            {
                var path = TestPathUtils.PathUnder(root, project);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path,
                    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"coverlet.collector\" Version=\"{DogfoodProducerInventory.V3CollectorPackageVersion}\" /></ItemGroup></Project>");
            }

            var solution = new XDocument(new XElement("Solution", projects.Select(project =>
                new XElement("Project", new XAttribute("Path", project)))));
            solution.Save(TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.slnx"));

            var inputRoot = fixture.InputRoot;
            var reportRoot = TestPathUtils.PathUnder(inputRoot, "raw");
            Directory.CreateDirectory(reportRoot);
            var reports = projects.Select((_, index) => TestPathUtils.PathUnder(reportRoot, $"report-{index}.xml")).ToArray();
            foreach (var report in reports)
                await File.WriteAllTextAsync(report, "<coverage />");
            await File.WriteAllBytesAsync(fixture.RawIndex, JsonSerializer.SerializeToUtf8Bytes(projects
                .Select((project, index) => new KeyValuePair<string, string>(project, reports[index]))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)));
            await File.WriteAllTextAsync(fixture.Timings, JsonSerializer.Serialize(new
            {
                configuration = "Release",
                coverageDriver = "collector",
                merge = new { exitCode = 0 },
                artifacts = new { coverageFiles = projects.Length },
                projects = projects.Select((project, index) => new
                {
                    project,
                    exitCode = 0,
                    executionStatus = "completed",
                    coverageArtifactStatus = "produced",
                    coverageFile = Path.GetRelativePath(inputRoot, reports[index]).Replace('\\', '/')
                })
            }));
            await File.WriteAllTextAsync(fixture.Primary, "<coverage />");
            foreach (var producer in inventory)
            {
                var directory = TestPathUtils.PathUnder(fixture.NativeInputs, producer.Id);
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory, "manifest.json"), JsonSerializer.Serialize(new
                {
                    producerId = producer.Id,
                    sourceRoot = root
                }));
            }

            var marker = TestPathUtils.PathUnder(root, "Fixture.cs");
            await File.WriteAllTextAsync(marker, "public class Fixture { public int Value => 1; }\n");
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(root, ".gitignore"), "**/obj/\n**/bin/\n");
            await EvidenceGitTestRunner.RunAsync(root, "init", "--quiet");
            await EvidenceGitTestRunner.RunAsync(root, "config", "user.name", "Dogfood workflow fixture");
            await EvidenceGitTestRunner.RunAsync(root, "config", "user.email", "dogfood@example.invalid");
            await EvidenceGitTestRunner.RunAsync(root, "config", "commit.gpgsign", "false");
            await EvidenceGitTestRunner.RunAsync(root, "config", "core.hooksPath", TestPathUtils.PathUnder(root, "no-hooks"));
            await EvidenceGitTestRunner.RunAsync(root, "add", "-A");
            await EvidenceGitTestRunner.RunAsync(root, "commit", "--quiet", "-m", "fixture source");
            fixture.BaseCommit = (await EvidenceGitTestRunner.RunAsync(root, "rev-parse", "HEAD")).Trim();
            await File.WriteAllTextAsync(marker, "public class Fixture { public int Value => 2; }\n");
            await EvidenceGitTestRunner.RunAsync(root, "add", "Fixture.cs");
            await EvidenceGitTestRunner.RunAsync(root, "commit", "--quiet", "-m", "fixture change");

            return fixture;
        }

        internal string[] NativeArguments(int contractVersion, string inputKind)
        {
            var args = CommonArguments("native", contractVersion);
            args.AddRange(inputKind switch
            {
                "replay" => ["--native-platform", "Linux", "--raw-index", RawIndex, "--timings", Timings],
                "collection" => ["--native-platform", "Darwin", "--collection-root", InputRoot],
                "solution" => ["--native-platform", "Linux", "--solution-collection-root", InputRoot],
                "keycloak" => ["--native-platform", OperatingSystem.IsMacOS() ? "Darwin" : "Linux",
                    "--native-producer", OperatingSystem.IsMacOS() ? "darwin-arm64-keycloak" : "linux-arm64-keycloak",
                    "--collection", TestPathUtils.PathUnder(Output, "observed-collection")],
                _ => throw new ArgumentOutOfRangeException(nameof(inputKind), inputKind, "Unknown native input.")
            });
            return args.ToArray();
        }

        internal string[] FanInArguments(int contractVersion, bool patch = false)
        {
            var args = CommonArguments("fanin", contractVersion);
            args.AddRange(["--primary", Primary, "--timings", Timings, "--native-inputs", NativeInputs]);
            if (patch)
                args.AddRange(["--diff-base", BaseCommit, "--diff-policy-id", DogfoodProducerInventory.V3DiffPolicyId]);
            if (includeKeycloak)
                args.AddRange(["--primary-compiler-symbols", TestPathUtils.PathUnder(Root, "primary-symbols")]);
            return args.ToArray();
        }

        private List<string> CommonArguments(string mode, int contractVersion)
        {
            var args = new List<string>
            {
                "--operation", mode,
                "--repository", Root,
                "--cli", Cli,
                "--output", Output,
                "--configuration", "Release",
                "--contract-version", contractVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--run-scope", "tests",
                "--run-id", "dogfood-workflow-fixture",
                "--attempt", "1"
            };
            if (includeKeycloak)
                args.AddRange(["--include-keycloak-native", "true"]);
            return args;
        }
    }

    private sealed class ControlledProcessRunner : ICoverageRunProcessRunner
    {
        private readonly CliWrapCoverageRunProcessRunner _git = new();

        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            if (request.FileName == "git")
                return await _git.RunAsync(request, cancellationToken);
            if (request.FileName != "dotnet")
                throw new InvalidOperationException($"Unexpected child process: {request.FileName}");

            if (request.Arguments[0] == "restore")
            {
                WriteRestoredAssets(request.Arguments[1]);
                request.Lease.Complete(processExited: true);
                return new(0, string.Empty, StandardOutput: string.Empty);
            }
            if (request.Arguments[0] == "msbuild")
            {
                var project = Path.GetFullPath(request.Arguments[1]);
                var obj = TestPathUtils.PathUnder(Path.GetDirectoryName(project)!, "obj");
                var version = DogfoodProducerInventory.V3CollectorPackageVersion;
                var output = CollectorPreflightTestData.CapabilityJson("net10.0", version: version,
                    projectAssetsFile: TestPathUtils.PathUnder(obj, "project.assets.json"), projectPath: project);
                request.Lease.Complete(processExited: true);
                return new(0, output, StandardOutput: output);
            }
            throw new InvalidOperationException($"Unexpected dotnet child command: {string.Join(' ', request.Arguments)}");
        }

        private static void WriteRestoredAssets(string project)
        {
            var fullPath = Path.GetFullPath(project);
            var obj = TestPathUtils.PathUnder(Path.GetDirectoryName(fullPath)!, "obj");
            Directory.CreateDirectory(obj);
            var version = DogfoodProducerInventory.V3CollectorPackageVersion;
            var json = CollectorPreflightTestData.RestoredAssetsJson(fullPath, ("net10.0", version));
            File.WriteAllText(TestPathUtils.PathUnder(obj, "project.assets.json"), json);
        }
    }

    private sealed class ControlledCommandRunner(WorkflowFixture fixture, ControlledProcessRunner processRunner, string mode)
    {
        private readonly List<ParsedCoverageFanInRequest> _parsedRequests = [];

        internal IReadOnlyList<ParsedCoverageFanInRequest> ParsedRequests => _parsedRequests;
        internal IEnumerable<string> Operations => _parsedRequests.Select(request => request.Operation);
        internal string? FailedResultOperation { get; init; }
        internal string ManifestSha256 { get; private set; } = string.Empty;

        internal async Task<DogfoodCommand.Result> RunAsync(string workingDirectory, string executable,
            IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        {
            if (executable == "dotnet" && arguments.SequenceEqual(["--version"]))
                return await DogfoodCommand.RunAsync(workingDirectory, TestDotnetHost.ResolveExisting(), arguments, cancellationToken);
            if (executable == "git")
            {
                var request = new CoverageRunProcessRequest("git", arguments, workingDirectory, null, null,
                    CoverageRunProcessLease.Detached());
                var git = await processRunner.RunAsync(request, cancellationToken);
                return new(git.ExitCode, null, git.StandardOutput ?? git.Output, git.OutputTruncated);
            }

            Assert.Equal(fixture.Root, workingDirectory);
            Assert.Equal(fixture.Cli, executable);
            Assert.Equal(["coverage", "fan-in"], arguments.Take(2));
            var operation = arguments.Contains("--collect") ? "collect" : arguments[2];
            var requestPath = OptionValue(arguments, "--request");
            var resultPath = OptionValue(arguments, "--result");
            var parsed = CoverageFanInRequestReader.Parse(await File.ReadAllBytesAsync(requestPath, cancellationToken));
            CoverageFanInRequestReader.ValidateOperationRequest(parsed);
            CoverageFanInRequestReader.ValidateCanonicalPolicy(parsed);
            Assert.Equal(operation, parsed.Operation);
            Assert.Contains("--json", arguments);
            _parsedRequests.Add(parsed);

            if (mode == "native" && parsed.ContractVersion == 3)
            {
                var (destination, producer) = parsed.Request switch
                {
                    CoverageCaptureRequest capture => (capture.OutputDirectory, capture.ProducerId),
                    CoverageCollectRequest collect => (collect.OutputDirectory, collect.ProducerId),
                    _ => throw new InvalidOperationException("Unexpected native request.")
                };
                Directory.CreateDirectory(destination);
                var manifestPath = TestPathUtils.PathUnder(destination, "manifest.json");
                var manifest = JsonSerializer.SerializeToUtf8Bytes(new { producer });
                await File.WriteAllBytesAsync(manifestPath, manifest, cancellationToken);
                ManifestSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(manifest));
            }

            if (parsed.ContractVersion == 3)
            {
                var policy = PolicyOf(parsed.Request);
                var failed = operation == FailedResultOperation;
                var patchRequired = policy.Gate.Mode == CoverageGateMode.AggregateAndPatch;
                var terminal = new
                {
                    schemaVersion = 3,
                    operation,
                    status = failed ? "failed" : "succeeded",
                    result = new
                    {
                        outcome = "succeeded",
                        accounting = new
                        {
                            usedBytes = 0L,
                            limitBytes = policy.Limits!.TotalBytes,
                            xmlBytes = 0L,
                            jsonBytes = 0L,
                            lineRecords = 0L,
                            branchRecords = 0L,
                            stagedBytes = 0L,
                            stagedFiles = 0L
                        },
                        verified = operation is "accept" or "verify",
                        accepted = operation == "accept",
                        patchOutcome = patchRequired ? "PatchAccepted" : "PatchNotRequested",
                        patchApplicability = patchRequired && operation is ("accept" or "verify") ? ValidPatchApplicability() : null
                    }
                };
                await File.WriteAllBytesAsync(resultPath, JsonSerializer.SerializeToUtf8Bytes(terminal), cancellationToken);
            }
            return new(0, null, string.Empty, false);
        }

        private static object ValidPatchApplicability()
        {
            var metric = new
            {
                outcome = "measured",
                reason = "reported-points",
                changedLines = 1,
                measurable = 1,
                covered = 1,
                percent = 100
            };
            var metricSet = new { line = metric, branch = metric };
            return new { primary = metricSet, composed = metricSet };
        }

        private static string OptionValue(IReadOnlyList<string> arguments, string option)
        {
            var index = Array.IndexOf(arguments.ToArray(), option);
            Assert.True(index >= 0 && index + 1 < arguments.Count, $"Missing {option} argument.");
            return arguments[index + 1];
        }

        private static CoverageFanInPolicy PolicyOf(object request) => request switch
        {
            CoverageCaptureRequest value => value.Policy,
            CoverageComposeRequest value => value.Policy,
            CoverageAcceptRequest value => value.Policy,
            CoverageVerifyRequest value => value.Policy,
            CoverageCollectRequest value => value.Policy,
            _ => throw new InvalidOperationException("Unexpected typed coverage request.")
        };
    }
}
