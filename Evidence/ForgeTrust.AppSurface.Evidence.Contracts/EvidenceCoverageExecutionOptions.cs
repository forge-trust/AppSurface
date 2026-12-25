using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Evidence.Contracts;

/// <summary>
/// Defines the managed test-result artifact formats available to the built-in coverage producer.
/// </summary>
public enum EvidenceCoverageTestResultFormat
{
    /// <summary>Do not create managed test-result artifacts.</summary>
    None,

    /// <summary>Create managed JUnit XML test-result artifacts.</summary>
    Junit,
}

/// <summary>
/// Configures the bounded execution envelope for a built-in Evidence coverage producer.
/// </summary>
/// <param name="Configuration">The build and test configuration for full and scoped coverage.
/// Defaults to <c>Release</c>. Specify <c>Debug</c> explicitly to measure debug-only code.</param>
/// <param name="TestResults">The managed test-result artifact format, defaulting to <see cref="EvidenceCoverageTestResultFormat.None"/>.</param>
/// <param name="Parallelism">The ordinary test-process budget, 1 through 32, defaulting to <c>1</c>.</param>
/// <remarks>
/// This configuration selects an execution envelope; it does not change the producer's coverage filters,
/// coverage gate thresholds, or source scope. The planner accepts simple identifiers only so a configuration
/// value cannot inject command-line arguments. Validated values are forwarded exactly to the coverage engine.
/// </remarks>
[JsonConverter(typeof(EvidenceCoverageExecutionOptionsJsonConverter))]
public sealed record EvidenceCoverageExecutionOptions(
    string Configuration = "Release",
    EvidenceCoverageTestResultFormat TestResults = EvidenceCoverageTestResultFormat.None,
    int Parallelism = 1)
{
    /// <summary>Gets whether this coverage workload follows cooperative-v1 child enrollment and actual joining.</summary>
    /// <remarks>
    /// False by default, preserving ordinary fresh execution. Reuse requires explicit opt-in: every test-created
    /// process or asynchronous child must enroll before work through EvidenceOwnedChild and be joined before
    /// completion. Unregistered work violates this supported-workload promise; the protocol is not OS containment.
    /// Missing or unknown settlement suppresses receipt publication and preserves execution authority.
    /// This optional addition requires contract1.1 and is omitted from legacy canonical bytes when false.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CooperativeChildLifetime { get; init; }

    /// <summary>Gets the scoped projects that must each run without another project active.</summary>
    /// <remarks>
    /// The default <see langword="null"/> preserves integer <c>parallelism</c> and automatic discovery.
    /// For scoped coverage, specify one or more exact repository-relative paths from
    /// <see cref="EvidenceCoverageScope.Projects"/>, unique ignoring case. These augment automatic isolation.
    /// The list is encoded inside <c>parallelism</c> alongside <c>limit</c> so integer-only readers reject it.
    /// A non-null list requires contract 1.3 or later. Its order affects identity, while scope order determines scheduling
    /// within the exclusive and ordinary groups.
    /// </remarks>
    public IReadOnlyList<string>? ExclusiveTestProjects { get; init; }
}
