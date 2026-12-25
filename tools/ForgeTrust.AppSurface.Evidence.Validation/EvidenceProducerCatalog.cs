using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Owns the producer ids and the closed declarations that this tool implements.</summary>
/// <remarks>
/// Both the policy-backed <see cref="RepositoryEvidenceWorkflow"/> and the claim-free <see cref="PackageRecipeWorkflow"/>
/// read declarations from here. A policy entry must equal its declaration exactly, so changing a value here also requires
/// a matching change to <c>.github/evidence.policy.json</c>.
/// </remarks>
internal static class EvidenceProducerCatalog
{
    /// <summary>The published-CLI storage journey.</summary>
    internal const string PackedStorageId = "packed-storage";

    /// <summary>The installed-package consumer journey.</summary>
    internal const string InstalledConsumerId = "installed-consumer";

    /// <summary>The repository-wide coverage producer; it closes the aggregate and patch gates for the whole solution.</summary>
    internal const string SolutionCoverageId = "solution-coverage";

    /// <summary>The package manifest, generated documentation and archive checks.</summary>
    internal const string PackageChecksId = "package-checks";

    /// <summary>The native coverage fan-in journey. Only package recipes run it; repository policy cannot select it.</summary>
    internal const string NativeFanInId = "native-fan-in";

    /// <summary>Gets the fixed producers that a conservative repository profile must retain.</summary>
    internal static IReadOnlyList<string> RepositoryIds { get; } =
        [PackedStorageId, InstalledConsumerId, SolutionCoverageId, PackageChecksId];

    /// <summary>Whether every producer is supported by the local archive's verification contract.</summary>
    /// <param name="profile">The resolved local profile.</param>
    /// <returns>False for test producers and any other producer outside the repository's closed set.</returns>
    internal static bool AllowsLocalArchiveReuse(EvidenceProfile profile) => profile.Producers.All(producer =>
        ScopedCoverageProducer.IsScoped(producer)
        || (producer.Id is SolutionCoverageId or PackageChecksId
            && producer.Kind == "repository-validation")
        || (producer.Id is PackedStorageId or InstalledConsumerId
            && producer.Kind == "native-validation"));

    /// <summary>
    /// Returns the declaration this tool implements for a policy producer: the closed fixed declaration for a fixed id,
    /// or, for a <c>scoped-</c> coverage producer, the canonical scoped declaration of its own projects and sources.
    /// </summary>
    /// <param name="producer">The policy declaration to match.</param>
    /// <returns>The declaration the policy entry must equal exactly.</returns>
    /// <exception cref="ArgumentException">The id is neither a fixed producer nor a scoped coverage producer.</exception>
    internal static EvidenceProducerDeclaration ExpectedDeclaration(EvidenceProducerDeclaration producer) =>
        ScopedCoverageProducer.IsScoped(producer)
            ? ScopedCoverageProducer.Declaration(producer.Id, producer.CoverageScope!)
            : Declaration(producer.Id);

    /// <summary>Returns the closed declaration implemented by each fixed repository producer.</summary>
    /// <param name="id">One of <see cref="RepositoryIds"/>.</param>
    /// <returns>The fixed declaration.</returns>
    /// <exception cref="ArgumentException">The id is unknown, or is <see cref="NativeFanInId"/>, which repository policy cannot select.</exception>
    internal static EvidenceProducerDeclaration Declaration(string id) => id switch
    {
        PackedStorageId => NativeJourney(id, 600,
            ["storage/published-cli@1", "storage/byte-preservation@1", "storage/explicit-retirement@1"], transcript: true),
        InstalledConsumerId => NativeJourney(id, 1800,
            ["consumer/package-identity@1", "consumer/executed-tests@1", "consumer/coverage-gate@1", "consumer/source-integrity@1"]),
        SolutionCoverageId => new(id, "repository-validation", "1.0.0", [],
            ["coverage/solution-complete@1", "coverage/thresholds@1"],
            [new("result", "proof", "application/json", true, 1024 * 1024),
                new("transcript", "proof", "application/json", true, 16 * 1024 * 1024),
                new("aggregate-gate", "proof", "application/json", true, 2 * 1024 * 1024),
                new("patch-gate", "proof", "application/json", false, 2 * 1024 * 1024)], 5400,
            SolutionCoverageProducer.GateRequirements),
        PackageChecksId => new(id, "repository-validation", "1.0.0", [],
            ["package/manifest@1", "package/generated-docs@1", "package/archives-and-consumers@1"],
            [new("result", "proof", "application/json", true, 1024 * 1024),
                new("transcript", "proof", "application/json", true, 16 * 1024 * 1024),
                new("package-manifest", "proof", "application/json", true, 2 * 1024 * 1024),
                new("package-report", "proof", "text/markdown", true, 2 * 1024 * 1024)], 3600),
        _ => throw new ArgumentException("Unsupported repository evidence producer."),
    };

    /// <summary>Returns the fan-in journey that a package recipe adds when the caller supplies a fan-in request.</summary>
    internal static EvidenceProducerDeclaration NativeFanInDeclaration() =>
        NativeJourney(NativeFanInId, 300, ["coverage/verified-native-fan-in@1"]);

    /// <summary>Declares a native journey with bounded proof artifacts and an optional command transcript.</summary>
    private static EvidenceProducerDeclaration NativeJourney(string id, int timeout, string[] assertions, bool transcript = false) =>
        new(id, "native-validation", "1.0.0", [], assertions,
            transcript ? [new("result", "proof", "application/json", true, 1024 * 1024), new("transcript", "proof", "application/json", true, 16 * 1024 * 1024)]
                : [new("result", "proof", "application/json", true, 1024 * 1024)], timeout);
}
