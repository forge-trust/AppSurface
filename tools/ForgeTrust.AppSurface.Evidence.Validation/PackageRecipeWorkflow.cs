using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Runs the fixed package journeys outside EvidenceHost and publishes their claim-free receipt.</summary>
/// <remarks>
/// Use the policy-backed <see cref="RepositoryEvidenceWorkflow"/> when a changed-path claim is required. A receipt from
/// this workflow carries no EvidenceHost claim, eligibility or authority.
/// </remarks>
internal static class PackageRecipeWorkflow
{
    /// <summary>Explicit inputs for one package recipe.</summary>
    /// <param name="PackagePath">Candidate CLI archive.</param>
    /// <param name="Version">Exact candidate version.</param>
    /// <param name="SourceCommit">Trusted source commit checked against package metadata.</param>
    /// <param name="DotnetPath">Absolute path of an existing SDK host.</param>
    /// <param name="OutputDirectory">Fresh caller-owned evidence directory.</param>
    internal sealed record Request(string PackagePath, string Version, string SourceCommit, string DotnetPath, string OutputDirectory)
    {
        /// <summary>Gets the checkout containing the validation suite; null selects the current directory.</summary>
        internal string? Repository { get; init; }

        /// <summary>Gets the existing parent for owned scratch; null selects the platform temporary directory.</summary>
        internal string? ScratchParent { get; init; }

        /// <summary>Gets the selected journeys: <c>all</c>, <c>storage</c> or <c>consumer</c>.</summary>
        internal string Mode { get; init; } = "all";

        /// <summary>Gets an optional external consumer profile JSON path.</summary>
        internal string? ConsumerProfilePath { get; init; }

        /// <summary>Gets an optional trusted native fan-in request JSON path.</summary>
        internal string? FanInRequestPath { get; init; }

        /// <summary>Gets the scratch budget for each producer.</summary>
        internal long MaximumScratchBytes { get; init; } = ValidationSettings.DefaultMaximumScratchBytes;

        /// <summary>Gets the free-space floor checked before and during commands.</summary>
        internal long MinimumFreeBytes { get; init; } = ValidationSettings.DefaultMinimumFreeBytes;

        /// <summary>Rejects invalid option values without reading the package, profile or any other input file.</summary>
        /// <remarks>The workflow calls this first for every caller.</remarks>
        /// <exception cref="ValidationUsageException">An option value is invalid.</exception>
        internal void Validate()
        {
            ValidationInputs.CandidateVersion(Version);
            ValidationInputs.CandidateCommit(SourceCommit);
            DotnetHost.Resolve(DotnetPath);
            ValidationInputs.FreshOutput(OutputDirectory);
            if (Mode is not ("all" or "storage" or "consumer")) throw new ValidationUsageException("--mode must be all, storage or consumer.");
            if (MaximumScratchBytes <= 0) throw new ValidationUsageException("--maximum-scratch-bytes must be greater than zero.");
            if (MinimumFreeBytes < 0) throw new ValidationUsageException("--minimum-free-bytes must not be negative.");
        }
    }

