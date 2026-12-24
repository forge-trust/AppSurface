using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>
/// Closes one repository scoped patch coverage obligation by running the shipped <c>appsurface evidence run</c>
/// scoped producer for exactly the declared test projects and sources, then republishing its verified receipt.
/// </summary>
/// <remarks>
/// <para>
/// This adapter dogfoods the public scoped claim instead of reimplementing it. For each selected scoped producer it
/// writes a one-profile policy that preserves the source scope and gates, captures the changed lines as a patch, runs
/// <c>evidence run</c> with <c>--diff-file</c>, and admits the nested manifest only after
/// <c>evidence verify --for-gate</c> succeeds. The nested receipt bytes must match the digest the nested manifest
/// recorded before they are written to this producer's own <c>scoped-coverage-receipt</c> slot.
/// </para>
/// <para>
/// A scoped pass proves that the declared test projects passed and that changed lines under the declared sources met
/// the fixed 95/85 patch gates. It says nothing about overall coverage. The repository keeps the full
/// <c>solution-coverage</c> gate unconditional on <c>main</c> through <c>--full-coverage</c>; see the validation
/// tool README for the routing contract.
/// </para>
/// </remarks>
internal sealed class ScopedCoverageProducer : IEvidenceProducer
{
    /// <summary>Every repository scoped producer id starts with this prefix so routes stay distinguishable from fixed producers.</summary>
    internal const string IdPrefix = "scoped-";

    /// <summary>The output child that holds one working directory per scoped producer.</summary>
    internal const string OutputDirectoryName = "coverage-scoped";

    /// <summary>The fixed producer timeout: one scoped run never needs the full solution budget.</summary>
    internal const int TimeoutSeconds = 3600;

    /// <summary>
    /// The nested run's own deadline. It ends before <see cref="TimeoutSeconds"/>, which the host starts earlier, so a slow
    /// run stops with a receipt that names the reason and there is time left to capture the patch and verify the result.
    /// </summary>
    internal const int NestedTimeoutSeconds = TimeoutSeconds - 300;

    /// <summary>The fixed receipt slot bound, comfortably above the planner-derived minimum for 32 projects and sources.</summary>
    internal const long ReceiptMaximumBytes = 256 * 1024;

    private const string ReceiptRelativePath = EvidenceScopedCoverageContract.ReceiptRelativeRoot + "/" + EvidenceScopedCoverageContract.ReceiptFileName;
    private const int MaximumManifestBytes = 16 * 1024 * 1024;
    private const int MaximumCommandOutputBytes = 16 * 1024 * 1024;
    private readonly RepositoryCheckSettings _settings;
    private readonly Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> _command;

    /// <summary>Creates a scoped coverage producer for one declared id with an optional bounded command seam.</summary>
    /// <param name="id">The scoped producer id from the selected plan; it must start with <see cref="IdPrefix"/>.</param>
    /// <param name="settings">Repository root, SDK, output, diff and optional installed CLI.</param>
    /// <param name="command">Optional replacement for the bounded child-process runner.</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not a repository scoped producer id.</exception>
    public ScopedCoverageProducer(string id, RepositoryCheckSettings settings,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? command = null)
    {
        if (!IsScopedId(id)) throw new ArgumentException("Scoped coverage producer ids must start with 'scoped-'.", nameof(id));
        Id = id;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _command = command ?? new EvidenceCommandRunner().RunAsync;
    }

    /// <inheritdoc />
    public string Id { get; }

    /// <summary>Whether a declaration is a scoped coverage producer that this repository adapter accepts by shape.</summary>
    /// <param name="producer">The declaration to classify.</param>
    /// <returns>True for a <c>coverage</c> declaration with a <c>coverageScope</c> block and a <c>scoped-</c> id.</returns>
    internal static bool IsScoped(EvidenceProducerDeclaration producer) =>
        producer.Kind == EvidenceScopedCoverageContract.Kind && producer.CoverageScope is not null && IsScopedId(producer.Id);

