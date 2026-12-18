using System.Text.Json;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Frozen facade-to-private-engine transport. JSON is a schema snapshot, never an execution instruction.</summary>
internal sealed record CoverageFanInExpected(JsonElement Policy, string Digest)
{
    /// <summary>Explicit report contract version; policies without the additive selector retain legacy v2.</summary>
    internal int ContractVersion => Policy.TryGetProperty("contractVersion", out var version) ? version.GetInt32() : 2;
    /// <summary>The pinned Git interpretation used for v3 patch evaluation and independent replay.</summary>
    internal string DiffPolicyId => Policy.TryGetProperty("diffPolicyId", out var id)
        ? id.GetString()! : CoverageFanInDiffContext.PolicyId;
    internal JsonElement Source => Policy.GetProperty("source");
    internal JsonElement Run => Policy.GetProperty("run");
    internal JsonElement Gate => Policy.GetProperty("gate");
    internal JsonElement Instrumentation => Policy.GetProperty("instrumentation");
    internal JsonElement Limits => Policy.GetProperty("limits");
    internal string Configuration => Source.GetProperty("configuration").GetString()!;
    internal string[] TestProjects => Policy.GetProperty("testProjects").EnumerateArray().Select(x => x.GetString()!).ToArray();
    internal JsonElement[] Supplements => Policy.GetProperty("supplements").EnumerateArray().ToArray();
    internal CoverageFanInBounds Bounds => new(Limits.GetProperty("xmlBytes").GetInt64(), Limits.GetProperty("jsonBytes").GetInt64(),
        Limits.GetProperty("totalBytes").GetInt64(), Limits.GetProperty("depth").GetInt32(), Limits.GetProperty("lineRecordsPerReport").GetInt32(),
        Limits.GetProperty("xmlElementsPerReport").GetInt32(), Limits.GetProperty("attributesPerElement").GetInt32(),
        Limits.GetProperty("tokenCharacters").GetInt32(), Limits.GetProperty("branchRecordsPerReport").GetInt32(), Limits.GetProperty("totalRecords").GetInt32());
}
/// <summary>Internal operation request, mapped only after strict public validation.</summary>
internal sealed record CoverageFanInEngineRequest(CoverageFanInExpected Expected, string RepositoryRoot,
    string? OutputDirectory = null, string ProducerId = "primary", string? CoveragePath = null,
    string? TimingsPath = null, string? RawCoveragePath = null, string? ImportDirectory = null,
    string? OriginalSourceRoot = null, bool ReplaceOwned = false, string? PrimaryCaptureDirectory = null,
    IReadOnlyList<string>? SupplementaryCaptureDirectories = null, string? ComposedOutputDirectory = null,
    string? AcceptedOutputDirectory = null, bool HistoricalReplay = false,
    string? CollectionDirectory = null, string? SolutionPath = null, int DeadlineSeconds = 0,
    int Parallelism = 1, bool NoRestore = false, bool NoBuild = false)
{
    /// <summary>Per-call identity execution seam for deadline/failure tests; public adapters leave it null.</summary>
    internal ICoverageRunProcessRunner? IdentityRunner { get; init; }
    /// <summary>Exact native project-to-original-report mapping, with complete successful timings.</summary>
    internal IReadOnlyDictionary<string, string>? RawCoveragePaths { get; init; }
    /// <summary>Frozen absolute assembly paths for bounded adjacent PE/PDB retention.</summary>
    internal IReadOnlyList<string>? CompilerSymbolAssemblies { get; init; }
    /// <summary>Optional lowercase SHA-256 that the exact patch used by acceptance must match.</summary>
    internal string? ExpectedPatchSha256 { get; init; }
    /// <summary>V3-only invocation budget, created before the first source probe and shared through all IO/process work.</summary>
    internal CoverageFanInBudget? Budget { get; init; }
    /// <summary>Isolated v3 Git substrate. Never retained by a facade or shared between invocations.</summary>
    internal CoverageFanInDiffContext? DiffContext { get; init; }
}
/// <summary>The capture form determined from the operation and its admitted selectors.</summary>
internal enum CoverageFanInCaptureForm
{
    /// <summary>A retained capture whose payload is checked during import.</summary>
    Import,
    /// <summary>A normalized solution report and its successful timings.</summary>
    Primary,
    /// <summary>Project-indexed original collector reports and their successful timings.</summary>
    IndexedNative,
    /// <summary>A single original native collector report with optional compatibility input.</summary>
    LegacyNative
}

