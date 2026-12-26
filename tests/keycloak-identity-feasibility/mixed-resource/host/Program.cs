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
// no_claim: local source compilation does not qualify a published package or an arbitrary project graph.
var input = await JsonSerializer.DeserializeAsync<FixtureInput>(Console.OpenStandardInput()) ?? throw new InvalidDataException();
var root = input.Root;
var execution = new AppSurfaceKeycloakSupervisedOptions
{
    LeaseRoot = PathUnder(root, "leases"),
    RunRoot = PathUnder(root, "runs"),
    // CompleteAsync starts at launch. Allow startup and the full 25-second observer wait before the SQL fault.
    LocalSeedTimeout = TimeSpan.FromSeconds(input.Scenario == "timeout" ? 40 : 60)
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
        Environment = ImmutableDictionary<string, string>.Empty.Add("FIXTURE_STEP", step)
    };

run.WithPublicInputs(new Dictionary<string, string> { ["SeedMode"] = input.Scenario == "seed-failure" ? "fail" : "success" });
run.WithPostgres(new()
{
    DatabaseName = "school_portal",
    DataVolume = input.CreatorOwnerId is { } creator
        ? AppSurfaceKeycloakPostgresVolume.Reuse(input.Volume + "-pg", creator)
        : AppSurfaceKeycloakPostgresVolume.Create(input.Volume + "-pg"),
    DatabasePassword = database,
    ReaderPassword = reader,
    Migration = DatabaseStep("migration", input.Scenario switch
    {
        "fail" => "fail",
        "timeout" or "cancel" => "timeout",
        _ => "migrate"
    }),
    IdentitySeed = new("identity-seed", PathUnder(input.Payload, "seed", "bin", "Release", "net10.0"), "MixedSeed.dll",
        ["/proof/public/config.json", "/proof/private/input.json", "/proof/state/seed-result.json"])
    {
        PrivateInputs = ImmutableDictionary<string, IResourceBuilder<ParameterResource>>.Empty
            .Add("AdminUsername", admin).Add("AdminPassword", password).Add("UserPassword", user)
    },
    SubjectMapping = DatabaseStep("subject-map", input.Scenario switch
    {
        "restart" or "recovered" => "verify-map",
        "map-failure" => "map-failure",
        _ => "map"
    }),
    Web = new("real-web", PathUnder(input.Payload, "web", "bin", "Release", "net10.0"), "MixedWeb.dll", ["/proof/public/config.json"])
});

if (input.Scenario == "reject") builder.AddContainer("unrelated", "postgres", "16.16");

void Record(string name, string value) => File.WriteAllText(PathUnder(input.Case, name), value);
Record("owner.pending", run.OwnerId);
File.Move(PathUnder(input.Case, "owner.pending"), PathUnder(input.Case, "owner"));
#if INSTRUMENTED
// Intent is observed before Docker create, including attempts whose containers are removed during stop.
var intents = new List<string>();
run.LifecycleObservation = (phase, _) =>
{
    if (phase is "migration-intent" or "real-web-intent") intents.Add(phase);
    return Task.CompletedTask;
};
if (input.Scenario == "observed") run.BeforeCleanObservation = async ct =>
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
#endif
using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(4));
using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    cancellation.Cancel();
});
var completion = run.RunAsync(builder.Build(), cancellation.Token);
while (!completion.IsCompleted && run.DiagnosticCode == "Pending")
    await Task.WhenAny(completion, Task.Delay(50));
if (run.DiagnosticCode == "Ready") Record("phase-ready", run.OwnerId);
var result = await completion;
#if INSTRUMENTED
Record("launch-intents.json", JsonSerializer.Serialize(new { run.OwnerId, Intents = intents }));
#endif
Record("result.json", JsonSerializer.Serialize(result));
return result.ExitCode;

/// <summary>Local driver inputs. Credentials travel only over the child's private stdin.</summary>
sealed record FixtureInput(string Root, string Case, string Payload, string Volume, int KeycloakPort, int WebPort,
    string Scenario, string Admin, string Client, string User, string Database, string Reader, string? RecoverOwner, string? CreatorOwnerId);

/// <summary>The driver requests one measured shutdown through RunAsync using SIGTERM.</summary>
sealed class ControlledLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