    /// <summary>
    /// Builds the only declaration this adapter implements for a scoped id: its projects and sources are policy data,
    /// every other field is fixed so a policy cannot weaken the patch gates, the timeout or the receipt bound.
    /// </summary>
    /// <param name="id">The scoped producer id.</param>
    /// <param name="scope">The declared projects and sources; thresholds are replaced by the repository's fixed values.</param>
    /// <returns>The canonical declaration the policy must match byte for byte.</returns>
    internal static EvidenceProducerDeclaration Declaration(string id, EvidenceCoverageScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var gate = SolutionCoverageProducer.GateRequirements;
        return new EvidenceProducerDeclaration(id, EvidenceScopedCoverageContract.Kind, "1.0.0", [],
            [EvidenceScopedCoverageContract.AssertionId],
            [new(EvidenceScopedCoverageContract.ReceiptSlotLogicalName, EvidenceScopedCoverageContract.ReceiptRelativeRoot,
                EvidenceScopedCoverageContract.ReceiptMediaType, true, ReceiptMaximumBytes)],
            TimeoutSeconds)
        {
            CoverageScope = new EvidenceCoverageScope(scope.Projects, scope.Sources,
                gate.MinPatchLinePercent, gate.MinPatchBranchPercent, gate.PatchLineMode, gate.TolerancePercent),
        };
    }