/// <summary>Selects the import, primary, indexed native, or single-report native input form.</summary>
/// <param name="CoveragePath">The normalized report selector.</param>
/// <param name="TimingsPath">The successful timings selector.</param>
/// <param name="RawCoveragePath">The single original collector report selector.</param>
/// <param name="ImportDirectory">The retained capture selector.</param>
/// <param name="OriginalSourceRoot">The source mapping required for an import.</param>
/// <param name="HasRawCoveragePaths">Whether the indexed report selector was supplied, including an empty map.</param>
internal readonly record struct CoverageFanInCaptureSelectors(string? CoveragePath, string? TimingsPath,
    string? RawCoveragePath, string? ImportDirectory, string? OriginalSourceRoot, bool HasRawCoveragePaths)
{
    /// <summary>Resolves the capture form for the given producer, or returns null for invalid selectors.</summary>
    /// <remarks>Producer identity, report inventory contents, and file custody are checked separately.</remarks>
    internal CoverageFanInCaptureForm? ResolveFor(string producerId)
    {
        if (ImportDirectory is not null)
            return !string.IsNullOrWhiteSpace(OriginalSourceRoot) && CoveragePath is null && TimingsPath is null
                && RawCoveragePath is null && !HasRawCoveragePaths
                ? CoverageFanInCaptureForm.Import : null;

        if (OriginalSourceRoot is not null) return null;
        if (producerId == "primary")
            return !string.IsNullOrWhiteSpace(CoveragePath) && !string.IsNullOrWhiteSpace(TimingsPath)
                && RawCoveragePath is null && !HasRawCoveragePaths
                ? CoverageFanInCaptureForm.Primary : null;

        if (HasRawCoveragePaths)
            return CoveragePath is null && RawCoveragePath is null && !string.IsNullOrWhiteSpace(TimingsPath)
                ? CoverageFanInCaptureForm.IndexedNative : null;

        return !string.IsNullOrWhiteSpace(RawCoveragePath) && TimingsPath is null
            && (CoveragePath is null || !string.IsNullOrWhiteSpace(CoveragePath))
            ? CoverageFanInCaptureForm.LegacyNative : null;
    }
}

/// <summary>Private safe terminal diagnostic, without dependency exception data.</summary>
internal sealed record CoverageFanInEngineDiagnostic(string Code, string Stage, string Field, string Recovery)
{
    internal string? Cause { get; init; }
    internal IReadOnlyDictionary<string, string>? Context { get; init; }
    internal IReadOnlyList<string>? Trace { get; init; }
}
/// <summary>Immutable exact role/hash reference published by this invocation.</summary>
internal sealed record CoverageFanInEngineArtifact(string Role, string Path, long Length, string Sha256);
/// <summary>Actual invocation result; no stale-generation success reuse.</summary>
internal sealed record CoverageFanInEngineResult(string Operation, string Outcome, string OperationId, string Digest,
    bool Created, bool Committed, bool CleanupComplete, bool Imported, string? Generation,
    IReadOnlyList<CoverageFanInEngineArtifact> Artifacts, IReadOnlyList<CoverageFanInEngineDiagnostic> Diagnostics,
    bool Accepted = false, bool Verified = false, string PatchOutcome = "NotEvaluated", string? Observation = null,
    bool HistoricalReplay = false, bool PrimaryImported = false)
{
    internal JsonElement? PatchApplicability { get; init; }
    /// <summary>V3 logical invocation accounting for installed proof; null for legacy operations.</summary>
    internal CoverageFanInBudgetSnapshot? Accounting { get; init; }
}
/// <summary>An original coverage report and the compiler methods derived from its retained symbols.</summary>
/// <param name="Document">The original collector XML, before paths or observations are projected.</param>
/// <param name="SourceRoot">The source root from the same capture's manifest.</param>
/// <param name="CompilerMethods">The methods from the same capture, empty when no symbol evidence is available.</param>
internal readonly record struct CoverageFanInCompositionInput(XDocument Document, string SourceRoot,
    IReadOnlyList<CoverageAsyncMethod> CompilerMethods);

/// <summary>Validated capture identity and the exact manifest bytes held by the capture reader.</summary>
/// <param name="ProducerId">The producer ID matched against the requested inventory.</param>
/// <param name="SourceRoot">The admitted absolute source root for report path mapping.</param>
/// <param name="Observation">The admitted execution observation from the manifest.</param>
/// <param name="Bytes">The retained bytes used for manifest hashing and import publication.</param>
internal sealed record CoverageFanInCaptureManifest(string ProducerId, string SourceRoot, string Observation, byte[] Bytes);

/// <summary>Validated retained capture data consumed by composition and independent verification.</summary>
internal sealed record CoverageFanInBundle(string Directory, CoverageFanInCaptureManifest Manifest, string ManifestHash,
    XDocument Document, byte[] CoverageBytes, IReadOnlyDictionary<string, byte[]> AuxiliaryFiles)
{
    /// <summary>Methods derived from manifest-verified retained compiler symbol pairs.</summary>
    internal IReadOnlyList<CoverageAsyncMethod> CompilerMethods { get; init; } = Array.Empty<CoverageAsyncMethod>();

    /// <summary>Keeps the original report, its source root, and its compiler evidence together for composition.</summary>
    internal CoverageFanInCompositionInput CompositionInput =>
        new(Document, Manifest.SourceRoot, CompilerMethods);
}
