using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>Defines the supported wire versions for evidence plans and manifests.</summary>
internal static class EvidenceContractVersions
{
    /// <summary>The original contract, before producer reuse was supported.</summary>
    internal const string V10 = "1.0";

    /// <summary>The contract that introduced producer reuse.</summary>
    internal const string V11 = "1.1";

    /// <summary>The contract that introduced named plans and test group selection.</summary>
    internal const string V12 = "1.2";

    /// <summary>The contract that introduced structured parallelism for scoped coverage.</summary>
    internal const string V13 = "1.3";

    /// <summary>The contract that introduced protected prebuilt test projects.</summary>
    internal const string V14 = "1.4";

    /// <summary>Checks whether a wire version is recognized. Missing versions are unsupported.</summary>
    internal static bool IsSupported(string? version) => version == V10 || SupportsExtendedResults(version);

    /// <summary>Checks whether a recognized version uses the result, artifact, and reuse rules introduced in 1.1.</summary>
    internal static bool SupportsExtendedResults(string? version) => version == V11 || SupportsNamedSelection(version);

    /// <summary>Checks whether the version supports selecting a policy profile by name.</summary>
    internal static bool SupportsNamedSelection(string? version) => version is V12 or V13 or V14;

    /// <summary>Checks the policy snapshot and resolved profile for declarations that require version 1.1.</summary>
    /// <param name="policy">The policy snapshot, including unselected profiles, when present.</param>
    /// <param name="resolvedProfile">The resolved plan profile, which can combine multiple policy profiles.</param>
    /// <returns>Whether any producer declaration requires version 1.1.</returns>
    internal static bool RequiresVersion11(EvidencePolicy? policy, EvidenceProfile resolvedProfile) =>
        (policy?.Profiles ?? []).Append(resolvedProfile).Any(static profile =>
            profile.Producers.Any(static producer => producer.RequiresContractVersion11()));

    /// <summary>Determines which contract the plan's selection and full set of declarations require.</summary>
    /// <param name="policy">The policy snapshot, including unselected profiles, when present.</param>
    /// <param name="resolvedProfile">The resolved profile, which can combine multiple policy profiles.</param>
    /// <param name="requestedProfileId">The exact named selection, or null for changed paths.</param>
    /// <returns>1.4 for prebuilt tests, 1.3 for structured parallelism, 1.2 for names or groups, or null for the 1.0 and 1.1 selection rules.</returns>
    internal static string? RequiredSelectionVersion(EvidencePolicy? policy, EvidenceProfile resolvedProfile, string? requestedProfileId)
    {
        var namedOrGrouped = requestedProfileId is not null;
        var structuredCoverage = false;
        foreach (var profile in (policy?.Profiles ?? []).Append(resolvedProfile))
        {
            foreach (var producer in profile.Producers)
            {
                if (producer.DeclaresPrebuiltTests())
                {
                    return V14;
                }

                structuredCoverage |= producer.CoverageExecution?.ExclusiveTestProjects is not null;
                namedOrGrouped |= producer.Test?.Projects?.Any(static project => project?.Group is not null) == true;
            }
        }

        return structuredCoverage ? V13 : namedOrGrouped ? V12 : null;
    }
}

/// <summary>
/// Defines the scope selected by a versioned evidence policy.
/// </summary>
public enum EvidenceProfileScope
{
    /// <summary>Evidence is proportional to a selected pull-request risk profile.</summary>
    Targeted,

    /// <summary>Evidence is the policy-designated release profile.</summary>
    Release,
}

/// <summary>
/// Describes whether a resolved evidence execution satisfied its declared contract.
/// </summary>
public enum EvidenceExecutionVerdict
{
    /// <summary>The selected resources, producers, obligations, artifacts, and cleanup completed.</summary>
    Passed,

    /// <summary>Required evidence did not complete, but the contract itself remained valid.</summary>
    Incomplete,

    /// <summary>The policy, plan, artifact, producer result, or trusted input was invalid.</summary>
    Invalid,
}

/// <summary>
/// Defines the machine-readable claim that a manifest may make.
/// </summary>
public enum EvidenceClaimKind
{
    /// <summary>No downstream gate may consume the result as an evidence claim.</summary>
    None,

    /// <summary>A targeted profile closed every selected obligation.</summary>
    TargetedComplete,

    /// <summary>A release profile closed every selected obligation and met release eligibility.</summary>
    ReleaseComplete,

    /// <summary>An explicit policy rule selected no obligations or producers.</summary>
    NoEvidenceRequired,

    /// <summary>The result is informative only and cannot satisfy a gate.</summary>
    ObservationOnly,

    /// <summary>A complete local run reused one or more verified prior results; it is informational only.</summary>
    LocalReusedComplete,
}

/// <summary>
/// Defines the allowed downstream consumers of an evidence claim.
/// </summary>
public enum EvidenceClaimEligibility
{
    /// <summary>The claim cannot be consumed by a gate.</summary>
    None,

    /// <summary>The claim may satisfy a pull-request gate.</summary>
    PullRequestGate,

    /// <summary>The claim may satisfy a release gate.</summary>
    ReleaseGate,

    /// <summary>The claim is useful to people and automation but is not gate eligible.</summary>
    Informational,
}

/// <summary>
/// Describes the constrained status of the CI execution envelope bound to an evidence run.
/// </summary>
public enum EvidenceEnvelopeStatus
{
    /// <summary>The selected targeted profile did not require a trusted envelope.</summary>
    NotRequired,

    /// <summary>A registered verifier accepted structural CI inputs but no independent attestation exists.</summary>
    ValidatedNotAttested,

    /// <summary>The required trusted envelope was unavailable.</summary>
    Unavailable,

    /// <summary>The supplied envelope was rejected by the registered verifier.</summary>
    Invalid,
}

/// <summary>
/// Defines a terminal producer outcome.
/// </summary>
public enum EvidenceProducerOutcome
{
    /// <summary>The producer completed and returned validated assertions and artifacts.</summary>
    Passed,

    /// <summary>The producer observed a product or test assertion failure.</summary>
    Failed,

    /// <summary>The producer observed nondeterministic execution that cannot be promoted to success.</summary>
    Flaky,

    /// <summary>The producer exceeded its declared deadline.</summary>
    TimedOut,

    /// <summary>A required dependency or capability was unavailable.</summary>
    Unavailable,

    /// <summary>The caller or CI cancelled the producer.</summary>
    Cancelled,

    /// <summary>The producer violated a declaration, artifact, or assertion contract.</summary>
    Invalid,

    /// <summary>The producer was not selected by the resolved profile.</summary>
    SkippedNotRequired,

    /// <summary>The result was restored from a locally verified producer receipt.</summary>
    Reused,
}

/// <summary>
/// Defines the terminal readiness outcome for one declared evidence resource.
/// </summary>
public enum EvidenceResourceOutcome
{
    /// <summary>The declared resource reached the readiness condition required by its dependent producers.</summary>
    Ready,

    /// <summary>The resource was unavailable before the declared readiness deadline.</summary>
    Unavailable,

    /// <summary>The resource did not become ready before its declared deadline.</summary>
    TimedOut,

    /// <summary>The caller cancelled the EvidenceHost before the resource became ready.</summary>
    Cancelled,

    /// <summary>The readiness result violated the declared evidence contract.</summary>
    Invalid,

    /// <summary>No fresh producer required this resource to execute.</summary>
    NotRequiredForExecution,
}

/// <summary>
/// Describes a normalized changed path used for deterministic policy resolution.
/// </summary>
/// <param name="Path">A repository-relative path with forward-slash separators.</param>
/// <param name="Kind">The source-control change kind, such as added, modified, deleted, or renamed.</param>
/// <param name="PreviousPath">The previous normalized path for a rename; otherwise <see langword="null"/>.</param>
public sealed record NormalizedDiffPath(string Path, string Kind = "modified", string? PreviousPath = null);

/// <summary>
/// Declares one artifact slot that a producer is allowed to return.
/// </summary>
/// <param name="LogicalName">Stable logical artifact name.</param>
/// <param name="RelativeRoot">Normalized artifact-root-relative directory permitted for this slot.</param>
/// <param name="MediaType">Expected media type.</param>
/// <param name="Required">Whether a missing artifact invalidates the producer result.</param>
/// <param name="MaximumBytes">Maximum aggregate byte length across all files in this slot.</param>
public sealed record EvidenceArtifactSlot(string LogicalName, string RelativeRoot, string MediaType, bool Required, long MaximumBytes)
{
    /// <summary>Gets the optional maximum number of artifacts in this slot; omission preserves the one-file limit.</summary>
    /// <remarks>Valid values are 1 through 128. MaximumBytes bounds the aggregate slot bytes; the producer-wide 256 MiB limit also applies. Explicit values require contract 1.1.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaximumFiles { get; init; }

    /// <summary>Largest file count a producer may declare for a single artifact slot.</summary>
    internal const int MaximumAllowedFiles = 128;

    /// <summary>Gets the declared file count or the legacy one-file limit when it is omitted.</summary>
    internal int EffectiveMaximumFiles => MaximumFiles ?? 1;

    /// <summary>Gets whether the slot declares a nonnegative byte budget and a supported file count.</summary>
    internal bool HasValidLimits => MaximumBytes >= 0 && EffectiveMaximumFiles is >= 1 and <= MaximumAllowedFiles;
}

/// <summary>Declares the repository-relative files that completely influence a reusable producer result.</summary>
/// <param name="Include">Nonempty repository-relative include patterns.</param>
/// <param name="Exclude">Repository-relative patterns removed from the included set; use an empty list for none.</param>
/// <remarks>Use forward slashes, * within a segment, and ** as a whole segment. Planning validates grammar without filesystem access;
/// preparation rejects an empty matched file set. This declaration is the producer owner's completeness promise, not a sandbox.</remarks>
public sealed record EvidenceProducerInputs(IReadOnlyList<string> Include, IReadOnlyList<string> Exclude);

/// <summary>
/// Captures bounded metadata for one declared artifact without serializing its raw content.
/// </summary>
/// <param name="LogicalName">Declared artifact slot identifier.</param>
/// <param name="RelativePath">Normalized path beneath the evidence artifact root.</param>
/// <param name="MediaType">Declared media type.</param>
/// <param name="LengthBytes">Written artifact length.</param>
/// <param name="Sha256">Lower-case SHA-256 digest of the written bytes.</param>
public sealed record EvidenceArtifactResult(
    string LogicalName,
    string RelativePath,
    string MediaType,
    long LengthBytes,
    string Sha256);

/// <summary>
/// Binds a coverage producer's declared assertion to the existing AppSurface coverage gate thresholds.
/// </summary>
/// <param name="MinLinePercent">Minimum overall line coverage percentage.</param>
/// <param name="MinBranchPercent">Minimum overall branch coverage percentage.</param>
/// <param name="MinPatchLinePercent">Optional minimum changed-line coverage percentage.</param>
/// <param name="MinPatchBranchPercent">Optional minimum changed-branch coverage percentage.</param>
/// <param name="PatchLineMode">Changed-line calculation mode: <c>measurable</c> or <c>codecov</c>.</param>
/// <param name="TolerancePercent">Configured coverage gate tolerance percentage.</param>
public sealed record EvidenceCoverageGateRequirements(
    decimal MinLinePercent,
    decimal MinBranchPercent,
    decimal? MinPatchLinePercent = null,
    decimal? MinPatchBranchPercent = null,
    string PatchLineMode = "measurable",
    decimal TolerancePercent = 0.5m)
{
    /// <summary>Gets whether either declared patch threshold requires an exact captured diff.</summary>
    internal bool RequiresPatch => MinPatchLinePercent.HasValue || MinPatchBranchPercent.HasValue;
}