    /// <summary>Plans and runs the selected journeys, then verifies and publishes their receipt.</summary>
    /// <param name="request">Explicit recipe inputs.</param>
    /// <param name="standardOut">Receives progress as each stage settles.</param>
    /// <param name="cancellationToken">Cancels preflight and journeys; a finalized receipt keeps its outcome.</param>
    /// <returns>0 when every journey passes, 130 for a cancelled receipt, otherwise 1.</returns>
    /// <exception cref="ValidationUsageException">An input is invalid. No output has been created.</exception>
    internal static async Task<int> RunAsync(Request request, TextWriter standardOut, CancellationToken cancellationToken)
    {
        request.Validate();
        var repository = ValidationInputs.OptionalPath(request.Repository, "--repository") ?? Directory.GetCurrentDirectory();
        var output = Path.GetFullPath(request.OutputDirectory);
        var mode = request.Mode;
        var consumer = ValidationInputs.OptionalPath(request.ConsumerProfilePath, "--consumer-profile") is { } profile
            ? JsonSerializer.Deserialize<ConsumerValidationOptions>(await File.ReadAllTextAsync(profile, cancellationToken), Program.JsonOptions)
                ?? throw new InvalidDataException("--consumer-profile must contain a JSON object.") : null;
        var settings = new ValidationSettings(repository, Path.GetFullPath(request.PackagePath), request.Version, request.SourceCommit, request.DotnetPath,
            ValidationInputs.OptionalPath(request.ScratchParent, "--scratch-parent") ?? Path.GetFullPath(Path.GetTempPath()), output,
            request.MaximumScratchBytes, request.MinimumFreeBytes, consumer);
        var declarations = new List<EvidenceProducerDeclaration>();
        var producers = new List<IEvidenceProducer>();
        if (mode is "all" or "storage")
        {
            declarations.Add(EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.PackedStorageId));
            producers.Add(new PackedStorageProducer(settings));
        }
        if (mode is "all" or "consumer")
        {
            declarations.Add(EvidenceProducerCatalog.Declaration(EvidenceProducerCatalog.InstalledConsumerId));
            producers.Add(new InstalledConsumerProducer(settings));
        }
        EvidenceCoverageFanInRequest? fanIn = null;
        if (ValidationInputs.OptionalPath(request.FanInRequestPath, "--fan-in-request") is { } fanInPath)
        {
            fanIn = JsonSerializer.Deserialize<EvidenceCoverageFanInRequest>(await File.ReadAllTextAsync(fanInPath, cancellationToken), Program.JsonOptions)
                ?? throw new InvalidDataException("--fan-in-request must contain a JSON object.");
            declarations.Add(EvidenceProducerCatalog.NativeFanInDeclaration());
            producers.Add(new FanInProducer(fanIn));
        }
        var obligations = declarations.SelectMany(producer => producer.AssertionIds.Select((assertion, index) =>
            new EvidenceObligation(producer.Id + "-" + index, "native-acceptance", "Verify the declared native acceptance contract.", [producer.Id], assertion))).ToArray();
        var selected = new EvidenceProfile("native-acceptance", EvidenceProfileScope.Targeted, [], declarations, obligations);
        var inputDigest = EvidenceDigest.Sha256(JsonSerializer.SerializeToUtf8Bytes(new
        {
            package = await ValidationProof.HashAsync(settings.PackagePath, cancellationToken),
            settings.PackageVersion,
            settings.ExpectedSourceCommit,
            settings.MaximumScratchBytes,
            settings.MinimumFreeBytes,
            consumer = settings.Consumer,
            fanIn,
        }));
        var policy = new EvidencePolicy("appsurface-native-validation-" + inputDigest, "1.0.0", selected.Id, [selected], []);
        var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath("tools/ForgeTrust.AppSurface.Evidence.Validation/Program.cs")]);
        Directory.CreateDirectory(output);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(output, "evidence-plan.json"), EvidenceCanonicalJson.Serialize(plan), cancellationToken);
        standardOut.WriteLine("Native package journeys selected: " + string.Join(", ", declarations.Select(d => d.Id)));
        var receipt = await NativeValidationExecution.ExecuteAsync(
            plan, producers, PathUtils.PathUnder(output, "artifacts"), inputDigest, cancellationToken);
        var receiptPath = PathUtils.PathUnder(output, "native-validation-receipt.json");
        await File.WriteAllBytesAsync(receiptPath, NativeValidationReceiptCodec.Serialize(receipt), CancellationToken.None);
        ValidationProof.Require(NativeValidationReceiptCodec.Verify(plan, receipt), "native validation receipt verification");
        standardOut.WriteLine($"Recipe: {receipt.RunOutcome}; cleanup: {receipt.CleanupCompleted}; receipt: {receiptPath}");
        foreach (var journey in receipt.Journeys)
            standardOut.WriteLine($"{journey.ProducerId}: {journey.Outcome} {journey.Diagnostic}");
        return receipt.RunOutcome switch { "passed" => 0, "cancelled" => EvidenceValidationCliApp.CancelledExitCode, _ => 1 };
    }

    private sealed class FanInProducer(EvidenceCoverageFanInRequest request) : IEvidenceProducer
    {
        public string Id => EvidenceProducerCatalog.NativeFanInId;

        public async ValueTask<EvidenceProducerResult> ProduceAsync(EvidenceProducerContext context, CancellationToken cancellationToken)
        {
            EvidenceCoverageFanInResult result;
            try { result = await EvidenceCoverageFanIn.VerifyAsync(request, cancellationToken); }
            catch (InvalidDataException exception)
            {
                var diagnostic = exception.Message;
                foreach (var directory in request.NativeCaptureDirectories.Append(request.PrimaryCaptureDirectory).Append(request.ComposedOutputDirectory).Append(request.RepositoryRoot))
                    diagnostic = diagnostic.Replace(directory, "<input>", StringComparison.Ordinal);
                if (diagnostic.Length > 1024) diagnostic = diagnostic[..1024];
                await context.Artifacts!.WriteAsync("result", "proof/result.json", JsonSerializer.SerializeToUtf8Bytes(new { verified = false, diagnostic }), cancellationToken);
                return new EvidenceProducerResult(Id, EvidenceProducerOutcome.Failed, [], "Native coverage fan-in verification failed: " + diagnostic);
            }
            await context.Artifacts!.WriteAsync("result", "proof/result.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                result.Verified,
                result.RetainedClassLines,
                result.RetainedMethodLines,
                result.LinesCovered,
                result.BranchesCovered,
                result.BranchesValid,
                sourceCommit = request.Commit,
                tree = request.Tree,
                sdk = request.Sdk,
            }), cancellationToken);
            return new EvidenceProducerResult(Id, EvidenceProducerOutcome.Passed, ["coverage/verified-native-fan-in@1"]);
        }
    }
}