    /// <summary>
    /// Runs the declared projects through the shipped scoped claim and republishes its gate-verified receipt.
    /// </summary>
    /// <remarks>
    /// Requires either a pinned local patch (<c>--diff-file</c>, local operation only) or a diff base for
    /// <c>git diff &lt;base&gt;...HEAD</c>. CI runs also require the unchanged checked-out commit before and after
    /// the nested run. Any failure returns <see cref="EvidenceProducerOutcome.Failed"/> with the stage and, when the
    /// nested run produced one, its receipt so the reason stays inspectable.
    /// </remarks>
    public async ValueTask<EvidenceProducerResult> ProduceAsync(EvidenceProducerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Producer.Id != Id || !IsScoped(context.Producer)) return Failed("Scoped coverage declaration mismatch.");
        if (context.Artifacts is null) return Invalid("Scoped coverage producer has no artifact writer.");
        var stage = "settings";
        var root = Path.GetFullPath(_settings.RepositoryRoot);
        var work = PathUtils.PathUnder(Path.GetFullPath(_settings.OutputDirectory), OutputDirectoryName, Id);
        var run = PathUtils.PathUnder(work, "run");
        var solution = RepositorySolution.PathIn(root);
        try
        {
            if (!File.Exists(solution)
                || !Path.IsPathFullyQualified(_settings.DotnetPath) || !File.Exists(_settings.DotnetPath)
                || Path.Exists(work))
                throw new InvalidOperationException("Invalid or non-fresh scoped coverage paths.");
            if (_settings.CoverageCliPath is { } cli && (!Path.IsPathFullyQualified(cli) || !File.Exists(cli)))
                throw new InvalidOperationException("The installed coverage CLI must be an existing absolute executable.");
            if (!string.IsNullOrWhiteSpace(_settings.DiffFile) && _settings.VerifyLocalSourceAsync is null)
                throw new InvalidDataException("A local patch requires in-process source verification; use the local operation.");
            if (string.IsNullOrWhiteSpace(_settings.DiffFile) && !IsRevision(_settings.DiffBase))
                throw new InvalidDataException("Scoped coverage requires a local patch or a diff base.");

            stage = "source";
            var commit = await RequireUnchangedSourceAsync(root, null, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(work);

            stage = "patch";
            var patch = PathUtils.PathUnder(work, "changed.patch");
            await File.WriteAllBytesAsync(patch, await ReadPatchAsync(root, cancellationToken).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false);
            var policy = PathUtils.PathUnder(work, "evidence.policy.json");
            await File.WriteAllBytesAsync(policy, EvidenceCanonicalJson.Serialize(NestedPolicy(context.Producer, root)), cancellationToken)
                .ConfigureAwait(false);

            stage = "evidence-run";
            await ExecuteAsync("evidence-run", ["evidence", "run", "--policy", policy, "--diff-file", patch,
                "--solution", solution, "--output", run],
                root, work, build: true, cancellationToken).ConfigureAwait(false);

            stage = "evidence-verify";
            var manifestPath = PathUtils.PathUnder(run, "evidence-manifest.json");
            await ExecuteAsync("evidence-verify", ["evidence", "verify", manifestPath, "--for-gate"],
                root, work, build: false, cancellationToken).ConfigureAwait(false);

            stage = "receipt";
            var receipt = ReadVerifiedReceipt(run, manifestPath, cancellationToken);
            await RequireUnchangedSourceAsync(root, commit, cancellationToken).ConfigureAwait(false);
            await context.Artifacts.WriteAsync(EvidenceScopedCoverageContract.ReceiptSlotLogicalName, ReceiptRelativePath,
                receipt, cancellationToken).ConfigureAwait(false);
            return new(Id, EvidenceProducerOutcome.Passed, [EvidenceScopedCoverageContract.AssertionId],
                "Scoped coverage passed for the declared projects and sources.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (EvidenceHostBootstrap.IsNonFatalException(exception))
        {
            var diagnostic = $"Scoped coverage failed during {stage} ({exception.GetType().Name}).";
            diagnostic += RepositoryCommandSettlement.IsUnconfirmedCleanup(exception) ? " cleanup_failed." : string.Empty;
            diagnostic += await PublishFailureReceiptAsync(context.Artifacts, run).ConfigureAwait(false);
            return Failed(diagnostic + $" Logs: {work}");
        }
    }

    /// <summary>
    /// Routes every changed path to the selected scope with the shorter <see cref="NestedTimeoutSeconds"/>.
    /// The nested CLI runs the matching exclusive projects alone, then uses the configured concurrency
    /// for the remaining projects. Match the repository list and the Durable PostgreSQL suite
    /// by filename, preserving scope order. Scoped coverage has no PostgreSQL resource reservation.
    /// The isolated #950 experiment runs both Config claims in Release. It starts the long, single-host
    /// Docs project ahead of the split projects, keeping their individual hosts available to fill both slots.
    /// </summary>
    /// <param name="producer">The selected scoped declaration.</param>
    /// <param name="root">Checkout containing the repository's exclusive project list.</param>
    /// <returns>A policy whose plan the shipped CLI resolves to exactly this producer and its obligation.</returns>
    internal static EvidencePolicy NestedPolicy(EvidenceProducerDeclaration producer, string root)
    {
        var scope = producer.CoverageScope!;
        if (producer.Id == "scoped-config")
        {
            // Only change execution order. All declared projects still contribute to the same receipt.
            scope = scope with
            {
                Projects = scope.Projects.OrderByDescending(project =>
                    Path.GetFileName(project) == "ForgeTrust.AppSurface.Docs.Tests.csproj").ToArray(),
            };
        }

        var projects = scope.Projects;
        var exclusive = File.ReadLines(PathUtils.PathUnder(root, RepositoryCheckSettings.ExclusiveProjectPolicyPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The scoped producer cannot reserve the solution scheduler's PostgreSQL slot.
        exclusive.Add("ForgeTrust.AppSurface.Durable.PostgreSql.Tests.csproj");
        var matches = projects.Where(project => exclusive.Contains(Path.GetFileName(project))).ToArray();
        var nested = producer with
        {
            TimeoutSeconds = NestedTimeoutSeconds,
            CoverageScope = scope,
            CoverageExecution = new(
                Configuration: producer.Id is "scoped-config" or "scoped-tests-config-tests" ? "Release" : "Debug",
                Parallelism: RepositoryCheckSettings.CoverageParallelism)
            {
                ExclusiveTestProjects = matches.Length == 0 ? null : matches,
            },
        };
        var profile = new EvidenceProfile("scoped", EvidenceProfileScope.Targeted, [], [nested],
            [new(producer.Id + "-0", "repository-change",
                "Require the declared affected test projects to pass and changed lines in the declared sources to meet the patch gates.",
                [producer.Id], EvidenceScopedCoverageContract.AssertionId)]);
        return new("appsurface-repository-" + producer.Id, "1.0.0", profile.Id, [profile],
            [new("all-changes", "**", profile.Id)]);
    }

    private async Task<byte[]> ReadPatchAsync(string root, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_settings.DiffFile))
            return ValidationProof.ReadBoundedFile(_settings.DiffFile, EvidencePlan.MaximumCapturedPatchBytes, cancellationToken).ToArray();
        // Match the repository-wide gate: changes since the merge base, with fixed a/ and b/ prefixes.
        var result = await RunAsync(new EvidenceCommandRequest("git",
            ["--no-pager", "--no-replace-objects", "diff", "--unified=0", "--no-ext-diff", "--no-textconv",
                "--src-prefix=a/", "--dst-prefix=b/", _settings.DiffBase + "...HEAD", "--"], root, TimeSpan.FromMinutes(2))
        { MaximumOutputBytes = EvidencePlan.MaximumCapturedPatchBytes, Environment = _settings.CommandEnvironment },
            cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.OutputTruncated) throw new InvalidDataException("The scoped coverage patch could not be captured.");
        return Encoding.UTF8.GetBytes(result.StandardOutput);
    }

    private async Task ExecuteAsync(string name, IReadOnlyList<string> args, string root, string work, bool build,
        CancellationToken cancellationToken)
    {
        var installed = _settings.CoverageCliPath;
        IReadOnlyList<string> arguments = installed is not null
            ? args
            : ["run", "--project", PathUtils.PathUnder(root, "Cli", "ForgeTrust.AppSurface.Cli", "ForgeTrust.AppSurface.Cli.csproj"),
                "--configuration", "Release", .. build ? Array.Empty<string>() : ["--no-build", "--no-restore"], "--", .. args];
        var result = await RunAsync(new EvidenceCommandRequest(installed ?? _settings.DotnetPath, arguments, root,
            TimeSpan.FromSeconds(TimeoutSeconds + 600))
        { MaximumOutputBytes = MaximumCommandOutputBytes, Environment = _settings.CommandEnvironment }, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(PathUtils.PathUnder(work, name + ".log"),
            result.StandardOutput + "\n" + result.StandardError, CancellationToken.None).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.OutputTruncated)
            throw new InvalidOperationException($"The scoped coverage {name} command failed or exceeded its output bound.");
    }

    /// <summary>Returns the receipt bytes only when the nested manifest passed this producer with an intact receipt digest.</summary>
    private ReadOnlyMemory<byte> ReadVerifiedReceipt(string run, string manifestPath, CancellationToken cancellationToken)
    {
        var manifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(
            ValidationProof.ReadBoundedFile(manifestPath, MaximumManifestBytes, cancellationToken).Span);
        var result = manifest.ProducerResults.SingleOrDefault(producer => producer.ProducerId == Id);
        ValidationProof.Require(manifest.ExecutionVerdict == EvidenceExecutionVerdict.Passed
            && manifest.Eligibility == EvidenceClaimEligibility.PullRequestGate
            && result is { Outcome: EvidenceProducerOutcome.Passed }
            && result.SatisfiedAssertionIds.SequenceEqual([EvidenceScopedCoverageContract.AssertionId]),
            "nested scoped coverage claim passed for this producer");
        var artifact = result.Artifacts?.SingleOrDefault(item => item.LogicalName == EvidenceScopedCoverageContract.ReceiptSlotLogicalName);
        ValidationProof.Require(artifact is not null && artifact.RelativePath == ReceiptRelativePath, "nested scoped receipt recorded");
        var bytes = ValidationProof.ReadBoundedFile(ReceiptPath(run),
            (int)ReceiptMaximumBytes, cancellationToken);
        ValidationProof.Require(bytes.Length == artifact.LengthBytes
            && Convert.ToHexStringLower(SHA256.HashData(bytes.Span)) == artifact.Sha256.ToLowerInvariant(),
            "nested scoped receipt digest");
        return bytes;
    }

    /// <summary>Republishes a failed run's receipt when it exists, so the manifest still names the scoped reason.</summary>
    private async Task<string> PublishFailureReceiptAsync(EvidenceArtifactWriter artifacts, string run)
    {
        var path = ReceiptPath(run);
        try
        {
            if (!File.Exists(path)) return string.Empty;
            var bytes = ValidationProof.ReadBoundedFile(path, (int)ReceiptMaximumBytes, CancellationToken.None);
            using var receipt = JsonDocument.Parse(bytes);
            var reason = receipt.RootElement.TryGetProperty("reason", out var value) ? value.ToString() : "unknown";
            await artifacts.WriteAsync(EvidenceScopedCoverageContract.ReceiptSlotLogicalName, ReceiptRelativePath, bytes,
                CancellationToken.None).ConfigureAwait(false);
            return $" Scoped receipt reason: {reason}.";
        }
        catch (Exception exception) when (EvidenceHostBootstrap.IsNonFatalException(exception))
        {
            return $" The scoped receipt could not be republished ({exception.GetType().Name}).";
        }
    }

    /// <summary>For a local patch, rechecks the pinned local source; in CI, requires the same clean checked-out commit.</summary>
    private async Task<string?> RequireUnchangedSourceAsync(string root, string? expected, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_settings.DiffFile))
        {
            await _settings.VerifyLocalSourceAsync!(cancellationToken).ConfigureAwait(false);
            return null;
        }

        var head = (await ReadTextAsync(root, ["rev-parse", "--verify", "HEAD^{commit}"], cancellationToken).ConfigureAwait(false)).Trim();
        var status = await ReadTextAsync(root, ["status", "--porcelain=v1", "--untracked-files=all"], cancellationToken).ConfigureAwait(false);
        if (head.Length != 40 || status.Length != 0 || (expected is not null && head != expected))
            throw new InvalidDataException("CI scoped coverage requires the unchanged checked-out commit.");
        return head;
    }

