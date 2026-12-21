using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Runs a fixed build check that has no changed-path or package journey requirement.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("validate-tests", Description = "Run and verify a named repository test suite under EvidenceHost.")]
internal sealed partial class ValidateTestsCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets one of the named test suites embedded in the validator.</summary>
    [CommandOption("suite", Validators = [typeof(NonblankOptionValidator)], Description = "config-contract, keycloak-theme or durable-transport.")]
    public required string Suite { get; set; }

    /// <summary>Gets or sets the fresh location for the plan, JUnit report, receipt and manifest.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh output directory.")]
    public required string Output { get; set; }

    /// <summary>Runs SDK commands for the producer. Tests can supply a controlled SDK response.</summary>
    internal Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> RunCommand { get; init; }
        = new EvidenceCommandRunner().RunAsync;

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var settings = new RepositoryCheckSettings(Directory.GetCurrentDirectory(), DotnetHost.Resolve(null),
            ValidationInputs.FreshOutput(Output));
        await RunAsync(Suite, settings, RunCommand, cancellationToken);
        console.Output.WriteLine($"Verified {Suite} evidence at {settings.OutputDirectory}.");
        return 0;
    }

    /// <summary>Resolves a named profile without fabricating a diff. Requires a fresh output and a trusted checkout.</summary>
    internal static async Task RunAsync(string suite, RepositoryCheckSettings settings,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> command, CancellationToken token)
    {
        if (suite is not (RepositoryTestProducer.ConfigId or RepositoryTestProducer.KeycloakId or RepositoryTestProducer.TransportId))
            throw new ValidationUsageException("--suite must be config-contract, keycloak-theme or durable-transport.");
        var profile = RepositoryTestProducer.AddTo(new(suite, EvidenceProfileScope.Targeted, [], [], []), suite);
        var policy = new EvidencePolicy("appsurface-build-tests", "1", suite, [profile], []);
        var plan = new EvidencePlanner().ResolveProfile(policy, suite);
        var root = settings.OutputDirectory;
        var artifacts = PathUtils.PathUnder(root, RepositoryEvidenceOutputLayout.ArtifactsDirectoryName);
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(root, RepositoryEvidenceOutputLayout.PlanFileName),
            EvidenceCanonicalJson.Serialize(plan), token);
        await using var host = EvidenceHostBootstrap.Create(plan, registration =>
            registration.AddProducer(new RepositoryTestProducer(suite, settings, command)),
            new EvidenceHostOptions(ArtifactDirectory: artifacts));
        var manifest = await host.RunAsync(cancellationToken: token);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(root, RepositoryEvidenceOutputLayout.ManifestFileName),
            EvidenceCanonicalJson.Serialize(manifest), CancellationToken.None);
        await RepositoryEvidenceWorkflow.VerifyAsync(plan, manifest, artifacts, token);
    }
}
