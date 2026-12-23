using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;

// This adapter supplies only AppSurface's checked-in policy and exact paths. All capture,
// composition, ownership, gate and verification behavior belongs to installed native commands.
return args.Length > 0 && args[0] == "--package-proof"
    ? await InstalledPackageProof.RunAsync(args[1..])
    : await CoverageDogfood.RunAsync(args);

internal static class CoverageDogfood
{
    private static readonly JsonSerializerOptions Json = CoverageDogfoodPolicyWriter.Json;

    internal static Task<int> RunAsync(string[] args)
        => RunAsync(args, CoverageDogfoodCommand.RunAsync, processRunner: null);

    /// <summary>Runs the adapter with controlled child boundaries while retaining request and result validation.</summary>
    internal static async Task<int> RunAsync(string[] args,
        Func<string, string, IReadOnlyList<string>, CancellationToken, Task<CoverageDogfoodCommand.Result>> commandRunner,
        ICoverageRunProcessRunner? processRunner)
    {
        if (args.Length == 1 && args[0] == "--help")
        {
            Console.WriteLine("Print the ordered test filter with --print-test-filter native|shared-cli|lifecycle-cli|lifecycle-aspire.");
            Console.WriteLine("Native inputs: --collection-root <coverage-run-output> (Windows|Darwin), --solution-collection-root <full-solution-coverage-run-output> (Linux), or --raw-index <project-to-original-json> --timings <json>.");
            Console.WriteLine($"AppSurface policy adapter: --operation native|fanin --repository <clean-root> --cli <installed-appsurface> --output <fresh-parent> --configuration Debug|Release [--contract-version 2|3 (default 2)] [--diff-policy-id {NativeCoverageProducerInventory.V3DiffPolicyId} (v3 only)] [--include-keycloak-native true (v3 only)] [--native-platform Linux|Windows|Darwin] [--primary <report> --timings <json> --native-inputs <directory> --diff-base <ref>] --run-scope <repository> --run-id <id> --attempt <positive-integer>");
            Console.WriteLine("Keycloak ARM64 captures require --native-producer <id> --collection <fresh-directory> and --include-keycloak-native true.");
            Console.WriteLine("Keycloak fan-in also requires --primary-compiler-symbols <same-run-directory>.");
            return 0;
        }
        var stage = "options";
        try
        {
            if (args is ["--print-test-filter", var lane])
            {
                Console.WriteLine(NativeCoverageTestInventory.ReadFilter(lane));
                return 0;
            }
            if (args.Length % 2 != 0) throw new ArgumentException();
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            var allowed = new[] { "operation", "repository", "cli", "output", "configuration", "contract-version", "diff-policy-id", "native-platform", "native-producer", "collection", "include-keycloak-native", "collection-root", "solution-collection-root", "raw-index", "primary", "primary-compiler-symbols", "timings", "native-inputs", "diff-base", "run-scope", "run-id", "attempt" }.ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i += 2)
                if (!args[i].StartsWith("--", StringComparison.Ordinal) || !allowed.Contains(args[i][2..]) || !options.TryAdd(args[i][2..], args[i + 1])) throw new ArgumentException();
            var root = Path.GetFullPath(RequireOption(options, "repository"));
            var cli = Path.GetFullPath(RequireOption(options, "cli"));
            var output = Path.GetFullPath(RequireOption(options, "output"));
            var configuration = RequireOption(options, "configuration");
            var contractVersion = options.TryGetValue("contract-version", out var versionText)
                && int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedVersion)
                ? parsedVersion : versionText is null ? 2 : throw new ArgumentException();
            if (contractVersion is not (2 or 3)) throw new ArgumentException();
            var includeKeycloak = options.TryGetValue("include-keycloak-native", out var includeValue);
            if (includeKeycloak && (includeValue != "true" || contractVersion != 3))
                throw new ArgumentException("The Keycloak native inventory requires contract version 3.");
            options.TryGetValue("diff-policy-id", out var diffPolicyId);
            if (diffPolicyId is not null)
            {
                if (contractVersion != 3)
                    return ReportFailure("options", "diff-policy-version",
                        "Pass --contract-version 3 when using --diff-policy-id.");
                if (diffPolicyId != NativeCoverageProducerInventory.V3DiffPolicyId)
                    return ReportFailure("options", "unsupported-diff-policy-id",
                        $"Use {NativeCoverageProducerInventory.V3DiffPolicyId} for --diff-policy-id.");
            }
            var producerInventory = NativeCoverageProducerInventory.Create(includeKeycloak);
            var operationArguments = ParseOperationArguments(options, includeKeycloak, producerInventory);
            if (configuration is not ("Debug" or "Release") || Directory.Exists(output) || File.Exists(output)) throw new ArgumentException();
            stage = "source-inventory";
            // Repository-specific inventory is intentionally supplied by this adapter, never inferred by the reusable API.
            var solution = EvidenceArtifactValidation.GetContainedPath(root, "ForgeTrust.AppSurface.slnx");
            var projects = CoverageSolutionTestProjects.Read(solution).Order(StringComparer.Ordinal).ToArray();
            var supplements = producerInventory.Select(producer => producer.ToSupplement()).ToArray();
            var nativeSelection = SelectNativeProducer(operationArguments, producerInventory);
            var limits = new CoverageOperationLimits(TotalRecords: NativeCoverageProducerInventory.V3MaximumAdmittedRecords);
            if (includeKeycloak)
                limits = KeycloakCoverageCompilerInputs.ApplyFileByteLimit(limits);
            stage = "native-inputs";
            var preparedNative = nativeSelection is null ? null
                : PrepareNativeInputs(nativeSelection, projects, configuration, limits, output);
            var measurements = new InvocationMeasurements();
            string gitVersion = "not-checked-v2";
            stage = "source-identity";
            if (contractVersion == 3)
            {
                gitVersion = (await RunGitAsync(root, "HEAD", ["--version"], measurements, "git-version", processRunner)).Trim();
                CoverageFanInDiffContext.RequireSupportedVersion(gitVersion);
            }
            var (commit, tree) = await ResolveSourceIdentityAsync(contractVersion, (attributeSource, arguments, commandStage) =>
                contractVersion == 3
                    ? RunGitAsync(root, attributeSource, arguments, measurements, commandStage, processRunner)
                    : Command(root, "git", arguments, commandRunner, measurements, commandStage));
            var sdk = await Command(root, "dotnet", ["--version"], commandRunner, measurements, "sdk-version");
            string? diffBase = null;
            stage = "diff-base";
            if (options.TryGetValue("diff-base", out var requestedDiffBase) && !string.IsNullOrWhiteSpace(requestedDiffBase))
            {
                diffBase = contractVersion == 3
                    ? await ResolveDiffBaseAsync(root, commit, requestedDiffBase, measurements, processRunner)
                    : requestedDiffBase;
            }
            stage = "collector-policy";
            var policy = new CoverageFanInPolicy(new(commit, tree, sdk.Trim(), configuration),
                new("github-actions", RequireOption(options, "run-scope"), RequireOption(options, "run-id"),
                    int.Parse(RequireOption(options, "attempt"), CultureInfo.InvariantCulture)),
                projects, supplements,
                diffBase is not null
                    ? new(CoverageGateMode.AggregateAndPatch, DiffBase: diffBase) : new(CoverageGateMode.AggregateOnly),
                Limits: limits)
            {
                ContractVersion = contractVersion,
                ReportProfileId = contractVersion == 3
                    ? NativeCoverageProducerInventory.SelectV3ReportProfile(includeKeycloak) : null,
                DiffPolicyId = diffPolicyId
            };
            if (contractVersion == 3)
            {
                var collectorProjects = nativeSelection?.Producer.TestProjects ?? projects;
                await ValidateCollectorVersionsAsync(root, collectorProjects.Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal).ToArray(), configuration, measurements, processRunner);
            }
            policy = CoverageDogfoodPolicyWriter.FreezeVersionedPolicy(policy, contractVersion);
            stage = "pinned-patch";
            var expectedPatchSha256 = policy.ContractVersion == 3 && policy.Gate.Mode == CoverageGateMode.AggregateAndPatch
                ? await DeriveExpectedPatchSha256Async(root, JsonSerializer.SerializeToElement(policy, Json),
                    policy.Limits!, measurements, processRunner)
                : null;
            stage = "native-inputs";
            var fanIn = operationArguments as FanInArguments;
            var nativeInputs = fanIn is null
                ? null : CoverageFanInNativeInputs.Discover(fanIn.NativeInputs, policy.Supplements.Select(x => x.Id));
            stage = "prepare-output";
            Directory.CreateDirectory(output);
            if (preparedNative is { Inputs: { } inputs, SolutionTimings: { } selectedTimings })
            {
                var timingsPath = inputs.TimingsPath;
                Directory.CreateDirectory(Path.GetDirectoryName(timingsPath)!);
                await File.WriteAllBytesAsync(timingsPath, selectedTimings);
            }
            var execution = new OperationExecution(root, cli, output, policy,
                gitVersion, measurements, expectedPatchSha256, commandRunner, value => stage = value);
            if (preparedNative is not null)
            {
                await execution.RunNativeAsync(preparedNative);
            }
            else if (fanIn is not null)
            {
                await execution.RunFanInAsync(fanIn, nativeInputs!, producerInventory.Select(producer => producer.Id));
            }
            return 0;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or InvalidDataException or JsonException
            or InvalidOperationException or FormatException or OverflowException or KeyNotFoundException or UnauthorizedAccessException
            or CoverageExecutionException or OperationCanceledException)
        {
            var (reason, recovery) = exception is CoverageFanInEvidenceException evidence
                ? (evidence.Cause, evidence.Recovery)
                : (exception.GetType().Name, "Inspect retained native command result files and correct the explicit repository policy/configuration.");
            return ReportFailure(stage, reason, recovery);
        }
    }

    /// <summary>Runs native and fan-in operations through the same request and result pipeline.</summary>
    private sealed class OperationExecution(
        string root, string cli, string output,
        CoverageFanInPolicy policy, string gitVersion,
        InvocationMeasurements measurements, string? expectedPatchSha256,
        Func<string, string, IReadOnlyList<string>, CancellationToken, Task<CoverageDogfoodCommand.Result>> commandRunner,
        Action<string> setStage)
    {
        private readonly List<OperationAccounting> accounting = [];

        private async Task InvokeAsync(object request, string suffix)
        {
            setStage("command-" + suffix);
            var requestFile = EvidenceArtifactValidation.GetContainedPath(output, suffix + "-request.json");
            var resultFile = EvidenceArtifactValidation.GetContainedPath(output, suffix + "-result.json");
            var (operation, bytes) = SerializeRequest(policy.ContractVersion, request);
            await File.WriteAllBytesAsync(requestFile, bytes);
            var cliArgs = new List<string> { "coverage", "fan-in", operation == "collect" ? "capture" : operation,
                "--request", requestFile, "--result", resultFile, "--json" };
            if (operation == "collect") cliArgs.Add("--collect");
            _ = await Command(root, cli, cliArgs.ToArray(), commandRunner, measurements, "fanin-" + suffix);
            if (policy.ContractVersion == 3)
                accounting.Add(CoverageDogfoodResultValidation.ReadV3OperationResult(
                    resultFile, operation, policy.Gate.Mode, policy.Limits!.TotalBytes));
        }

        /// <summary>Captures the selected producer and publishes its verified v3 proof.</summary>
        internal async Task RunNativeAsync(PreparedNativeInputs native)
        {
            setStage("native-arguments");
            var capture = EvidenceArtifactValidation.GetContainedPath(output, "capture");
            var producer = native.Selection.Producer;
            if (native.Selection.Arguments is KeycloakArguments keycloak)
            {
                var request = new CoverageCollectRequest(policy, root, capture,
                    Path.GetFullPath(keycloak.Collection), producer.Id, policy.Limits!.OperationSeconds, NoRestore: true)
                {
                    CompilerSymbolAssemblies = KeycloakCoverageCompilerInputs.AssemblyPaths(
                        KeycloakCoverageCompilerInputs.TestOutput(root, policy.Source.Configuration))
                };
                await InvokeAsync(request, "native");
            }
            else
            {
                var inputs = native.Selection.Arguments is ReplayArguments replay
                    ? NativeCoverageCaptureInputs.FromReplay(replay.RawIndex, replay.Timings)
                    : native.Inputs ?? throw new InvalidOperationException("Native collection inputs were not prepared.");
                var request = new CoverageCaptureRequest(policy, root, capture, producer.Id,
                    TimingsPath: inputs.TimingsPath, RawCoveragePaths: inputs.RawCoveragePaths);
                await InvokeAsync(request, "native");
            }
            setStage("native-proof");
            if (policy.ContractVersion == 3)
            {
                var manifestPath = EvidenceArtifactValidation.GetContainedPath(capture, "manifest.json");
                var captureBinding = CoverageDogfoodShadowProofWriter.ReadCaptureBinding(
                    manifestPath, producer.Id, policy.Limits!.TotalBytes);
                await CoverageDogfoodShadowProofWriter.WriteNativeShadowProofAsync(output, policy, gitVersion, measurements, accounting,
                    expectedPatchSha256, captureBinding);
            }
        }

        /// <summary>Captures, composes, accepts, and verifies the selected reports before proof publication.</summary>
        /// <param name="fanIn">Validated fan-in input paths.</param>
        /// <param name="nativeInputs">Located native captures keyed by the frozen policy's producer IDs.</param>
        /// <param name="producerIds">Import order from the declared producer inventory, independent of the policy's canonical sort.</param>
        internal async Task RunFanInAsync(FanInArguments fanIn, IReadOnlyDictionary<string, CoverageFanInNativeInput> nativeInputs,
            IEnumerable<string> producerIds)
        {
            var primary = EvidenceArtifactValidation.GetContainedPath(output, "primary");
            await InvokeAsync(new CoverageCaptureRequest(policy, root, primary, "primary", fanIn.Primary, fanIn.Timings)
            {
                CompilerSymbolAssemblies = fanIn.SymbolsDirectory is null ? null
                    : KeycloakCoverageCompilerInputs.AssemblyPaths(Path.GetFullPath(fanIn.SymbolsDirectory))
            }, "primary");
            var imported = new List<string>();
            foreach (var producerId in producerIds)
            {
                var input = nativeInputs[producerId];
                var destination = EvidenceArtifactValidation.GetContainedPath(output, "native-" + producerId);
                await InvokeAsync(new CoverageCaptureRequest(policy, root, destination, producerId,
                    ImportDirectory: input.Directory, OriginalSourceRoot: input.SourceRoot), producerId);
                imported.Add(destination);
            }
            var composed = EvidenceArtifactValidation.GetContainedPath(output, "composed");
            var accepted = EvidenceArtifactValidation.GetContainedPath(output, "accepted");
            await InvokeAsync(new CoverageComposeRequest(policy, root, primary, imported, composed), "compose");
            await InvokeAsync(new CoverageAcceptRequest(policy, root, primary, imported, composed, accepted)
            {
                ExpectedPatchSha256 = expectedPatchSha256
            }, "accept");
            await InvokeAsync(new CoverageVerifyRequest(policy, root, primary, imported, composed, accepted), "verify");
            if (policy.ContractVersion == 3)
            {
                setStage("fan-in-proof");
                await CoverageDogfoodShadowProofWriter.WriteFanInShadowProofAsync(output, policy, gitVersion, measurements, accounting,
                    expectedPatchSha256);
            }
        }
    }

    /// <summary>Resolves the selected operation and its required arguments before any file reads or output creation.</summary>
    private static OperationArguments ParseOperationArguments(IReadOnlyDictionary<string, string> options,
        bool includeKeycloak, IReadOnlyList<NativeCoverageProducer> producerInventory)
    {
        var operation = RequireOption(options, "operation");
        var hasCollectionRoot = options.ContainsKey("collection-root");
        var hasSolutionCollectionRoot = options.ContainsKey("solution-collection-root");
        var hasPrimarySymbols = options.ContainsKey("primary-compiler-symbols");
        if (hasPrimarySymbols != (includeKeycloak && operation == "fanin"))
            throw new ArgumentException("Primary compiler symbols are required only for Keycloak fan-in.");
        var hasKeycloakCollection = options.ContainsKey("collection") || options.ContainsKey("native-producer");
        if (hasKeycloakCollection && (operation != "native" || hasCollectionRoot || options.ContainsKey("raw-index")
                || hasSolutionCollectionRoot || options.ContainsKey("timings") || options.ContainsKey("primary")
                || options.ContainsKey("native-inputs")))
            throw new ArgumentException("Keycloak ARM64 captures require fresh observed collection with no external reports.");
        if (hasCollectionRoot && (operation != "native" || options.ContainsKey("raw-index") || options.ContainsKey("timings")))
            throw new ArgumentException("--collection-root is valid only for native capture and cannot be combined with explicit replay inputs.");

        if (hasSolutionCollectionRoot && (operation != "native" || hasCollectionRoot || options.ContainsKey("raw-index") || options.ContainsKey("timings")))
            throw new ArgumentException("--solution-collection-root is valid only for native capture and cannot be combined with other inputs.");

        if (operation == "fanin")
            return new FanInArguments(RequireOption(options, "primary"), RequireOption(options, "timings"),
                RequireOption(options, "native-inputs"),
                hasPrimarySymbols ? RequireOption(options, "primary-compiler-symbols") : null);

        if (operation != "native") throw new ArgumentException();
        var platform = RequireOption(options, "native-platform");
        if (platform is not ("Linux" or "Windows" or "Darwin")) throw new ArgumentException();
        if (hasKeycloakCollection)
            return new KeycloakArguments(platform, RequireOption(options, "native-producer"), RequireOption(options, "collection"));
        var producer = producerInventory.Single(candidate => !candidate.Keycloak && candidate.NativePlatform == platform);
        if (producer.ReusesSolutionCollection ? hasCollectionRoot : hasSolutionCollectionRoot)
            throw new ArgumentException("Linux uses --solution-collection-root; Windows and Darwin use --collection-root.");
        if (hasSolutionCollectionRoot)
            return new SolutionCollectionArguments(producer, RequireOption(options, "solution-collection-root"));
        return hasCollectionRoot
            ? new CollectionArguments(producer, RequireOption(options, "collection-root"))
            : new ReplayArguments(producer, RequireOption(options, "raw-index"), RequireOption(options, "timings"));
    }

    private static string RequireOption(IReadOnlyDictionary<string, string> options, string key)
        => options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException();

    private abstract record OperationArguments;
    private abstract record NativeArguments : OperationArguments;
    private abstract record BaselineNativeArguments(NativeCoverageProducer Producer) : NativeArguments;
    private sealed record KeycloakArguments(string Platform, string ProducerId, string Collection) : NativeArguments;
    private sealed record CollectionArguments(NativeCoverageProducer Producer, string Root) : BaselineNativeArguments(Producer);
    private sealed record SolutionCollectionArguments(NativeCoverageProducer Producer, string Root) : BaselineNativeArguments(Producer);
    private sealed record ReplayArguments(NativeCoverageProducer Producer, string RawIndex, string Timings) : BaselineNativeArguments(Producer);
    private sealed record FanInArguments(string Primary, string Timings, string NativeInputs, string? SymbolsDirectory) : OperationArguments;

    /// <summary>Pairs a native operation with the producer used for collector preflight and proof.</summary>
    private sealed record NativeSelection(NativeArguments Arguments, NativeCoverageProducer Producer);

    /// <summary>Holds collection inputs and any narrowed solution timings until the output is created.</summary>
    private sealed record PreparedNativeInputs(NativeSelection Selection, NativeCoverageCaptureInputs? Inputs, byte[]? SolutionTimings);

    /// <summary>Selects the producer before collection input preparation and collector preflight.</summary>
    private static NativeSelection? SelectNativeProducer(OperationArguments arguments, IReadOnlyList<NativeCoverageProducer> producers)
        => arguments switch
        {
            KeycloakArguments keycloak => new(keycloak, SelectKeycloakProducer(producers, keycloak)),
            BaselineNativeArguments baseline => new(baseline, baseline.Producer),
            _ => null
        };

    /// <summary>Prepares observed collection inputs without reading replay inputs before output creation.</summary>
    private static PreparedNativeInputs PrepareNativeInputs(NativeSelection selection, IReadOnlyList<string> projects,
        string configuration, CoverageOperationLimits limits, string output)
    {
        if (selection.Arguments is CollectionArguments collection)
            return new(selection, NativeCoverageCaptureInputs.FromCollection(collection.Root, selection.Producer.TestProjects,
                checked((int)limits.JsonBytes)), null);

        if (selection.Arguments is SolutionCollectionArguments solutionCollection)
        {
            var (inputs, timings) = NativeCoverageCaptureInputs.FromSolutionCollection(solutionCollection.Root,
                projects, selection.Producer.TestProjects, configuration, checked((int)limits.JsonBytes), output);
            return new(selection, inputs, timings);
        }

        return new(selection, null, null);
    }

    private static int ReportFailure(string stage, string reason, string recovery)
    {
        Console.Error.WriteLine($"ASCOV311 Dogfood failed at {stage} ({reason}). {recovery} Preserve partial output.");
        return 1;
    }

    /// <summary>Qualifies the source-bound collector package for every project/framework before labeling fresh reports.</summary>
    private static async Task ValidateCollectorVersionsAsync(string root, IReadOnlyList<string> projects,
        string configuration, InvocationMeasurements measurements, ICoverageRunProcessRunner? processRunner)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(300));
        await using var supervisor = new CoverageRunWatchdogSupervisor(CoverageRunWatchdogMode.Off,
            TimeSpan.Zero, TimeSpan.Zero, CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null),
            TimeProvider.System, deadline.Token);
        var resolution = new CoverageProjectResolution(null, root, projects.Select((path, index) =>
            new CoverageRunProject(path, Path.GetFullPath(path, root), "profile-" + index, false)).ToArray(), []);
        var started = Stopwatch.GetTimestamp();
        await CoverageRunDriverPreflight.ValidateAsync(CoverageRunDriver.Collector, configuration, resolution,
            processRunner ?? new CliWrapCoverageRunProcessRunner(), supervisor, deadline.Token,
            requiredCollectorVersion: NativeCoverageProducerInventory.V3CollectorPackageVersion);
        measurements.Record("collector-profile", Stopwatch.GetElapsedTime(started).TotalMilliseconds, null, 0);
        measurements.VerifiedCollectorVersion = NativeCoverageProducerInventory.V3CollectorPackageVersion;
    }

    private static async Task<string> Command(string root, string executable, IReadOnlyList<string> arguments,
        Func<string, string, IReadOnlyList<string>, CancellationToken, Task<CoverageDogfoodCommand.Result>> commandRunner,
        InvocationMeasurements measurements, string stage)
    {
        var started = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var result = await commandRunner(root, executable, arguments, deadline.Token);
        measurements.Record(stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            result.PeakWorkingSetBytes, result.ExitCode);
        return result.RequireSuccessfulOutput();
    }

    /// <summary>Resolves the tree from the captured commit even if HEAD moves between Git commands.</summary>
    /// <param name="contractVersion">The validated Dogfood contract version.</param>
    /// <param name="runGit">Runs Git with the given attribute source, arguments, and telemetry stage.</param>
    internal static async Task<(string Commit, string Tree)> ResolveSourceIdentityAsync(int contractVersion,
        Func<string, string[], string, Task<string>> runGit)
    {
        var commit = (await runGit("HEAD", contractVersion == 3
            ? ["rev-parse", "--verify", "--end-of-options", "HEAD^{commit}"]
            : ["rev-parse", "HEAD"], "source-commit")).Trim();
        var tree = (await runGit(commit, contractVersion == 3
            ? ["rev-parse", "--verify", "--end-of-options", commit + "^{tree}"]
            : ["rev-parse", commit + "^{tree}"], "source-tree")).Trim();
        return (commit, tree);
    }

    private static async Task<string> RunGitAsync(string root, string attributeSource, string[] arguments,
        InvocationMeasurements measurements, string stage, ICoverageRunProcessRunner? processRunner)
    {
        var started = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var request = new CoverageRunProcessRequest("git", CoverageFanInDiffContext.GitArgumentPrefix().Concat(arguments).ToArray(), root,
            null, null, CoverageRunProcessLease.Detached())
        {
            EnvironmentOverrides = CoverageFanInDiffContext.ChildEnvironment(attributeSource),
            StandardOutputLimitBytes = CoverageFanInDiffContext.StreamLimit,
            StrictUtf8 = true
        };
        var result = await (processRunner ?? new CliWrapCoverageRunProcessRunner()).RunAsync(request, deadline.Token).ConfigureAwait(false);
        measurements.Record(stage, Stopwatch.GetElapsedTime(started).TotalMilliseconds, null, result.ExitCode);
        if (result.OutputTruncated || result.ExitCode != 0 || !string.IsNullOrEmpty(result.StandardError))
            throw new InvalidDataException("The pinned Git identity could not be resolved under the v3 process policy.");
        return result.StandardOutput ?? result.Output;
    }

    private static async Task<string> ResolveDiffBaseAsync(string root, string commit, string requested,
        InvocationMeasurements measurements, ICoverageRunProcessRunner? processRunner)
    {
        var format = (await RunGitAsync(root, commit, ["rev-parse", "--show-object-format"], measurements, "object-format", processRunner)).Trim();
        var length = format switch { "sha1" => 40, "sha256" => 64, _ => throw new InvalidDataException("Unsupported Git object format.") };
        var resolved = (await RunGitAsync(root, commit,
            ["rev-parse", "--verify", "--end-of-options", requested + "^{commit}"], measurements, "resolve-diff-base", processRunner)).Trim();
        if (resolved.Length != length || resolved.Any(value => value is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidDataException("The requested patch base did not resolve to a full lowercase commit ID.");
        return resolved;
    }

    private static async Task<string> DeriveExpectedPatchSha256Async(string root, JsonElement policy,
        CoverageOperationLimits limits, InvocationMeasurements measurements, ICoverageRunProcessRunner? processRunner)
    {
        var budget = new CoverageFanInBudget(limits.TotalBytes);
        var expected = new CoverageFanInExpected(policy, string.Empty);
        var context = new CoverageFanInDiffContext(new CoverageFanInEngineRequest(expected, root)
        {
            IdentityRunner = processRunner
        }, budget);
        var started = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(limits.OperationSeconds));
        await context.InitializeAsync(deadline.Token).ConfigureAwait(false);
        var diff = await context.ReadAsync(deadline.Token).ConfigureAwait(false);
        measurements.ExpectedPatchBudgetBytes = limits.TotalBytes - budget.Remaining;
        measurements.Record("expected-patch-diff", Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            null, 0);
        return Convert.ToHexStringLower(SHA256.HashData(diff.Patch));
    }

    private static NativeCoverageProducer SelectKeycloakProducer(IReadOnlyList<NativeCoverageProducer> producers,
        KeycloakArguments arguments)
    {
        var producer = producers.SingleOrDefault(candidate => candidate.Keycloak
                && candidate.Id == arguments.ProducerId && candidate.NativePlatform == arguments.Platform)
            ?? throw new ArgumentException("Native producer and platform are not in the selected Keycloak coverage inventory.");
        if (DogfoodPlatform.Current != producer.NativePlatform
            || RuntimeInformation.OSArchitecture.ToString() != producer.OsArchitecture
            || RuntimeInformation.ProcessArchitecture.ToString() != producer.ProcessArchitecture)
            throw new ArgumentException("The Keycloak native producer requires an ARM64 host and ARM64 .NET process.");
        return producer;
    }

    /// <summary>Serializes the given typed fan-in request with a previously validated policy snapshot.</summary>
    /// <param name="contractVersion">The CLI request envelope version.</param>
    /// <param name="request">One of the five public fan-in request types.</param>
    /// <returns>The operation selected by the request type and its UTF-8 JSON envelope.</returns>
    /// <exception cref="InvalidDataException">The request type is unsupported.</exception>
    internal static (string Operation, byte[] Bytes) SerializeRequest(int contractVersion, object request)
    {
        var operation = request switch
        {
            CoverageCaptureRequest => "capture",
            CoverageCollectRequest => "collect",
            CoverageComposeRequest => "compose",
            CoverageAcceptRequest => "accept",
            CoverageVerifyRequest => "verify",
            _ => throw new InvalidDataException("Unsupported fan-in request type.")
        };
        return (operation, JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = contractVersion, operation, request }, Json));
    }


}