    private async Task<string> ReadTextAsync(string root, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var result = await RunAsync(new EvidenceCommandRequest("git", args, root, TimeSpan.FromSeconds(30))
        { MaximumOutputBytes = 4096, Environment = _settings.CommandEnvironment }, cancellationToken).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.OutputTruncated || !string.IsNullOrWhiteSpace(result.StandardError))
            throw new InvalidOperationException("A bounded identity command failed.");
        return result.StandardOutput;
    }

    private Task<EvidenceCommandResult> RunAsync(EvidenceCommandRequest request, CancellationToken cancellationToken) =>
        _command(request, cancellationToken);

    private string ReceiptPath(string run) => PathUtils.PathUnder(run, "artifacts", Id,
        EvidenceScopedCoverageContract.ReceiptRelativeRoot, EvidenceScopedCoverageContract.ReceiptFileName);

    private static bool IsScopedId(string? id) => id is not null && id.Length > IdPrefix.Length && id.StartsWith(IdPrefix, StringComparison.Ordinal);

    private static bool IsRevision(string? value) => !string.IsNullOrWhiteSpace(value) && !value.StartsWith('-');

    private EvidenceProducerResult Failed(string message) => new(Id, EvidenceProducerOutcome.Failed, [], message);

    private EvidenceProducerResult Invalid(string message) => new(Id, EvidenceProducerOutcome.Invalid, [], message);
}
