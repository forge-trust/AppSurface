using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>
/// The one valid <c>test</c> producer policy the planner tests start from, so a new required field is added once.
/// </summary>
/// <remarks>
/// A test changes the part it is about with a <c>with</c> expression on <see cref="CreateProducer"/>. Use these for
/// planner and contract tests of the <c>test</c> producer kind; a test of another kind builds its own declaration.
/// </remarks>
internal static class TestProducerPolicyFixtures
{
    /// <summary>The project path the default producer declares.</summary>
    public const string ProjectPath = "tests/Tooling.Tests/Tooling.Tests.csproj";

    /// <summary>The receipt artifact slot a <c>test</c> producer must declare, with the given size limit.</summary>
    public static EvidenceArtifactSlot ReceiptSlot(long maximumBytes) =>
        new(EvidenceTestProducerContract.ReceiptSlotLogicalName, "test", EvidenceTestProducerContract.ReceiptMediaType, true, maximumBytes);

    /// <summary>A valid producer for <paramref name="projects"/>, or for <see cref="ProjectPath"/> when none is given.</summary>
    public static EvidenceProducerDeclaration CreateProducer(params EvidenceTestProject[] projects) =>
        new("release-tooling-tests", EvidenceTestProducerContract.Kind, "1.0.0", [], [EvidenceTestProducerContract.AssertionId], [ReceiptSlot(65536)], 900)
        {
            Test = new EvidenceTestDeclaration(projects.Length == 0 ? [new EvidenceTestProject(ProjectPath)] : projects),
        };

    /// <summary>A one-profile policy whose only obligation is satisfied by <paramref name="producer"/>.</summary>
    public static EvidencePolicy CreatePolicy(EvidenceProducerDeclaration producer) => new(
        "sample",
        "1",
        "tests",
        [
            new EvidenceProfile(
                "tests",
                EvidenceProfileScope.Targeted,
                [],
                [producer],
                [new EvidenceObligation("tests-complete", "tooling", "Selected tests ran and passed.", [producer.Id], EvidenceTestProducerContract.AssertionId)]),
        ],
        []);

    /// <summary>Resolves the policy for <paramref name="producer"/> against one changed path.</summary>
    public static EvidencePlan Resolve(EvidenceProducerDeclaration producer) =>
        new EvidencePlanner().Resolve(CreatePolicy(producer), [new NormalizedDiffPath("scripts/build.sh")]);

    /// <summary>Asserts that validating the policy for <paramref name="producer"/> fails with <paramref name="code"/>.</summary>
    public static void AssertCode(EvidenceProducerDeclaration producer, string code, string messageOrActionFragment)
    {
        var exception = Assert.Throws<EvidencePlanningException>(() => EvidencePlanner.ValidatePolicy(CreatePolicy(producer)));

        Assert.Equal(code, exception.Code);
        Assert.Contains(messageOrActionFragment, exception.Message + " " + exception.Fix, StringComparison.Ordinal);
    }
}