/// <summary>
/// Declares a producer selected by an evidence profile.
/// </summary>
/// <param name="Id">Stable producer identifier.</param>
/// <param name="Kind">Registered producer kind, such as <c>coverage</c> or <c>browser-e2e</c>.</param>
/// <param name="Version">Producer implementation semantic version.</param>
/// <param name="RequiredResources">Resource identifiers that must be ready before execution.</param>
/// <param name="AssertionIds">Assertion identifiers that this producer may close.</param>
/// <param name="ArtifactSlots">Closed artifact declarations for this producer.</param>
/// <param name="TimeoutSeconds">Positive producer deadline in seconds.</param>
/// <param name="CoverageGate">Explicit coverage gate requirements when this producer closes a coverage assertion.</param>
public sealed record EvidenceProducerDeclaration(
    string Id,
    string Kind,
    string Version,
    IReadOnlyList<string> RequiredResources,
    IReadOnlyList<string> AssertionIds,
    IReadOnlyList<EvidenceArtifactSlot> ArtifactSlots,
    int TimeoutSeconds,
    EvidenceCoverageGateRequirements? CoverageGate = null)
{
    /// <summary>Gets the optional built-in coverage execution envelope, defaulting to Release, no managed test results, and serial execution.</summary>
    /// <remarks>Only coverage producers interpret this value. It does not change coverage filters, gates, or source scope.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EvidenceCoverageExecutionOptions? CoverageExecution { get; init; }

    /// <summary>Gets the optional coverage artifact retention mode, managed by default or full to retain raw duplicate XML.</summary>
    /// <remarks>
    /// Only coverage producers interpret this value. Exactly <c>managed</c> and <c>full</c> are supported;
    /// neither changes collection or coverage gates. The existing positional constructor remains unchanged.
    /// See the <c>coverageArtifactRetention</c> reference in the coverage storage guide.
    /// </remarks>
    public string CoverageArtifactRetention { get; init; } = "managed";

    /// <summary>Gets the optional complete file-input declaration required for local result reuse.</summary>
    /// <remarks>Omission leaves the producer ineligible for reuse. Use only when every file affecting execution is declared;
    /// an explicit invocation opt-in is also required. See <see cref="EvidenceProducerInputs"/> for pattern constraints.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EvidenceProducerInputs? Inputs { get; init; }

    /// <summary>Gets the test projects a built-in <c>test</c> producer lists, runs, and reconciles; <see langword="null"/> for every other kind.</summary>
    /// <remarks>
    /// Preview. Only producers of kind <see cref="EvidenceTestProducerContract.Kind"/> may declare this value, and they must.
    /// It is omitted from canonical JSON when absent, so policies that do not use it keep their existing digests.
    /// Because the whole declaration is hashed, changing a project, filter, or minimum changes <c>PolicyDigest</c> and <c>PlanDigest</c>.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EvidenceTestDeclaration? Test { get; init; }

    /// <summary>Gets whether named-profile admission and runtime dispatch treat this declaration as the built-in coverage producer.</summary>
    /// <remarks>The case-insensitive comparison preserves the original kind for serialization.</remarks>
    internal bool IsCoverageProducer() => string.Equals(Kind, "coverage", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the declared test projects and source scope of a scoped patch coverage claim; <see langword="null"/> for an ordinary coverage producer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Only producers of kind <c>coverage</c> may declare this value, and a producer that declares it must not declare
    /// <see cref="CoverageGate"/>. Such a producer closes only <see cref="EvidenceScopedCoverageContract.AssertionId"/>.
    /// See <see cref="EvidenceCoverageScope"/> for what the claim proves and what it does not.
    /// </para>
    /// <para>
    /// It is omitted from canonical JSON when absent, so policies that do not use it keep their existing digests.
    /// A reader that predates this property drops it while deserializing, plans the producer as an ordinary coverage
    /// producer with no gate, and then fails closed at execution with <see cref="EvidenceProducerOutcome.Invalid"/>.
    /// The compatibility boundary is execution, not planning.
    /// </para>
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EvidenceCoverageScope? CoverageScope { get; init; }

    /// <summary>Determines whether this declaration uses a feature that requires an Evidence contract 1.1 plan.</summary>
    /// <returns>True for declared inputs, cooperative child lifetime, or an explicitly multi-file slot.</returns>
    internal bool RequiresContractVersion11() =>
        Inputs is not null || CoverageExecution is { CooperativeChildLifetime: true }
        || ArtifactSlots.Any(static slot => slot.MaximumFiles is not null);

    /// <summary>Checks for any project whose Release build must be verified before running tests.</summary>
    internal bool DeclaresPrebuiltTests() => Test?.Projects?.Any(static project => project?.Prebuilt == true) == true;

    /// <summary>Creates a read-only copy of this declaration's collections, including nested producer inputs.</summary>
    internal EvidenceProducerDeclaration SnapshotCollections() => this with
    {
        RequiredResources = Array.AsReadOnly(RequiredResources.ToArray()),
        AssertionIds = Array.AsReadOnly(AssertionIds.ToArray()),
        ArtifactSlots = Array.AsReadOnly(ArtifactSlots.ToArray()),
        Inputs = Inputs is { } inputs
            ? inputs with
            {
                Include = Array.AsReadOnly(inputs.Include.ToArray()),
                Exclude = Array.AsReadOnly(inputs.Exclude.ToArray()),
            }
            : null,
        Test = Test is { } test
            ? test with { Projects = Array.AsReadOnly(test.Projects.ToArray()) }
            : null,
        CoverageExecution = CoverageExecution is { ExclusiveTestProjects: { } exclusive } execution
            ? execution with { ExclusiveTestProjects = Array.AsReadOnly(exclusive.ToArray()) }
            : CoverageExecution,
        CoverageScope = CoverageScope is { } scope
            ? scope with
            {
                Projects = Array.AsReadOnly(scope.Projects.ToArray()),
                Sources = Array.AsReadOnly(scope.Sources.ToArray()),
            }
            : null,
    };
}

/// <summary>
/// Declares the test projects selected by a built-in <c>test</c> producer.
/// </summary>
/// <remarks>
/// Preview: this shape may change without a compatibility step until a real route has closed with it.
/// The planner requires 1 through <see cref="EvidenceTestProducerContract.MaximumProjects"/> uniquely named projects.
/// </remarks>
/// <param name="Projects">Declared test projects, attempted in declaration order.</param>
public sealed record EvidenceTestDeclaration(IReadOnlyList<EvidenceTestProject> Projects);

/// <summary>
/// Declares one test project, its optional selection (a VSTest filter or a test group), and its optional minimum
/// discovered test count.
/// </summary>
/// <remarks>
/// <para>
/// The selection is public plan data: it appears in the policy, the plan, <c>explain</c>, and rerun hints.
/// A selection that matches fewer tests than expected can still pass if it matches at least
/// <see cref="MinimumTests"/> tests (one when unset) and every selected test runs and passes. A selection that
/// matches no test always fails.
/// </para>
/// <para>
/// Set at most one of <see cref="Filter"/> and <see cref="Group"/>; the planner rejects an entry with both
/// (<c>ASEVD166</c>). Use <see cref="Group"/> for a set of tests that is named in the test code with a
/// <c>TestGroup</c> trait, and <see cref="Filter"/> for anything else, such as a name pattern that should pick up new
/// classes of a family automatically.
/// </para>
/// <para>
/// Both selections are written under the one JSON property <c>Filter</c>: a string for a filter, and the object
/// <c>{ "Group": "&lt;id&gt;" }</c> for a group. Readers that predate groups expect a string there and refuse to load
/// the policy or plan. That is deliberate: a reader that ignored the group would run every test in the project and
/// report it as the declared selection. An entry without a group keeps its existing canonical bytes.
/// </para>
/// <para>
/// Set <see cref="Prebuilt"/> to use a separately prepared Release build. The JSON <c>Path</c> then becomes
/// an object containing <c>Project</c>, <c>Build</c> and <c>Configuration</c>. A policy with any prebuilt
/// declaration requires contract 1.4, including when that declaration is unselected.
/// </para>
/// <para>
/// <see cref="EvidenceTestProjectJsonConverter"/> owns the JSON shape and leaves out properties that are
/// <see langword="null"/>. Property attributes have no effect on this type, so a new property must be read and
/// written by the converter, or it is silently left out of policies, plans and their digests.
/// </para>
/// </remarks>
/// <param name="Path">
/// Repository-relative, forward-slash project file path ending in <c>.csproj</c>, <c>.fsproj</c>, or <c>.vbproj</c>.
/// For prebuilt projects this is the <c>Project</c> member of the wire path object.
/// </param>
[JsonConverter(typeof(EvidenceTestProjectJsonConverter))]
public sealed record EvidenceTestProject(string Path)
{
    /// <summary>Gets the optional VSTest filter expression, passed to the test platform as one argument and never through a shell.</summary>
    /// <remarks>At most <see cref="EvidenceTestProducerContract.MaximumFilterLength"/> characters, with no control character or line break. Omit it to select every test.</remarks>
    public string? Filter { get; init; }

    /// <summary>Gets the optional test group ID: the tests of this project that carry the trait <c>TestGroup=&lt;id&gt;</c>.</summary>
    /// <remarks>
    /// 1 through <see cref="EvidenceTestProducerContract.MaximumGroupLength"/> characters from A-Z, a-z, 0-9,
    /// <c>.</c>, <c>_</c> and <c>-</c>. The producer runs the group as the filter
    /// <see cref="EvidenceTestProducerContract.GetGroupFilter"/> returns. Membership is decided by the traits in the
    /// test code at run time, so a class joins a group only by carrying the trait. A policy that uses a group
    /// requires Evidence contract 1.2 or later.
    /// </remarks>
    public string? Group { get; init; }

    /// <summary>Gets the optional minimum number of discovered tests; <see langword="null"/> means 1, the non-empty rule.</summary>
    public int? MinimumTests { get; init; }

    /// <summary>Gets whether the project must run from a separately prepared Release build.</summary>
    /// <remarks>
    /// When true, the wire path is a strict object containing the project path, build <c>prebuilt</c> and
    /// configuration <c>Release</c>. A selected prebuilt project requires a verified build binding before
    /// the plan can be used. Ordinary projects retain their string path and build behavior.
    /// </remarks>
    public bool Prebuilt { get; init; }
}

/// <summary>
/// Names the fixed parts of the preview built-in <c>test</c> producer contract that the planner enforces.
/// </summary>
/// <remarks>
/// A <c>test</c> producer claims selection completeness: every test its declared projects and filters selected ran and passed.
/// It never makes a coverage claim, so the planner pins its single assertion id and its single receipt slot to the values here.
/// Use the <c>coverage</c> kind instead when the evidence needed is a coverage threshold.
/// </remarks>
public static class EvidenceTestProducerContract
{
    /// <summary>The producer kind, <c>test</c>.</summary>
    public const string Kind = "test";

    /// <summary>The only assertion id a <c>test</c> producer may declare and close.</summary>
    public const string AssertionId = "appsurface/test/discovery-complete@1";

    /// <summary>The logical name of the single required receipt artifact slot.</summary>
    public const string ReceiptSlotLogicalName = "test-receipt";

    /// <summary>The required <c>relativeRoot</c> of the receipt artifact slot; the receipt is written to <c>test/test-receipt.json</c>.</summary>
    public const string ReceiptRelativeRoot = "test";

    /// <summary>The required media type of the receipt artifact slot.</summary>
    public const string ReceiptMediaType = "application/json";

    /// <summary>The largest number of projects one <c>test</c> producer may declare.</summary>
    public const int MaximumProjects = 32;

    /// <summary>The largest declared project path length, in characters.</summary>
    public const int MaximumProjectPathLength = 512;

    /// <summary>The largest declared filter length, in characters.</summary>
    public const int MaximumFilterLength = 1024;

    /// <summary>The largest declared test group ID length, in characters.</summary>
    public const int MaximumGroupLength = 64;

    /// <summary>The test trait name whose value is a test group ID, <c>TestGroup</c>.</summary>
    public const string GroupTraitName = "TestGroup";

    /// <summary>The smallest <c>timeoutSeconds</c> a <c>test</c> producer may declare, so its internal deadline keeps a usable reserve.</summary>
    public const int MinimumTimeoutSeconds = 30;

    /// <summary>Checks whether a value is a usable test group ID.</summary>
    /// <remarks>
    /// The character set is limited to characters that need no escaping in a VSTest filter, so the group ID can be
    /// placed in the filter text unchanged.
    /// </remarks>
    /// <param name="group">The candidate ID.</param>
    /// <returns>
    /// True for 1 through <see cref="MaximumGroupLength"/> characters from A-Z, a-z, 0-9, <c>.</c>, <c>_</c> and <c>-</c>.
    /// </returns>
    public static bool IsValidGroup(string? group) =>
        group is { Length: >= 1 and <= MaximumGroupLength }
        && group.All(static character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');

    /// <summary>Returns the VSTest filter that selects a test group: <c>TestGroup=&lt;id&gt;</c>.</summary>
    /// <param name="group">A group ID accepted by <see cref="IsValidGroup"/>.</param>
    /// <returns>The filter text.</returns>
    /// <exception cref="ArgumentException"><paramref name="group"/> is not a valid group ID.</exception>
    public static string GetGroupFilter(string group)
    {
        if (!IsValidGroup(group))
        {
            throw new ArgumentException("The test group ID is not valid.", nameof(group));
        }

        return GroupTraitName + "=" + group;
    }

    /// <summary>Returns the filter text the test platform receives for a declared project.</summary>
    /// <param name="project">The declared project.</param>
    /// <returns>
    /// The group filter when <see cref="EvidenceTestProject.Group"/> is set, otherwise
    /// <see cref="EvidenceTestProject.Filter"/>, which is <see langword="null"/> when every test is selected.
    /// </returns>
    /// <exception cref="ArgumentException">The project declares a group ID that is not valid.</exception>
    public static string? GetEffectiveFilter(EvidenceTestProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Group is { } group ? GetGroupFilter(group) : project.Filter;
    }

    /// <summary>
    /// Computes the smallest <c>maximumBytes</c> the receipt slot may declare for a set of projects:
    /// 4096 bytes, plus for each project 512 bytes and six bytes per character of its path, plus 256 bytes for
    /// each project that selects a group, whose receipt entry also records the group ID and a selection digest,
    /// and 1024 bytes for each prebuilt project to accommodate build identities and phase timings.
    /// </summary>
    /// <remarks>
    /// Six bytes per character is the worst case of the receipt's JSON encoding, which writes a non-ASCII or
    /// HTML-sensitive character as a <c>\uXXXX</c> escape. Sizing by raw UTF-8 would let a policy with long
    /// non-ASCII paths pass planning and then fail to write its receipt after the tests ran.
    /// </remarks>
    /// <param name="projects">Declared projects; a <see langword="null"/> path counts as empty.</param>
    /// <returns>The minimum receipt slot size in bytes.</returns>
    public static long GetMinimumReceiptBytes(IReadOnlyList<EvidenceTestProject> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        long total = 4096;
        foreach (var project in projects)
        {
            total += 512 + (6L * (project?.Path?.Length ?? 0)) + (project?.Group is null ? 0 : 256)
                + (project?.Prebuilt == true ? 1024 : 0);
        }

        return total;
    }
}

/// <summary>
/// Declares a scoped patch coverage claim: the test projects to run and the source files whose changed lines they answer for.
/// </summary>
/// <remarks>
/// <para>
/// A scoped claim proves one thing: the declared test projects ran and passed, and the changed lines under
/// <see cref="Sources"/> meet the declared patch thresholds when only those projects' coverage counts. It says nothing
/// about overall coverage and nothing about changed files outside <see cref="Sources"/>. Use it when a pull request
/// touches one package and running every test project would cost more than the evidence is worth. Keep an
/// unconditional repository-wide gate somewhere, such as on the default branch, or overall coverage can erode.
/// </para>
/// <para>
/// The claim fails closed. A declared assembly that is missing from the merged report fails the run, a line counts as
/// covered only from rows of the assembly its source entry declares, a changed file reported only under another
/// assembly fails the run, and a run in which no changed file lies under a
/// source pattern or a declared test project directory fails. The full rules are in the Evidence CLI README.
/// </para>
/// </remarks>
/// <param name="Projects">
/// 1 to <see cref="EvidenceScopedCoverageContract.MaximumProjects"/> unique repository-relative, forward-slash test
/// project paths ending in <c>.csproj</c>, <c>.fsproj</c> or <c>.vbproj</c>. Only these projects run.
/// </param>
/// <param name="Sources">
/// 1 to <see cref="EvidenceScopedCoverageContract.MaximumSources"/> source entries. A changed line is in scope when its
/// path matches an entry's pattern; it is then scored only from that entry's assembly.
/// </param>
/// <param name="MinPatchLinePercent">Optional minimum changed-line coverage percentage, 0 through 100.</param>
/// <param name="MinPatchBranchPercent">Optional minimum changed-branch coverage percentage, 0 through 100. At least one threshold is required.</param>
/// <param name="PatchLineMode">Changed-line calculation mode: <c>measurable</c> or <c>codecov</c>, as in <see cref="EvidenceCoverageGateRequirements"/>.</param>
/// <param name="TolerancePercent">Grace margin subtracted from each threshold, 0 through 100.</param>
public sealed record EvidenceCoverageScope(
    IReadOnlyList<string> Projects,
    IReadOnlyList<EvidenceCoverageScopeSource> Sources,
    decimal? MinPatchLinePercent = null,
    decimal? MinPatchBranchPercent = null,
    string PatchLineMode = "measurable",
    decimal TolerancePercent = 0.5m);

/// <summary>
/// Declares one source pattern of a scoped patch coverage claim and the assembly whose coverage rows score it.
/// </summary>
/// <remarks>
/// The assembly is declared rather than inferred from a project file, so planning needs no MSBuild evaluation and the
/// value is bound into <c>PolicyDigest</c> and <c>PlanDigest</c>. It must equal the Cobertura <c>package</c> name,
/// which is the compiled assembly name: a project that sets <c>AssemblyName</c> needs that name here.
/// </remarks>
/// <param name="Pattern">
/// Repository-relative, forward-slash pattern with <c>*</c> inside a segment and <c>**</c> as a whole segment, at
/// most <see cref="EvidenceScopedCoverageContract.MaximumPathLength"/> characters. This is the producer
/// <c>inputs</c> grammar; <c>?</c>, brackets, braces, <c>:</c> and <c>\</c> are rejected.
/// </param>
/// <param name="Assembly">
/// Assembly name as it appears in the Cobertura <c>package</c> element, at most
/// <see cref="EvidenceScopedCoverageContract.MaximumAssemblyNameLength"/> characters of letters, digits, <c>.</c>,
/// <c>_</c> and <c>-</c>.
/// </param>
public sealed record EvidenceCoverageScopeSource(string Pattern, string Assembly);

/// <summary>
/// Names the fixed parts of the scoped patch coverage claim that the planner enforces.
/// </summary>
/// <remarks>
/// A producer that declares <see cref="EvidenceProducerDeclaration.CoverageScope"/> closes only <see cref="AssertionId"/>
/// and writes one receipt to <see cref="ReceiptRelativeRoot"/>/<see cref="ReceiptFileName"/>. It never closes a
/// repository-wide coverage assertion, so an obligation that needs one cannot be satisfied by a scoped producer.
/// </remarks>
public static class EvidenceScopedCoverageContract
{
    /// <summary>The producer kind that may declare a coverage scope, <c>coverage</c>.</summary>
    public const string Kind = "coverage";

    /// <summary>The only assertion id a scoped coverage producer may declare and close.</summary>
    public const string AssertionId = "appsurface/coverage/patch-scoped@1";

    /// <summary>The logical name of the single required receipt artifact slot.</summary>
    public const string ReceiptSlotLogicalName = "scoped-coverage-receipt";

    /// <summary>The required <c>relativeRoot</c> of the receipt slot.</summary>
    public const string ReceiptRelativeRoot = "coverage-scope";

    /// <summary>The receipt file name inside <see cref="ReceiptRelativeRoot"/>.</summary>
    public const string ReceiptFileName = "scoped-coverage-receipt.json";

    /// <summary>The required media type of the receipt slot.</summary>
    public const string ReceiptMediaType = "application/json";

    /// <summary>The largest number of test projects one scoped producer may declare.</summary>
    public const int MaximumProjects = 32;

    /// <summary>The largest number of source entries one scoped producer may declare.</summary>
    public const int MaximumSources = 32;

    /// <summary>The largest declared project path or source pattern length, in characters.</summary>
    public const int MaximumPathLength = 512;

    /// <summary>The largest declared assembly name length, in characters.</summary>
    public const int MaximumAssemblyNameLength = 256;

    /// <summary>The largest number of changed file paths the receipt lists in <c>unknownFiles</c>.</summary>
    public const int MaximumUnknownFiles = 50;

    /// <summary>The largest length, in characters, of a changed file path written to the receipt; longer paths are cut and flagged.</summary>
    public const int MaximumReceiptPathLength = 512;

    /// <summary>
    /// Computes the smallest <c>maximumBytes</c> the receipt slot may declare for a scope: 8192 bytes, plus room for
    /// every <c>unknownFiles</c> entry at its longest, plus each project and source at six bytes per character.
    /// </summary>
    /// <remarks>
    /// Six bytes per character is the worst case of the receipt's JSON encoding, which writes a non-ASCII or
    /// HTML-sensitive character as a <c>\uXXXX</c> escape. A slot sized from this value can always hold the receipt,
    /// so a run never fails to write it after the tests ran.
    /// </remarks>
    /// <param name="scope">The declared scope; <see langword="null"/> lists count as empty.</param>
    /// <returns>The minimum receipt slot size in bytes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="scope"/> is <see langword="null"/>.</exception>
    public static long GetMinimumReceiptBytes(EvidenceCoverageScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        long total = 8192 + (MaximumUnknownFiles * ((6L * MaximumReceiptPathLength) + 64));
        foreach (var project in scope.Projects ?? [])
        {
            total += 64 + (6L * (project?.Length ?? 0));
        }

        foreach (var source in scope.Sources ?? [])
        {
            total += 128 + (6L * ((source?.Pattern?.Length ?? 0) + (source?.Assembly?.Length ?? 0)));
        }

        return total;
    }
}

/// <summary>
/// Declares an evidence resource required by a profile.
/// </summary>
/// <param name="Id">Stable resource identifier.</param>
/// <param name="Readiness">Declared readiness mode, such as <c>aspire_health</c> or <c>completion</c>.</param>
/// <param name="DeadlineSeconds">Positive readiness deadline in seconds.</param>
/// <param name="Requires">Resource identifiers that must be ready first.</param>
public sealed record EvidenceResourceDeclaration(
    string Id,
    string Readiness,
    int DeadlineSeconds,
    IReadOnlyList<string> Requires);

/// <summary>
/// Captures bounded terminal readiness metadata for one declared resource.
/// </summary>
/// <param name="ResourceId">Declared resource identifier.</param>
/// <param name="Outcome">Terminal readiness outcome.</param>
/// <param name="ElapsedMilliseconds">Time spent waiting for the resource.</param>
/// <param name="Diagnostic">Secret-safe readiness diagnostic.</param>
public sealed record EvidenceResourceResult(
    string ResourceId,
    EvidenceResourceOutcome Outcome,
    long ElapsedMilliseconds,
    string? Diagnostic = null);

/// <summary>
/// Defines a changed-risk requirement that must be closed before a claim is complete.
/// </summary>
/// <param name="Id">Stable obligation identifier.</param>
/// <param name="RiskClass">Consumer-defined risk class.</param>
/// <param name="Rationale">Human explanation for why the obligation was selected.</param>
/// <param name="RequiredProducerIds">Every producer that must pass for closure.</param>
/// <param name="RequiredAssertionId">The assertion that confirms closure.</param>
public sealed record EvidenceObligation(
    string Id,
    string RiskClass,
    string Rationale,
    IReadOnlyList<string> RequiredProducerIds,
    string RequiredAssertionId);

/// <summary>
/// Defines a closed profile of resources, producers, and obligations.
/// </summary>
/// <param name="Id">Stable profile identifier.</param>
/// <param name="Scope">Targeted or release evidence breadth.</param>
/// <param name="Resources">Resources required by the profile.</param>
/// <param name="Producers">Registered producers selected by the profile.</param>
/// <param name="Obligations">Risk obligations selected by the profile.</param>
public sealed record EvidenceProfile(
    string Id,
    EvidenceProfileScope Scope,
    IReadOnlyList<EvidenceResourceDeclaration> Resources,
    IReadOnlyList<EvidenceProducerDeclaration> Producers,
    IReadOnlyList<EvidenceObligation> Obligations)
{
    /// <summary>Checks whether a profile's resource, producer, and obligation declarations are all empty.</summary>
    /// <returns><see langword="true"/> when all three declaration collections are empty.</returns>
    /// <remarks>Use this shape check when interpreting a profile as no evidence. Execution and gate eligibility are checked separately.</remarks>
    internal bool IsEmpty() => Resources.Count == 0 && Producers.Count == 0 && Obligations.Count == 0;

    /// <summary>Creates a read-only copy of this profile's declarations and their nested collections.</summary>
    internal EvidenceProfile SnapshotCollections() => this with
    {
        Producers = Array.AsReadOnly(Producers.Select(static producer => producer.SnapshotCollections()).ToArray()),
        Resources = Array.AsReadOnly(Resources.Select(static resource => resource with
        {
            Requires = Array.AsReadOnly(resource.Requires.ToArray()),
        }).ToArray()),
        Obligations = Array.AsReadOnly(Obligations.Select(static obligation => obligation with
        {
            RequiredProducerIds = Array.AsReadOnly(obligation.RequiredProducerIds.ToArray()),
        }).ToArray()),
    };
}

/// <summary>
/// Defines the shared v1 limits for one EvidenceHost profile declaration.
/// </summary>
public static class EvidenceProfileLimits
{
    /// <summary>Maximum resources a v1 profile may declare.</summary>
    public const int MaximumResources = 16;

    /// <summary>Maximum producers a v1 profile may declare.</summary>
    public const int MaximumProducers = 32;

    /// <summary>Maximum obligations a v1 profile may declare.</summary>
    public const int MaximumObligations = 128;

    /// <summary>Checks the declaration counts against the shared limits before planning or execution.</summary>
    /// <param name="profile">The profile whose resources, producers, and obligations are counted.</param>
    /// <returns>Whether any count exceeds its inclusive maximum.</returns>
    internal static bool ExceedsLimits(EvidenceProfile profile)
        => profile.Resources.Count > MaximumResources
            || profile.Producers.Count > MaximumProducers
            || profile.Obligations.Count > MaximumObligations;
}

/// <summary>
/// Maps exact paths or segment globs to a single named evidence profile.
/// </summary>
/// <param name="Id">Stable rule identifier.</param>
/// <param name="Pattern">Exact repository path or segment glob.</param>
/// <param name="ProfileId">Profile selected when the rule matches.</param>
/// <param name="Precedence">Explicit tie breaker for equal-specificity patterns.</param>
public sealed record EvidencePolicyRule(string Id, string Pattern, string ProfileId, int Precedence = 0);

/// <summary>
/// Represents a versioned, checked-in evidence policy.
/// </summary>
/// <param name="Id">Stable policy identifier.</param>
/// <param name="Version">Consumer-controlled policy version.</param>
/// <param name="ConservativeProfileId">Profile selected when a changed path has no direct match.</param>
/// <param name="Profiles">Closed set of selectable profiles.</param>
/// <param name="Rules">Path-selection rules.</param>
public sealed record EvidencePolicy(
    string Id,
    string Version,
    string ConservativeProfileId,
    IReadOnlyList<EvidenceProfile> Profiles,
    IReadOnlyList<EvidencePolicyRule> Rules)
{
    /// <summary>Combines distinct profiles selected by matched paths into one closed profile.</summary>
    /// <remarks>Defaults to <see langword="false"/>, preserving the conservative fallback for multi-profile selections and omitting the property from canonical JSON.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CombineProfiles { get; init; }

    /// <summary>Checks the shared length and whitespace constraints for policy identifiers.</summary>
    internal static bool IsValidIdentifier(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 128;

    /// <summary>Creates a read-only copy of the policy's profile and rule collections.</summary>
    internal EvidencePolicy SnapshotCollections() => this with
    {
        Profiles = Array.AsReadOnly(Profiles.Select(static profile => profile.SnapshotCollections()).ToArray()),
        Rules = Array.AsReadOnly(Rules.ToArray()),
    };
}

/// <summary>Identifies the protected build record and its output inventory for prebuilt test execution.</summary>
/// <param name="RecordSha256">Lowercase SHA-256 of the canonical protected build record.</param>
/// <param name="InventorySha256">Lowercase SHA-256 of the canonical build output inventory.</param>
public sealed record EvidenceTestBuildBinding(string RecordSha256, string InventorySha256)
{
    /// <summary>Checks that both digests use the canonical lowercase SHA-256 representation.</summary>
    internal bool IsValid() => IsSha256(RecordSha256) && IsSha256(InventorySha256);

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
}

/// <summary>
/// Captures the immutable result of policy resolution before resource or producer execution.
/// </summary>
/// <param name="ContractVersion">Evidence contract version.</param>
/// <param name="PolicyId">Resolved policy identifier.</param>
/// <param name="PolicyDigest">SHA-256 digest of canonical policy bytes.</param>
/// <param name="DiffDigest">SHA-256 digest of canonical normalized diff bytes.</param>
/// <param name="Profile">Selected closed profile.</param>
/// <param name="ChangedPaths">Normalized paths used during selection.</param>
/// <param name="MatchedRuleIds">Rules that explain selection.</param>
/// <param name="PlanDigest">SHA-256 digest of canonical plan bytes excluding this digest field.</param>
/// <param name="PolicySnapshot">Canonical checked-in policy snapshot used for resolution and later verification.</param>
public sealed record EvidencePlan(
    string ContractVersion,
    string PolicyId,
    string PolicyDigest,
    string DiffDigest,
    EvidenceProfile Profile,
    IReadOnlyList<NormalizedDiffPath> ChangedPaths,
    IReadOnlyList<string> MatchedRuleIds,
    string PlanDigest,
    EvidencePolicy? PolicySnapshot = null)
{
    /// <summary>Gets the baseline version for changed-path plans without newer contract features.</summary>
    public static string CurrentContractVersion => EvidenceContractVersions.V10;

    /// <summary>Creates a read-only snapshot of the plan and, when present, its policy snapshot.</summary>
    internal EvidencePlan SnapshotCollections() => this with
    {
        Profile = Profile.SnapshotCollections(),
        ChangedPaths = Array.AsReadOnly(ChangedPaths.ToArray()),
        MatchedRuleIds = Array.AsReadOnly(MatchedRuleIds.ToArray()),
        PolicySnapshot = PolicySnapshot?.SnapshotCollections(),
    };

    /// <summary>Maximum size of a captured patch shared by planning, coverage, and receipt preparation.</summary>
    internal const int MaximumCapturedPatchBytes = 20 * 1024 * 1024;

    /// <summary>Lowercase SHA-256 of the exact unified patch bytes captured at planning, when available.</summary>
    /// <remarks><see cref="DiffDigest"/> still identifies the normalized path list; a path-only plan cannot bind patch acceptance.</remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PatchSha256 { get; init; }

    /// <summary>Exact, case-sensitive policy profile ID requested by the caller for a named plan.</summary>
    /// <remarks>
    /// Changed-path plans omit this member even when the policy includes groups or structured parallelism.
    /// Named plans contain no changed paths, matched rules, or patch digest.
    /// The manifest binds the request through the plan digest.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestedProfileId { get; init; }

    /// <summary>Gets the independently verified build record and output inventory digests for selected prebuilt tests.</summary>
    /// <remarks>
    /// The planner first produces an unbound draft for preparation. A selected prebuilt plan cannot pass
    /// integrity verification until the binding has been included in its canonical digest.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EvidenceTestBuildBinding? TestBuild { get; init; }

    /// <summary>Checks whether the resolved profile selects any prebuilt test projects.</summary>
    internal bool SelectsPrebuiltTests() => Profile.Producers.Any(static producer => producer.DeclaresPrebuiltTests());

    /// <summary>Checks that a selected prebuilt project has a canonical binding and other plans have none.</summary>
    internal bool HasValidTestBuildBinding() => SelectsPrebuiltTests() ? TestBuild?.IsValid() == true : TestBuild is null;

    /// <summary>Checks version-specific selection metadata independently of binding and replay.</summary>
    internal bool HasSupportedSelection()
    {
        var required = EvidenceContractVersions.RequiredSelectionVersion(PolicySnapshot, Profile, RequestedProfileId);
        if (required == EvidenceContractVersions.V14)
        {
            return ContractVersion == required && (RequestedProfileId is null ? ChangedPaths.Count != 0 : HasNamedSelection());
        }

        if (TestBuild is not null)
        {
            return false;
        }

        return required is null
            ? ContractVersion is EvidenceContractVersions.V10 or EvidenceContractVersions.V11
            : ContractVersion == required && (RequestedProfileId is null || HasNamedSelection());
    }

    private bool HasNamedSelection()
    {
        if (!EvidencePolicy.IsValidIdentifier(RequestedProfileId)
            || !string.Equals(RequestedProfileId, Profile.Id, StringComparison.Ordinal)
            || PolicySnapshot is not { } policy
            || !string.Equals(PolicyId, policy.Id, StringComparison.Ordinal)
            || ChangedPaths.Count != 0
            || MatchedRuleIds.Count != 0
            || PatchSha256 is not null
            || !string.Equals(DiffDigest, EmptyChangedPathsDigest, StringComparison.Ordinal))
        {
            return false;
        }

        EvidenceProfile? declared = null;
        foreach (var profile in policy.Profiles)
        {
            if (!string.Equals(RequestedProfileId, profile.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (declared is not null)
            {
                return false;
            }

            declared = profile;
        }

        return declared is not null && (ReferenceEquals(Profile, declared)
            || EvidenceCanonicalJson.Serialize(Profile).AsSpan().SequenceEqual(EvidenceCanonicalJson.Serialize(declared)));
    }

    private static readonly string EmptyChangedPathsDigest = EvidenceDigest.CanonicalSha256(Array.Empty<NormalizedDiffPath>());
}

/// <summary>
/// Captures a bounded producer result returned to the EvidenceHost.
/// </summary>
/// <param name="ProducerId">Producer that emitted the result.</param>
/// <param name="Outcome">Terminal producer outcome.</param>
/// <param name="SatisfiedAssertionIds">Assertion identifiers returned by the producer.</param>
/// <param name="Diagnostic">Secret-safe human diagnostic; never include raw logs or values.</param>
/// <param name="Artifacts">Bounded metadata for artifacts written through the declared artifact writer.</param>
/// <param name="ElapsedMilliseconds">Measured fresh execution time; must be zero for Reused. Historical duration belongs in the origin receipt.</param>
public sealed record EvidenceProducerResult(
    string ProducerId,
    EvidenceProducerOutcome Outcome,
    IReadOnlyList<string> SatisfiedAssertionIds,
    string? Diagnostic = null,
    IReadOnlyList<EvidenceArtifactResult>? Artifacts = null,
    long ElapsedMilliseconds = 0)
{
    /// <summary>Gets the lower-case SHA-256 producer key authorizing local restoration; absent for fresh execution.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProducerKey { get; init; }

    /// <summary>Gets the lower-case digest of the original manifest containing this result.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginManifestDigest { get; init; }

    /// <summary>Gets the nondefault original completion time of the reused result; absent for fresh execution.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? OriginCompletedAt { get; init; }

    /// <summary>Checks whether any reuse provenance field is present, including partial provenance.</summary>
    internal bool HasAnyReuseProvenance() =>
        ProducerKey is not null || OriginManifestDigest is not null || OriginCompletedAt is not null;
}

/// <summary>
/// Captures bounded, secret-free lifecycle timing and cleanup status for one evidence execution.
/// </summary>
/// <param name="PlanningMilliseconds">Time spent resolving the policy and plan.</param>
/// <param name="ResourceReadinessMilliseconds">Cumulative time spent awaiting declared resources.</param>
/// <param name="ProducerMilliseconds">Cumulative producer execution time.</param>
/// <param name="CleanupMilliseconds">Time spent disposing evidence-owned registrations.</param>
/// <param name="TotalMilliseconds">Total measured execution duration.</param>
/// <param name="CleanupCompleted">Whether owned cleanup completed without a terminal failure.</param>
/// <param name="CleanupDiagnostic">Secret-safe cleanup diagnostic when cleanup did not complete.</param>
public sealed record EvidenceExecutionMetrics(
    long PlanningMilliseconds = 0,
    long ResourceReadinessMilliseconds = 0,
    long ProducerMilliseconds = 0,
    long CleanupMilliseconds = 0,
    long TotalMilliseconds = 0,
    bool CleanupCompleted = true,
    string? CleanupDiagnostic = null)
{
    /// <summary>Gets elapsed preparation time for this invocation, in milliseconds; zero is omitted from JSON.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long PreparationMilliseconds { get; init; }

    /// <summary>Gets time spent waiting for local receipts in this invocation, in milliseconds; zero is omitted from JSON.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ReceiptWaitMilliseconds { get; init; }

    /// <summary>Gets time spent restoring artifacts in this invocation, in milliseconds; zero is omitted from JSON.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long ArtifactRestoreMilliseconds { get; init; }

    /// <summary>Checks whether any reuse timing has a nonzero value.</summary>
    internal bool HasNonzeroReuseTimings() =>
        PreparationMilliseconds != 0 || ReceiptWaitMilliseconds != 0 || ArtifactRestoreMilliseconds != 0;
}

/// <summary>
/// Captures the immutable claim and execution result of an evidence run.
/// </summary>
/// <param name="ContractVersion">Evidence contract version.</param>
/// <param name="PlanDigest">Digest of the resolved plan.</param>
/// <param name="ExecutionVerdict">Whether declared execution requirements completed.</param>
/// <param name="ClaimKind">Claim emitted by this run.</param>
/// <param name="Eligibility">Downstream consumers permitted to use the claim.</param>
/// <param name="EnvelopeStatus">Constrained CI-envelope status; it is not an implied runtime sandbox attestation.</param>
/// <param name="ResourceResults">Bounded readiness outcomes for selected resources.</param>
/// <param name="SelectedObligationIds">Obligations selected by the plan.</param>
/// <param name="ClosedObligationIds">Obligations closed by returned assertions.</param>
/// <param name="UnmediatedObligationIds">Selected obligations that remain open.</param>
/// <param name="ProducerResults">Bounded producer terminal results.</param>
/// <param name="Metrics">Secret-free lifecycle timing and cleanup state.</param>
/// <param name="ManifestDigest">SHA-256 digest of canonical manifest bytes excluding this digest field.</param>
public sealed record EvidenceManifest(
    string ContractVersion,
    string PlanDigest,
    EvidenceExecutionVerdict ExecutionVerdict,
    EvidenceClaimKind ClaimKind,
    EvidenceClaimEligibility Eligibility,
    EvidenceEnvelopeStatus EnvelopeStatus,
    IReadOnlyList<EvidenceResourceResult> ResourceResults,
    IReadOnlyList<string> SelectedObligationIds,
    IReadOnlyList<string> ClosedObligationIds,
    IReadOnlyList<string> UnmediatedObligationIds,
    IReadOnlyList<EvidenceProducerResult> ProducerResults,
    EvidenceExecutionMetrics Metrics,
    string ManifestDigest)
{
    /// <summary>Gets the number of restored producer results, derived from <see cref="ProducerResults"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ReuseCount => ProducerResults.Count(static result => result.Outcome == EvidenceProducerOutcome.Reused);
}

/// <summary>
/// Supplies the immutable execution context exposed to a registered evidence producer.
/// </summary>
/// <param name="Plan">Resolved evidence plan.</param>
/// <param name="Producer">The producer declaration being executed.</param>
/// <param name="TimeProvider">Clock seam used for deadlines and deterministic tests.</param>
/// <param name="Artifacts">Bounded writer for declared artifact slots. It exposes no raw host path.</param>
public sealed record EvidenceProducerContext(
    EvidencePlan Plan,
    EvidenceProducerDeclaration Producer,
    TimeProvider TimeProvider,
    EvidenceArtifactWriter? Artifacts = null)
{
    /// <summary>Gets the current invocation ownership ID when executing through a prepared host.</summary>
    /// <remarks>This opaque ID is not key material or evidence provenance and is never serialized with the context.</remarks>
    [JsonIgnore]
    public string? ExecutionId { get; init; }

    /// <summary>Gets the invocation-private cooperative child channel to propagate to owned child processes.</summary>
    /// <remarks>
    /// Pass this capability to EvidenceOwnedChild's explicit-environment overload or copy it into an owned child
    /// process environment. Never mutate the process-global environment or persist this opaque channel in artifacts,
    /// key material or logs. Null means this producer has no cooperative channel. Key-material callbacks receive no
    /// execution capability. Version 1 supplies this channel only to eligible built-in coverage workloads; custom
    /// producers receive null and must own and join their children themselves. This is cooperative enrollment,
    /// not OS containment of unregistered children.
    /// </remarks>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? OwnedChildEnvironment { get; init; }
}

/// <summary>
/// Represents an explicitly registered typed evidence producer.
/// </summary>
public interface IEvidenceProducer
{
    /// <summary>
    /// Gets the stable declaration identifier handled by this producer.
    /// </summary>
    string Id { get; }

    /// <summary>
    /// Produces bounded assertions and diagnostics for one resolved declaration.
    /// </summary>
    /// <param name="context">Immutable plan and producer context.</param>
    /// <param name="cancellationToken">Cancellation requested by the EvidenceHost lifecycle.</param>
    /// <returns>A terminal producer result.</returns>
    ValueTask<EvidenceProducerResult> ProduceAsync(EvidenceProducerContext context, CancellationToken cancellationToken);
}

/// <summary>Supplies additional local execution identity before any evidence resource is started.</summary>
/// <remarks>Implement only for execution inputs that cannot be represented by declared files. Callbacks must be local,
/// side-effect-free, cancellation-aware, and must not start resources. The host owns and joins the actual callback task;
/// a timeout cannot forcibly terminate in-process code or authorize concurrent fresh work.</remarks>
public interface IEvidenceProducerKeyMaterial
{
    /// <summary>Gets bounded key material for the declared producer.</summary>
    /// <param name="context">Immutable plan, producer declaration, and clock; it exposes no artifacts or ready resources.</param>
    /// <param name="cancellationToken">Cancellation requested by preparation.</param>
    /// <returns>Ordinal key/value material used only to derive the producer key: at most 64 entries, keys up to 128 characters,
    /// values up to 4 KiB UTF-8 each, and 256 KiB total. Do not return secrets.</returns>
    ValueTask<IReadOnlyDictionary<string, string>> GetKeyMaterialAsync(EvidenceProducerKeyMaterialContext context, CancellationToken cancellationToken);
}

/// <summary>Provides the restricted context for producer key-material callbacks.</summary>
/// <param name="Plan">Frozen resolved plan.</param>
/// <param name="Producer">Frozen producer declaration.</param>
/// <param name="TimeProvider">Clock seam used by the caller.</param>
public sealed record EvidenceProducerKeyMaterialContext(EvidencePlan Plan, EvidenceProducerDeclaration Producer, TimeProvider TimeProvider);

/// <summary>
/// Writes only declared producer artifacts beneath a consumer-selected evidence root.
/// </summary>
public sealed class EvidenceArtifactWriter
{
    /// <summary>Maximum total artifact bytes accepted by one v1 producer declaration.</summary>
    public const long MaximumTotalArtifactBytes = 256L * 1024 * 1024;

    private readonly EvidenceProducerDeclaration _producer;
    private readonly string _rootPath;
    private readonly bool _requireUnlinkedPaths;
    private readonly object _sync = new();
    private readonly Dictionary<string, EvidenceArtifactResult?> _artifacts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _destinations;
    private readonly Dictionary<string, long> _slotBytes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _slotCounts = new(StringComparer.Ordinal);
    private long _totalBytes;

    /// <summary>
    /// Initializes a bounded artifact writer for one producer declaration.
    /// </summary>
    /// <param name="producer">Closed producer declaration that owns allowed artifact slots.</param>
    /// <param name="rootPath">Controlled evidence artifact root.</param>
    public EvidenceArtifactWriter(EvidenceProducerDeclaration producer, string rootPath)
        : this(producer, rootPath, requireUnlinkedPaths: false) { }

    /// <summary>Creates a writer that can enforce unlinked receipt custody even for single-file slots.</summary>
    /// <param name="producer">Closed declaration that owns the slots.</param>
    /// <param name="rootPath">Controlled evidence artifact root.</param>
    /// <param name="requireUnlinkedPaths">Whether every slot requires the unlinked path preflight.</param>
    /// <remarks>Use this for reuse custody. The caller still owns the root for the entire write and verification.</remarks>
    internal EvidenceArtifactWriter(EvidenceProducerDeclaration producer, string rootPath, bool requireUnlinkedPaths)
    {
        _producer = producer ?? throw new ArgumentNullException(nameof(producer));
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _rootPath = Path.GetFullPath(rootPath);
        _requireUnlinkedPaths = requireUnlinkedPaths;
        _destinations = new(producer.ArtifactSlots.Any(static slot => slot.MaximumFiles is not null)
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    /// <summary>Gets completed artifact metadata emitted through this writer in ordinal logical-name order.</summary>
    public IReadOnlyList<EvidenceArtifactResult> WrittenArtifacts
    {
        get
        {
            lock (_sync)
            {
                return _artifacts.Values
                    .OfType<EvidenceArtifactResult>()
                    .OrderBy(static artifact => artifact.LogicalName, StringComparer.Ordinal)
                    .ThenBy(static artifact => artifact.RelativePath, StringComparer.Ordinal)
                    .ToArray();
            }
        }
    }

    /// <summary>Gets the controlled root for first-party adoption of already delivered, verified reports.</summary>
    /// <remarks>This private capability does not grant filesystem or receipt authority.</remarks>
    internal string RootPath => _rootPath;

    /// <summary>Records one already delivered artifact after the first-party adapter verifies its exact bytes.</summary>
    /// <param name="artifact">Complete metadata bound to the same controlled root as this writer.</param>
    /// <remarks>The caller must validate the complete file set through no-follow readers before recording it.
    /// This method enforces the same destination, count and byte reservations as writing, changes no files,
    /// and does not waive later writer verification, required-slot validation or receipt admission.</remarks>
    /// <exception cref="ArgumentException">The metadata does not match a declared slot or canonical path.</exception>
    /// <exception cref="InvalidOperationException">The declaration's existing reservation limits are exceeded.</exception>
    internal void RecordVerifiedExistingArtifact(EvidenceArtifactResult artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var slot = _producer.ArtifactSlots.SingleOrDefault(slot => slot.LogicalName == artifact.LogicalName)
            ?? throw new ArgumentException("The verified artifact slot is not declared.", nameof(artifact));
        var normalized = EvidenceArtifactValidation.NormalizeRelativePath(artifact.RelativePath);
        EvidenceArtifactValidation.ValidatePathForSlot(slot, artifact.RelativePath);
        if (normalized != artifact.RelativePath || artifact.MediaType != slot.MediaType || artifact.LengthBytes < 0
            || artifact.Sha256.Length != 64 || artifact.Sha256.Any(static value => !char.IsAsciiHexDigitLower(value)))
            throw new ArgumentException("The verified artifact metadata is invalid.", nameof(artifact));
        ReserveArtifact(slot, normalized, artifact.LengthBytes);
        lock (_sync) _artifacts[normalized] = artifact;
    }

    /// <summary>
    /// Writes one declared artifact and returns only its bounded metadata.
    /// </summary>
    /// <param name="logicalName">Declared artifact slot identifier.</param>
    /// <param name="relativePath">Normalized artifact-root-relative destination path.</param>
    /// <param name="contents">Artifact bytes to write.</param>
    /// <param name="cancellationToken">Cancellation requested by the EvidenceHost lifecycle.</param>
    /// <returns>Hash and metadata for the written artifact.</returns>
    public async ValueTask<EvidenceArtifactResult> WriteAsync(
        string logicalName,
        string relativePath,
        ReadOnlyMemory<byte> contents,
        CancellationToken cancellationToken = default)
    {
        var (slot, normalizedPath, destination) = ResolveWriteDestination(logicalName, relativePath);
        ReserveArtifact(slot, normalizedPath, contents.Length);
        var created = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            // Write beside the destination and move into place, so a reader never sees a partial artifact.
            // The temporary name is short and independent of the destination name, so a destination near the
            // file-name length limit of its volume can still be written. Legacy single-file slots retain
            // overwrite behavior; explicit multi-file slots require a new destination.
            var temporary = Path.Join(Path.GetDirectoryName(destination)!, ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                await File.WriteAllBytesAsync(temporary, contents, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, destination, overwrite: slot.MaximumFiles is null);
                created = true;
            }
            catch
            {
                TryDeletePartial(temporary);
                throw;
            }

            var artifact = new EvidenceArtifactResult(logicalName, normalizedPath, slot.MediaType, contents.Length,
                EvidenceDigest.Sha256(contents.Span));
            lock (_sync)
            {
                _artifacts[normalizedPath] = artifact;
            }

            return artifact;
        }
        catch
        {
            if (created) TryDeletePartial(destination);
            ReleaseArtifact(logicalName, normalizedPath, contents.Length);
            throw;
        }
    }

    /// <summary>
    /// Streams one declared artifact to disk while hashing and enforcing its slot and aggregate limits.
    /// </summary>
    /// <param name="logicalName">Declared artifact slot identifier.</param>
    /// <param name="relativePath">Normalized artifact-root-relative destination path.</param>
    /// <param name="contents">Artifact stream. The stream is read until end of stream and is not disposed by this method.</param>
    /// <param name="cancellationToken">Cancellation requested by the EvidenceHost lifecycle.</param>
    /// <returns>Hash and metadata for the written artifact.</returns>
    public async ValueTask<EvidenceArtifactResult> WriteAsync(
        string logicalName,
        string relativePath,
        Stream contents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contents);
        var (slot, normalizedPath, destination) = ResolveWriteDestination(logicalName, relativePath);
        ReserveArtifact(slot, normalizedPath, 0);

        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long lengthBytes = 0;
        var created = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var output = new FileStream(destination, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = buffer.Length,
                Options = FileOptions.Asynchronous,
            });
            created = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                var read = await contents.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                AddArtifactBytes(slot, read);
                lengthBytes += read;
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            var artifact = new EvidenceArtifactResult(
                logicalName,
                normalizedPath,
                slot.MediaType,
                lengthBytes,
                Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
            lock (_sync)
            {
                _artifacts[normalizedPath] = artifact;
            }

            return artifact;
        }
        catch
        {
            if (created) TryDeletePartial(destination);
            ReleaseArtifact(logicalName, normalizedPath, lengthBytes);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Revalidates the final on-disk bytes for every artifact written through this writer.
    /// </summary>
    /// <param name="cancellationToken">Cancellation requested by the EvidenceHost lifecycle.</param>
    /// <returns><see langword="true"/> when every artifact still has its declared length and digest.</returns>
    public async Task<bool> VerifyWrittenArtifactsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var artifact in WrittenArtifacts)
        {
            try
            {
                var slot = _producer.ArtifactSlots.First(slot => slot.LogicalName == artifact.LogicalName);
                var path = ResolveContainedDestination(slot, artifact.RelativePath);
                await using var input = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    BufferSize = 64 * 1024,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                });
                if (await EvidenceArtifactFileValidation.CheckStreamAsync(input, artifact, cancellationToken).ConfigureAwait(false)
                    != EvidenceArtifactFileStatus.Valid)
                {
                    return false;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }

        return true;
    }

    private (EvidenceArtifactSlot Slot, string NormalizedPath, string Destination) ResolveWriteDestination(
        string logicalName, string relativePath)
    {
        var slot = _producer.ArtifactSlots.SingleOrDefault(slot => string.Equals(slot.LogicalName, logicalName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Artifact '{logicalName}' is not declared by producer '{_producer.Id}'.");
        var normalizedPath = EvidenceArtifactValidation.NormalizeRelativePath(relativePath);
        EvidenceArtifactValidation.ValidatePathForSlot(slot, relativePath);
        return (slot, normalizedPath, ResolveContainedDestination(slot, normalizedPath));
    }

    private string ResolveContainedDestination(EvidenceArtifactSlot slot, string normalizedPath)
        => EvidenceArtifactValidation.GetContainedPath(_rootPath, normalizedPath,
            _requireUnlinkedPaths || slot.MaximumFiles is not null);

    private void ReserveArtifact(EvidenceArtifactSlot slot, string normalizedPath, long lengthBytes)
    {
        var logicalName = slot.LogicalName;
        lock (_sync)
        {
            if (_destinations.Contains(normalizedPath))
            {
                throw new InvalidOperationException($"Artifact destination '{normalizedPath}' was already written by producer '{_producer.Id}'.");
            }

            var slotCount = _slotCounts.GetValueOrDefault(logicalName);
            var slotBytes = _slotBytes.GetValueOrDefault(logicalName);
            if (!slot.HasValidLimits || slotCount >= slot.EffectiveMaximumFiles || lengthBytes > slot.MaximumBytes - slotBytes)
            {
                throw new InvalidOperationException($"Artifact slot '{logicalName}' exceeds its declared file or byte limit.");
            }

            if (lengthBytes > MaximumTotalArtifactBytes - _totalBytes)
            {
                throw new InvalidOperationException($"Artifact '{logicalName}' exceeds its evidence size limit.");
            }

            _destinations.Add(normalizedPath);
            _artifacts.Add(normalizedPath, null);
            _totalBytes += lengthBytes;
            _slotBytes[logicalName] = slotBytes + lengthBytes;
            _slotCounts[logicalName] = slotCount + 1;
        }
    }

    private void AddArtifactBytes(EvidenceArtifactSlot slot, long additionalBytes)
    {
        var logicalName = slot.LogicalName;
        lock (_sync)
        {
            var slotBytes = _slotBytes[logicalName];
            if (slotBytes > slot.MaximumBytes - additionalBytes
                || additionalBytes > MaximumTotalArtifactBytes - _totalBytes)
            {
                throw new InvalidOperationException($"Artifact '{logicalName}' exceeds its evidence size limit.");
            }

            _totalBytes += additionalBytes;
            _slotBytes[logicalName] = slotBytes + additionalBytes;
        }
    }

    private void ReleaseArtifact(string logicalName, string normalizedPath, long lengthBytes)
    {
        lock (_sync)
        {
            _artifacts.Remove(normalizedPath);
            _destinations.Remove(normalizedPath);
            _totalBytes -= lengthBytes;
            _slotBytes[logicalName] -= lengthBytes;
            _slotCounts[logicalName]--;
        }
    }

    private static void TryDeletePartial(string destination)
    {
        try
        {
            File.Delete(destination);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Result of checking one manifest-listed artifact against the file retained on disk.
/// </summary>
public enum EvidenceArtifactFileStatus
{
    /// <summary>The file exists as a regular, unlinked file with the recorded length and SHA-256.</summary>
    Valid,

    /// <summary>The producer id or the recorded relative path is absolute, empty, or traverses outside the artifact root.</summary>
    InvalidPath,

    /// <summary>The artifact root, a directory on the way, or the file itself is a symbolic link or other reparse point.</summary>
    Linked,

    /// <summary>The file or one of its directories does not exist or cannot be opened.</summary>
    Missing,

    /// <summary>The file length differs from the recorded length.</summary>
    LengthMismatch,

    /// <summary>The file has the recorded length but a different SHA-256.</summary>
    DigestMismatch,
}

/// <summary>
/// Checks that an artifact recorded in a producer result is still the file retained on disk.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="EvidenceArtifactValidation"/> validates artifact metadata against a declaration; this type validates
/// the bytes. It is the one on-disk rule shared by <c>appsurface evidence verify</c>, by <c>appsurface evidence run</c>
/// before it writes a manifest, and by the repository validation tool. Use it whenever a claim depends on a retained
/// artifact; manifest digests alone do not show that the artifact still exists.
/// </para>
/// <para>
/// Layout: <c>&lt;artifactRoot&gt;/&lt;producerId&gt;/&lt;artifact.RelativePath&gt;</c>, the layout
/// <see cref="EvidenceArtifactWriter"/> rooted at a producer directory writes.
/// </para>
/// <para>
/// Pitfalls: links are rejected at the artifact root and at every component below it, but not above the root, so pass
/// a root you trust. The check does not authenticate the manifest; obtain it through a trusted channel.
/// </para>
/// </remarks>
public static class EvidenceArtifactFileValidation
{
    /// <summary>
    /// Compares one retained artifact file with its recorded length and SHA-256.
    /// </summary>
    /// <param name="artifactRoot">Directory that holds one subdirectory per producer id.</param>
    /// <param name="producerId">Producer id that owns the artifact; must be a single path segment.</param>
    /// <param name="artifact">Recorded artifact metadata.</param>
    /// <param name="cancellationToken">Cancellation token observed while hashing.</param>
    /// <returns>
    /// <see cref="EvidenceArtifactFileStatus.Valid"/> only for an unlinked regular file whose length and digest match.
    /// Length is compared before hashing, at most the recorded length plus one byte is read, and a file whose length
    /// changes while it is read is reported as <see cref="EvidenceArtifactFileStatus.LengthMismatch"/>.
    /// </returns>
    public static Task<EvidenceArtifactFileStatus> CheckAsync(
        string artifactRoot,
        string producerId,
        EvidenceArtifactResult artifact,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(producerId);
        return CheckUnderRootAsync(artifactRoot, [producerId], artifact, cancellationToken);
    }

    /// <summary>Checks an artifact under a root and optional producer-directory components.</summary>
    /// <param name="artifactRoot">Trusted root of the artifact layout.</param>
    /// <param name="producerPath">Zero or more single-segment directories before the artifact's relative path.</param>
    /// <param name="artifact">Recorded artifact metadata.</param>
    /// <param name="cancellationToken">Cancellation token observed while hashing.</param>
    /// <returns>The path or file verification status.</returns>
    internal static async Task<EvidenceArtifactFileStatus> CheckUnderRootAsync(
        string artifactRoot,
        IReadOnlyList<string> producerPath,
        EvidenceArtifactResult artifact,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactRoot);
        ArgumentNullException.ThrowIfNull(producerPath);
        ArgumentNullException.ThrowIfNull(artifact);
        cancellationToken.ThrowIfCancellationRequested();

        string relative;
        try
        {
            relative = EvidenceArtifactValidation.NormalizeRelativePath(artifact.RelativePath);
        }
        catch (ArgumentException)
        {
            return EvidenceArtifactFileStatus.InvalidPath;
        }

        if (artifact.LengthBytes < 0 || producerPath.Any(static component =>
                string.IsNullOrEmpty(component) || component is "." or ".." || component.IndexOfAny(['/', '\\', ':']) >= 0))
        {
            return EvidenceArtifactFileStatus.InvalidPath;
        }

        try
        {
            var path = Path.GetFullPath(artifactRoot);
            if (IsLink(path))
            {
                return EvidenceArtifactFileStatus.Linked;
            }

            foreach (var component in producerPath.Concat(relative.Split('/')))
            {
                path = Path.Join(path, component);
                if (IsLink(path))
                {
                    return EvidenceArtifactFileStatus.Linked;
                }
            }

            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return await CheckStreamAsync(stream, artifact, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return EvidenceArtifactFileStatus.Missing;
        }
    }

    /// <summary>
    /// Compares an open artifact stream with its recorded length and SHA-256, reading at most the recorded length
    /// plus one byte.
    /// </summary>
    /// <param name="stream">Readable, seekable stream positioned at the start of the artifact.</param>
    /// <param name="artifact">Recorded artifact metadata; its length must not be negative.</param>
    /// <param name="cancellationToken">Cancellation token observed while hashing.</param>
    /// <returns>
    /// <see cref="EvidenceArtifactFileStatus.LengthMismatch"/> when the reported length differs, when the stream ends
    /// before the recorded length, or when a byte follows it; otherwise the digest comparison.
    /// </returns>
    /// <remarks>
    /// <see cref="CheckAsync"/> owns path and link checks and calls this with the file it opened. The method is a
    /// separate internal seam because read sharing does not stop every writer on every platform, so a file can change
    /// length after it is opened, and a test can only show that with a stream it controls.
    /// </remarks>
    internal static async Task<EvidenceArtifactFileStatus> CheckStreamAsync(
        Stream stream,
        EvidenceArtifactResult artifact,
        CancellationToken cancellationToken)
    {
        var (status, digest) = await EvidenceArtifactStream.HashAsync(stream, artifact.LengthBytes, cancellationToken).ConfigureAwait(false);
        if (status != EvidenceArtifactLengthStatus.Exact) return EvidenceArtifactFileStatus.LengthMismatch;
        return string.Equals(digest, artifact.Sha256, StringComparison.OrdinalIgnoreCase)
            ? EvidenceArtifactFileStatus.Valid
            : EvidenceArtifactFileStatus.DigestMismatch;
    }

    private static bool IsLink(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}

/// <summary>
/// Validates declared evidence artifact metadata and containment without reading raw artifact contents into manifests.
/// </summary>
public static class EvidenceArtifactValidation
{
    /// <summary>
    /// Validates producer artifact metadata against its closed declaration set.
    /// </summary>
    /// <param name="producer">Producer declaration that owns the slots.</param>
    /// <param name="artifacts">Producer-returned artifact metadata.</param>
    /// <returns><see langword="true"/> when every artifact is valid and every required slot is filled.</returns>
    public static bool AreValid(EvidenceProducerDeclaration producer, IReadOnlyList<EvidenceArtifactResult>? artifacts)
        => AreValid(producer, artifacts, requireAllRequiredSlots: true);

    /// <summary>Validates all supplied artifacts and optionally requires every required slot to be filled.</summary>
    /// <param name="producer">Producer declaration that owns the slots.</param>
    /// <param name="artifacts">Producer-returned artifact metadata.</param>
    /// <param name="requireAllRequiredSlots">Use <see langword="false"/> for incomplete results from 1.1 onward that may omit required artifacts.</param>
    /// <returns><see langword="true"/> when all supplied artifacts and the requested slot completeness are valid.</returns>
    internal static bool AreValid(
        EvidenceProducerDeclaration producer,
        IReadOnlyList<EvidenceArtifactResult>? artifacts,
        bool requireAllRequiredSlots)
    {
        ArgumentNullException.ThrowIfNull(producer);
        artifacts ??= [];
        if (producer.ArtifactSlots.GroupBy(static slot => slot.LogicalName, StringComparer.Ordinal).Any(static group => group.Count() > 1)
            || producer.ArtifactSlots.Any(static slot => !slot.HasValidLimits)
            || artifacts.GroupBy(static artifact => artifact.RelativePath, StringComparer.Ordinal).Any(static group => group.Count() > 1))
        {
            return false;
        }

        var slots = producer.ArtifactSlots.ToDictionary(static slot => slot.LogicalName, StringComparer.Ordinal);
        long totalBytes = 0;
        var destinations = new HashSet<string>(producer.ArtifactSlots.Any(static slot => slot.MaximumFiles is not null)
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var artifact in artifacts)
        {
            if (!slots.TryGetValue(artifact.LogicalName, out var slot)
                || artifact.LengthBytes < 0
                || artifact.LengthBytes > slot.MaximumBytes
                || !string.Equals(artifact.MediaType, slot.MediaType, StringComparison.Ordinal)
                || !IsSha256(artifact.Sha256))
            {
                return false;
            }

            if (artifact.LengthBytes > EvidenceArtifactWriter.MaximumTotalArtifactBytes - totalBytes)
            {
                return false;
            }

            totalBytes += artifact.LengthBytes;

            try
            {
                var normalizedPath = NormalizeRelativePath(artifact.RelativePath);
                if ((slot.MaximumFiles is not null && !string.Equals(normalizedPath, artifact.RelativePath, StringComparison.Ordinal))
                    || !destinations.Add(normalizedPath))
                {
                    return false;
                }

                ValidatePathForSlot(slot, normalizedPath);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        foreach (var slot in producer.ArtifactSlots)
        {
            var slotArtifacts = artifacts.Where(artifact => string.Equals(artifact.LogicalName, slot.LogicalName, StringComparison.Ordinal)).ToArray();
            if (slotArtifacts.Length > slot.EffectiveMaximumFiles
                || slotArtifacts.Sum(static artifact => artifact.LengthBytes) > slot.MaximumBytes)
            {
                return false;
            }
        }

        return !requireAllRequiredSlots || producer.ArtifactSlots.Where(static slot => slot.Required)
            .All(slot => artifacts.Any(artifact => string.Equals(artifact.LogicalName, slot.LogicalName, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Normalizes an artifact-root-relative path or throws when it escapes the artifact boundary.
    /// </summary>
    /// <param name="relativePath">Artifact-root-relative candidate path.</param>
    /// <returns>Normalized forward-slash path.</returns>
    public static string NormalizeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("Evidence artifact paths cannot be empty.", nameof(relativePath));
        }

        var normalized = relativePath.Trim().Replace('\\', '/');
        if (Path.IsPathRooted(normalized)
            || normalized.Contains("//", StringComparison.Ordinal)
            || normalized.EndsWith("/", StringComparison.Ordinal)
            || normalized.Split('/').Any(static segment => segment is "." or ".."))
        {
            throw new ArgumentException("Evidence artifact paths must be normalized and root-relative.", nameof(relativePath));
        }

        return normalized;
    }

    /// <summary>Validates an already canonical portable path for new multi-file slots and private receipt custody.</summary>
    /// <param name="relativePath">Unmodified artifact-root-relative path.</param>
    /// <returns>The unchanged safe portable path.</returns>
    /// <remarks>Legacy single-file normalization retains its original character rules. Receipt admission always uses this stricter boundary.</remarks>
    internal static string NormalizePortableRelativePath(string relativePath)
    {
        var normalized = NormalizeRelativePath(relativePath);
        if (!string.Equals(normalized, relativePath, StringComparison.Ordinal)
            || normalized.Any(char.IsControl)
            || normalized.IndexOfAny([':', '<', '>', '"', '|', '?', '*']) >= 0
            || normalized.Split('/').Any(static segment => IsReservedSegment(segment)))
            throw new ArgumentException("Evidence receipt and multi-file paths must be canonical and portable.", nameof(relativePath));
        return normalized;
    }

    /// <summary>
    /// Validates that an artifact path remains beneath the declared slot root.
    /// </summary>
    /// <param name="slot">Declared artifact slot.</param>
    /// <param name="relativePath">Artifact-root-relative candidate path.</param>
    public static void ValidatePathForSlot(EvidenceArtifactSlot slot, string relativePath)
    {
        ArgumentNullException.ThrowIfNull(slot);
        var normalizedRoot = slot.MaximumFiles is null ? NormalizeRelativePath(slot.RelativeRoot) : NormalizePortableRelativePath(slot.RelativeRoot);
        var normalizedPath = slot.MaximumFiles is null ? NormalizeRelativePath(relativePath) : NormalizePortableRelativePath(relativePath);
        if (!string.Equals(normalizedPath, normalizedRoot, StringComparison.Ordinal)
            && !normalizedPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Artifact path '{relativePath}' is outside declared root '{slot.RelativeRoot}'.", nameof(relativePath));
        }
    }

    /// <summary>
    /// Resolves a root-relative path and checks lexical containment beneath the controlled artifact root.
    /// </summary>
    /// <param name="rootPath">Controlled artifact root.</param>
    /// <param name="relativePath">Validated root-relative artifact path.</param>
    /// <returns>Contained absolute destination path.</returns>
    public static string GetContainedPath(string rootPath, string relativePath)
        => GetContainedPath(rootPath, relativePath, requireUnlinkedPaths: false);

    /// <summary>Resolves a contained path and optionally rejects existing links at and below the root.</summary>
    /// <param name="rootPath">Controlled artifact root.</param>
    /// <param name="relativePath">Validated root-relative artifact path.</param>
    /// <param name="requireUnlinkedPaths">Whether the root and descendant paths must be unlinked.</param>
    /// <returns>Contained absolute destination path.</returns>
    /// <remarks>The link check is a preflight. The caller must retain exclusive root custody.</remarks>
    internal static string GetContainedPath(string rootPath, string relativePath, bool requireUnlinkedPaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        var root = Path.GetFullPath(rootPath);
        var normalizedPath = NormalizeRelativePath(relativePath);
        var destination = Path.GetFullPath(Path.Join(root, normalizedPath));
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        if (!destination.StartsWith(rootWithSeparator, StringComparison.Ordinal))
        {
            throw new ArgumentException("Evidence artifact path escapes the controlled artifact root.", nameof(relativePath));
        }

        if (!requireUnlinkedPaths) return destination;
        var current = root;
        RejectLinkedPath(current);
        foreach (var segment in normalizedPath.Split('/'))
        {
            current = Path.Join(current, segment);
            RejectLinkedPath(current);
        }

        return destination;
    }

    private static void RejectLinkedPath(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new ArgumentException("Evidence artifact paths cannot contain linked entries.", nameof(path));
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    /// <summary>Checks whether a portable path segment is reserved or normalized specially by Windows.</summary>
    /// <param name="segment">One path segment without a directory separator.</param>
    /// <returns><see langword="true"/> for trailing dots or spaces and reserved device-name stems.</returns>
    internal static bool IsReservedSegment(string segment)
    {
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return true;
        var stem = segment.Split('.')[0];
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || stem.Length == 4 && stem[3] is (>= '1' and <= '9') or '¹' or '²' or '³'
                && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSha256(string? value) => value is { Length: 64 } && value.All(static character => char.IsAsciiHexDigit(character));
}

/// <summary>
/// Builds and verifies manifest claims from a resolved plan and bounded producer results.
/// </summary>
public static class EvidenceManifestBuilder
{
    /// <summary>
    /// Produces a manifest and closes obligations when every required producer passed or has structurally valid reuse provenance,
    /// and returned the required assertion. Reused completion is informational and never gate eligible.
    /// </summary>
    /// <param name="plan">Resolved plan.</param>
    /// <param name="producerResults">Terminal results returned by selected producers.</param>
    /// <param name="observationOnly">Whether the caller intentionally requested a non-gate observation.</param>
    /// <param name="envelopeStatus">Constrained CI-envelope status bound to the manifest.</param>
    /// <param name="resourceResults">Terminal readiness results for selected resources.</param>
    /// <param name="metrics">Secret-free lifecycle timing and cleanup state.</param>
    /// <returns>A digest-bound manifest.</returns>
    public static EvidenceManifest Build(
        EvidencePlan plan,
        IReadOnlyList<EvidenceProducerResult> producerResults,
        bool observationOnly = false,
        EvidenceEnvelopeStatus envelopeStatus = EvidenceEnvelopeStatus.NotRequired,
        IReadOnlyList<EvidenceResourceResult>? resourceResults = null,
        EvidenceExecutionMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(producerResults);
        resourceResults ??= [];
        metrics ??= new EvidenceExecutionMetrics();

        var duplicateDeclarations = plan.Profile.Producers
            .GroupBy(static producer => producer.Id, StringComparer.Ordinal)
            .Any(static group => group.Count() > 1);
        var producerDeclarations = plan.Profile.Producers
            .GroupBy(static producer => producer.Id, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var duplicateResults = producerResults
            .GroupBy(static result => result.ProducerId, StringComparer.Ordinal)
            .Any(static group => group.Count() > 1);
        var results = producerResults
            .GroupBy(static result => result.ProducerId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var duplicateResourceResults = resourceResults
            .GroupBy(static result => result.ResourceId, StringComparer.Ordinal)
            .Any(static group => group.Count() > 1);
        var resources = resourceResults
            .GroupBy(static result => result.ResourceId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var declaredResources = plan.Profile.Resources
            .GroupBy(static resource => resource.Id, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var declarationsRequireV11 = EvidenceContractVersions.RequiresVersion11(plan.PolicySnapshot, plan.Profile);
        var supportsExtendedResults = EvidenceContractVersions.SupportsExtendedResults(plan.ContractVersion);
        var invalid = !plan.HasSupportedSelection()
            || !plan.HasValidTestBuildBinding()
            || !Enum.IsDefined(plan.Profile.Scope)
            || !Enum.IsDefined(envelopeStatus)
            || duplicateDeclarations
            || duplicateResults
            || duplicateResourceResults
            || plan.Profile.Resources.Count != declaredResources.Count
            || producerResults.Any(static result => !Enum.IsDefined(result.Outcome))
            || supportsExtendedResults && producerResults.Any(static result => result.Outcome == EvidenceProducerOutcome.Invalid)
            || resourceResults.Any(static result => !Enum.IsDefined(result.Outcome))
            || metrics.PreparationMilliseconds < 0 || metrics.ReceiptWaitMilliseconds < 0 || metrics.ArtifactRestoreMilliseconds < 0
            || !supportsExtendedResults && (declarationsRequireV11 || UsesVersion11ResultData(producerResults, resourceResults, metrics))
            || results.Keys.Any(id => !producerDeclarations.ContainsKey(id))
            || resources.Keys.Any(id => !declaredResources.ContainsKey(id))
            || results.Any(pair => !producerDeclarations.TryGetValue(pair.Key, out var declaration)
                || pair.Value.SatisfiedAssertionIds.Any(assertion =>
                    !declaration.AssertionIds.Contains(assertion, StringComparer.Ordinal))
                || pair.Value.Outcome == EvidenceProducerOutcome.Reused && !IsValidReuseProvenance(pair.Value)
                || pair.Value.Outcome != EvidenceProducerOutcome.Reused && pair.Value.HasAnyReuseProvenance()
                || !EvidenceArtifactValidation.AreValid(
                    declaration,
                    pair.Value.Artifacts,
                    requireAllRequiredSlots: !supportsExtendedResults
                        || pair.Value.Outcome is EvidenceProducerOutcome.Passed or EvidenceProducerOutcome.Reused));
        var closed = new List<string>();
        var unmediated = new List<string>();

        foreach (var obligation in plan.Profile.Obligations)
        {
            var isClosed = obligation.RequiredProducerIds.All(producerId =>
                results.TryGetValue(producerId, out var result)
                && (result.Outcome == EvidenceProducerOutcome.Passed
                    || result.Outcome == EvidenceProducerOutcome.Reused && IsValidReuseProvenance(result))
                && result.SatisfiedAssertionIds.Contains(obligation.RequiredAssertionId, StringComparer.Ordinal));
            (isClosed ? closed : unmediated).Add(obligation.Id);
        }

        var everyProducerPassed = plan.Profile.Producers.All(producer =>
            results.TryGetValue(producer.Id, out var result)
            && (result.Outcome == EvidenceProducerOutcome.Passed
                || result.Outcome == EvidenceProducerOutcome.Reused && IsValidReuseProvenance(result)));
        var requiredByFresh = GetFreshResourceClosure(plan.Profile, results);
        var everyResourceReady = plan.Profile.Resources.All(resource =>
            resources.TryGetValue(resource.Id, out var result)
            && (result.Outcome == EvidenceResourceOutcome.Ready
                || result.Outcome == EvidenceResourceOutcome.NotRequiredForExecution && !requiredByFresh.Contains(resource.Id)));
        var hasReusedResult = producerResults.Any(static result => result.Outcome == EvidenceProducerOutcome.Reused);
        var noEvidence = plan.Profile.IsEmpty();
        var releaseEnvelopeAccepted = plan.Profile.Scope != EvidenceProfileScope.Release
            || envelopeStatus == EvidenceEnvelopeStatus.ValidatedNotAttested;
        var verdict = invalid
            ? EvidenceExecutionVerdict.Invalid
            : everyResourceReady && everyProducerPassed && unmediated.Count == 0 && releaseEnvelopeAccepted && metrics.CleanupCompleted
                ? EvidenceExecutionVerdict.Passed
                : EvidenceExecutionVerdict.Incomplete;
        var claim = verdict == EvidenceExecutionVerdict.Invalid
            ? EvidenceClaimKind.None
            : observationOnly
                ? EvidenceClaimKind.ObservationOnly
                : hasReusedResult && verdict == EvidenceExecutionVerdict.Passed
                    ? EvidenceClaimKind.LocalReusedComplete
                : verdict != EvidenceExecutionVerdict.Passed
                ? EvidenceClaimKind.None
                : noEvidence
                    ? EvidenceClaimKind.NoEvidenceRequired
                    : plan.Profile.Scope == EvidenceProfileScope.Release
                        ? EvidenceClaimKind.ReleaseComplete
                        : EvidenceClaimKind.TargetedComplete;
        var eligibility = claim switch
        {
            EvidenceClaimKind.TargetedComplete => EvidenceClaimEligibility.PullRequestGate,
            EvidenceClaimKind.ReleaseComplete => EvidenceClaimEligibility.ReleaseGate,
            EvidenceClaimKind.NoEvidenceRequired => EvidenceClaimEligibility.PullRequestGate,
            EvidenceClaimKind.ObservationOnly => EvidenceClaimEligibility.Informational,
            EvidenceClaimKind.LocalReusedComplete => EvidenceClaimEligibility.Informational,
            _ => EvidenceClaimEligibility.None,
        };
        var draft = new EvidenceManifest(
            ContractVersion: plan.ContractVersion,
            PlanDigest: plan.PlanDigest,
            ExecutionVerdict: verdict,
            ClaimKind: claim,
            Eligibility: eligibility,
            EnvelopeStatus: envelopeStatus,
            ResourceResults: resourceResults.OrderBy(static result => result.ResourceId, StringComparer.Ordinal).ToArray(),
            SelectedObligationIds: plan.Profile.Obligations.Select(static obligation => obligation.Id).OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
            ClosedObligationIds: closed.OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
            UnmediatedObligationIds: unmediated.OrderBy(static id => id, StringComparer.Ordinal).ToArray(),
            ProducerResults: producerResults.OrderBy(static result => result.ProducerId, StringComparer.Ordinal)
                .Select(result => supportsExtendedResults && result.Artifacts is not null
                    ? result with
                    {
                        Artifacts = result.Artifacts.OrderBy(static artifact => artifact.LogicalName, StringComparer.Ordinal)
                        .ThenBy(static artifact => artifact.RelativePath, StringComparer.Ordinal).ToArray()
                    }
                    : result).ToArray(),
            Metrics: metrics,
            ManifestDigest: string.Empty);

        return draft with { ManifestDigest = EvidenceDigest.CanonicalSha256(draft) };
    }

    /// <summary>Verifies a plan's version-specific selection shape, policy snapshot, and canonical digests.</summary>
    /// <param name="plan">The resolved plan to verify, with its policy snapshot and any recorded patch digest.</param>
    /// <returns>Whether the plan is internally consistent and its optional patch digest is canonical.</returns>
    /// <remarks>Callers that admit execution must separately resolve the recorded policy and check the selected plan.</remarks>
    internal static bool VerifyPlanIntegrity(EvidencePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (!plan.HasSupportedSelection()
            || !plan.HasValidTestBuildBinding()
            || plan.ContractVersion == EvidenceContractVersions.V10
                && EvidenceContractVersions.RequiresVersion11(plan.PolicySnapshot, plan.Profile)
            || plan.PolicySnapshot is null
            || plan.PatchSha256 is { } patch && (patch.Length != 64 || !patch.All(char.IsAsciiHexDigitLower))
            || !string.Equals(plan.PolicyDigest, EvidenceDigest.CanonicalSha256(plan.PolicySnapshot), StringComparison.Ordinal)
            || !string.Equals(plan.DiffDigest, EvidenceDigest.CanonicalSha256(plan.ChangedPaths), StringComparison.Ordinal))
        {
            return false;
        }

        var planWithoutDigest = plan with { PlanDigest = string.Empty };
        return string.Equals(plan.PlanDigest, EvidenceDigest.CanonicalSha256(planWithoutDigest), StringComparison.Ordinal);
    }

    /// <summary>
    /// Validates that a manifest still binds to a supplied plan and canonical manifest content.
    /// This detects inconsistent or edited claim fields, but does not authenticate the origin of a plan or manifest.
    /// Gates must obtain both values through a trusted CI channel.
    /// </summary>
    /// <param name="plan">Plan expected by the verifier.</param>
    /// <param name="manifest">Manifest to verify.</param>
    /// <returns><see langword="true"/> when the binding and digest are valid.</returns>
    public static bool Verify(EvidencePlan plan, EvidenceManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(manifest);

        if (!string.Equals(plan.ContractVersion, manifest.ContractVersion, StringComparison.Ordinal)
            || plan.ContractVersion == EvidenceContractVersions.V10
                && (UsesVersion11ResultData(manifest.ProducerResults, manifest.ResourceResults, manifest.Metrics)
                    || manifest.ClaimKind == EvidenceClaimKind.LocalReusedComplete))
        {
            return false;
        }

        if (!VerifyPlanIntegrity(plan)
            || !string.Equals(plan.PlanDigest, manifest.PlanDigest, StringComparison.Ordinal))
        {
            return false;
        }

        var withoutDigest = manifest with { ManifestDigest = string.Empty };
        if (!string.Equals(manifest.ManifestDigest, EvidenceDigest.CanonicalSha256(withoutDigest), StringComparison.Ordinal))
        {
            return false;
        }

        var expected = Build(
            plan,
            manifest.ProducerResults,
            manifest.ClaimKind == EvidenceClaimKind.ObservationOnly,
            manifest.EnvelopeStatus,
            manifest.ResourceResults,
            manifest.Metrics);
        return string.Equals(manifest.ManifestDigest, expected.ManifestDigest, StringComparison.Ordinal);
    }

    /// <summary>Verifies integrity and confirms that a manifest is admissible as a downstream gate claim.</summary>
    /// <param name="plan">Plan expected by the gate.</param>
    /// <param name="manifest">Manifest to verify.</param>
    /// <returns><see langword="true"/> only for a valid, gate-eligible non-reuse claim without selected prebuilt tests.</returns>
    /// <remarks>Prebuilt claims require independent verification of the protected build and result files by the CLI.</remarks>
    public static bool VerifyForGate(EvidencePlan plan, EvidenceManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(manifest);
        return !plan.SelectsPrebuiltTests() && VerifyGateEligibility(plan, manifest);
    }

    /// <summary>Checks gate eligibility after the caller has independently verified the protected build and result files.</summary>
    /// <param name="plan">The replayed plan expected by the gate.</param>
    /// <param name="manifest">The manifest whose files and receipts the caller has verified.</param>
    /// <returns>Whether integrity and all existing gate eligibility requirements hold.</returns>
    /// <remarks>Only the file-aware verifier may use this entry point for prebuilt plans.</remarks>
    internal static bool VerifyGateEligibility(EvidencePlan plan, EvidenceManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(manifest);
        return EvidenceContractVersions.IsSupported(plan.ContractVersion)
            && string.Equals(plan.ContractVersion, manifest.ContractVersion, StringComparison.Ordinal)
            && manifest.ClaimKind is EvidenceClaimKind.TargetedComplete or EvidenceClaimKind.ReleaseComplete or EvidenceClaimKind.NoEvidenceRequired
            && manifest.Eligibility is EvidenceClaimEligibility.PullRequestGate or EvidenceClaimEligibility.ReleaseGate
            && !manifest.ProducerResults.Any(static result => result.Outcome == EvidenceProducerOutcome.Reused)
            && Verify(plan, manifest);
    }

    private static bool UsesVersion11ResultData(
        IReadOnlyList<EvidenceProducerResult> producerResults,
        IReadOnlyList<EvidenceResourceResult> resourceResults,
        EvidenceExecutionMetrics metrics)
        => metrics.HasNonzeroReuseTimings()
            || producerResults.Any(static result => result.Outcome == EvidenceProducerOutcome.Reused || result.HasAnyReuseProvenance())
            || resourceResults.Any(static result => result.Outcome == EvidenceResourceOutcome.NotRequiredForExecution);

    private static bool IsValidReuseProvenance(EvidenceProducerResult result)
        => result.ProducerKey is { Length: 64 } key && key.All(char.IsAsciiHexDigitLower)
            && result.ElapsedMilliseconds == 0
            && result.OriginManifestDigest is { Length: 64 } digest && digest.All(char.IsAsciiHexDigitLower)
            && result.OriginCompletedAt is { } completedAt && completedAt != default;

    private static HashSet<string> GetFreshResourceClosure(EvidenceProfile profile, IReadOnlyDictionary<string, EvidenceProducerResult> results)
    {
        var resources = profile.Resources.GroupBy(static resource => resource.Id, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var roots = profile.Producers
            .Where(producer => !results.TryGetValue(producer.Id, out var result) || result.Outcome != EvidenceProducerOutcome.Reused || !IsValidReuseProvenance(result))
            .SelectMany(static producer => producer.RequiredResources);
        return EvidenceResourceReachability.Enumerate(resources, roots)
            .Select(static resource => resource.Id).ToHashSet(StringComparer.Ordinal);
    }
}

/// <summary>
/// Computes SHA-256 evidence identities from canonical bytes.
/// </summary>
public static class EvidenceDigest
{
    /// <summary>
    /// Computes a lower-case hexadecimal SHA-256 digest.
    /// </summary>
    /// <param name="bytes">Bytes to digest.</param>
    /// <returns>The digest.</returns>
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>
    /// Computes a canonical-object digest.
    /// </summary>
    /// <typeparam name="TValue">Value type to digest.</typeparam>
    /// <param name="value">Value to serialize and digest.</param>
    /// <returns>The canonical SHA-256 digest.</returns>
    public static string CanonicalSha256<TValue>(TValue value) => Sha256(EvidenceCanonicalJson.Serialize(value));
}
