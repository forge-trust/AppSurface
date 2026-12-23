using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using static ForgeTrust.AppSurface.Testing.TestPathUtils;

// protects: actual supervised startup and stop in a mixed AppHost.
// fails_when: the package starts an undeclared workload or a dependent crosses a failed gate.
// no_claim: this friend assembly is a local experiment, not a public registration contract.
var input = await JsonSerializer.DeserializeAsync<FixtureInput>(Console.OpenStandardInput()) ?? throw new InvalidDataException();
var root = input.Root;
var execution = new AppSurfaceKeycloakSupervisedOptions
{
    LeaseRoot = PathUnder(root, "leases"),
    RunRoot = PathUnder(root, "runs"),
    LocalSeedTimeout = TimeSpan.FromSeconds(input.Scenario == "timeout" ? 3 : 30)
};
if (input.RecoverOwner is { } owner)
{
    var recovery = await AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(execution, input.Volume, owner);
    return recovery.Cleared && !recovery.WorkloadsStarted ? 0 : 1;
}

var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
{
    Args = [],
    DisableDashboard = true,
    ProjectDirectory = input.Case
});
builder.Services.AddSingleton<IHostLifetime, ControlledLifetime>();
builder.Services.AddLogging(logging => logging.ClearProviders());
var admin = builder.AddParameter("admin-name", () => "proof-admin");
var password = builder.AddParameter("admin-password", () => input.Admin, secret: true);
var client = builder.AddParameter("client-password", () => input.Client, secret: true);
var user = builder.AddParameter("user-password", () => input.User, secret: true);
var database = builder.AddParameter("db-password", () => input.Database, secret: true);
var reader = builder.AddParameter("reader-password", () => input.Reader, secret: true);
var run = builder.AddAppSurfaceKeycloak("identity", admin, password, new() { ClientSecret = client }, options =>
{
    options.Realm = "sample";
    options.ClientId = "sample-web";
    options.CallbackPath = "/signin-oidc";
    options.SignedOutCallbackPath = "/signout-callback-oidc";
    options.KeycloakPort = input.KeycloakPort;
    options.WebProofPort = input.WebPort;
    options.ClientMode = KeycloakClientMode.Confidential;
    options.PersistentVolumeName = input.Volume;
    options.RequireIdentitySeed = true;
    options.SeededUsers.Clear();
    options.SupervisedExecution = execution;
    options.Mappers.Add(new("managed-role", "fixture_role", "viewer"));
}).SupervisedRun!;

AppSurfaceKeycloakSupervisedWorkload DatabaseStep(string name, string step) =>
    new(name, PathUnder(input.Payload, "database", "bin", "Release", "net10.0"), "Database.dll", [])
    {
        Environment = ImmutableDictionary<string, string>.Empty.Add("FIXTURE_STEP", step),
        PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty
            .Add("DatabasePassword", database).Add("ReaderPassword", reader)
    };
run.WithSeed(DatabaseStep("migration", input.Scenario switch
{
    "fail" => "fail",
    "timeout" or "cancel" => "timeout",
    _ => "migrate"
}));

run.WithPublicInputs(new Dictionary<string, string> { ["SeedMode"] = input.Scenario == "seed-failure" ? "fail" : "success" });
run.WithSeed(new("identity-seed", PathUnder(input.Payload, "seed", "bin", "Release", "net10.0"), "MixedSeed.dll",
    ["/proof/public/config.json", "/proof/private/input.json", "/proof/state/seed-result.json"])
{
    PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty
        .Add("AdminUsername", admin).Add("AdminPassword", password).Add("UserPassword", user)
});
run.WithSeed(DatabaseStep("subject-map", input.Scenario is "restart" or "recovered" ? "verify-map" : "map"));
run.WithWeb(new("real-web", PathUnder(input.Payload, "web", "bin", "Release", "net10.0"), "MixedWeb.dll", ["/proof/public/config.json"]));

if (input.Scenario == "reject")
    builder.AddContainer("app-postgres", "postgres", "16.16").WithImageSHA256(SupervisedPostgresDependency.Digest);
else
    run.ComposePostgres();

void Record(string name, string value) => File.WriteAllText(PathUnder(input.Case, name), value);
Record("owner", run.OwnerId);
run.LifecycleObservation = async (phase, ct) =>
{
    Record("phase-" + phase, "observed");
    if (phase is "worker-completed" or "seeds-completed")
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        while (!File.Exists(PathUnder(input.Case, phase + ".release"))) await Task.Delay(50, deadline.Token);
    }
};
run.BeforeCleanObservation = async ct =>
{
    var docker = new SupervisedDocker(execution.DockerEndpoint);
    var ids = await docker.RunAsync(ct, "ps", "-aq", "--no-trunc", "--filter", "label=appsurface.run=" + run.OwnerId);
    if (ids.Length == 0 || (await docker.AttachmentsAsync(input.Volume + "-pg", ct)).Length != 0)
        throw new InvalidDataException();
    var states = await docker.RunAsync(ct, ["inspect", "--format", "{{.State.Status}} {{.State.Pid}}", .. ids.Split('\n')]);
    if (states.Split('\n').Any(state => state != "exited 0")
        || !Directory.Exists(PathUnder(run.RunDirectory, "private-postgres"))) throw new InvalidDataException();
    Record("preclean", states);
};
run.InjectUnverifiedStop = input.Scenario == "uncertain";
using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(4));
using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    cancellation.Cancel();
});
var result = await run.RunAsync(builder.Build(), cancellation.Token);
Record("result.json", JsonSerializer.Serialize(result));
return result.ExitCode;

/// <summary>Local driver inputs. Credentials travel only over the child's private stdin.</summary>
sealed record FixtureInput(string Root, string Case, string Payload, string Volume, int KeycloakPort, int WebPort,
    string Scenario, string Admin, string Client, string User, string Database, string Reader, string? RecoverOwner);

/// <summary>The driver requests one measured shutdown through RunAsync using SIGTERM.</summary>
sealed class ControlledLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
