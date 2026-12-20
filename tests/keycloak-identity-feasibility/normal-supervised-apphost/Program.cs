using System.Collections.Immutable;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Core;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

if (args is not [var root, var launchScenario, "--fixture-credentials-stdin"]) return 64;
var input = JsonSerializer.Deserialize<Input>(File.ReadAllBytes(PathUtils.PathUnder(root, "input.json")))!;
var scenario = input.Scenario;
if (string.IsNullOrWhiteSpace(scenario) || !string.Equals(scenario, launchScenario, StringComparison.Ordinal))
{
    System.Console.Error.WriteLine("The fixture input Scenario must match the AppHost launch scenario.");
    return 64;
}
if (input.HoldForManagedReadback is not { } holdForManagedReadback)
{
    System.Console.Error.WriteLine("HoldForManagedReadback must be explicitly set in the fixture input.");
    return 64;
}
var fixture = SupervisedFixtureIdentity.GetProfile(input.Fixture switch
{
    "sample" => SupervisedFixture.Sample,
    "neutral" => SupervisedFixture.Neutral,
    "skoolit" => SupervisedFixture.Skoolit,
    _ => throw new InvalidDataException("Unknown supervised fixture identity."),
});
var projectDirectory = input.ProjectDirectory is null ? root : Path.GetFullPath(input.ProjectDirectory);
AppSurfaceKeycloakThemeOptions? AcceptanceTheme() => input.ThemeDirectory is null ? null :
    new AppSurfaceKeycloakThemeOptions("acceptance", input.ThemeDirectory,
        AppSurfaceKeycloakImageReference.Parse(input.ThemeImageReference
            ?? throw new InvalidDataException("A pinned theme image reference is required.")))
    { Platform = "linux/arm64" };
var execution = new AppSurfaceKeycloakSupervisedOptions
{
    LeaseRoot = input.LeaseRoot,
    RunRoot = PathUtils.PathUnder(Directory.GetParent(root)!.FullName, "runs")
};
if (Environment.GetEnvironmentVariable("DOCKER_HOST") is { } dockerEndpoint)
    execution.DockerEndpoint = dockerEndpoint;
if (scenario.StartsWith("recover-", StringComparison.Ordinal))
{
    try
    {
        var recovery = scenario is "recover-marker-bytes" or "recover-marker-replaced"
            ? await AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(execution, input.VolumeName, input.ExpectedOwner!, async ct =>
            {
                File.WriteAllText(PathUtils.PathUnder(root, "recovery.preclear.ready"), "stopped-verified");
                while (!File.Exists(PathUtils.PathUnder(root, "recovery.preclear.release"))) await Task.Delay(20, ct);
            })
            : await AppSurfaceKeycloakSupervisedRun.VerifyStoppedAndClearAsync(execution, input.VolumeName, input.ExpectedOwner!);
        File.WriteAllText(PathUtils.PathUnder(root, "recovery.json"), JsonSerializer.Serialize(recovery)); return 0;
    }
    catch (AppSurfaceKeycloakException error) when (error.Code == AppSurfaceKeycloakDiagnosticCodes.RecoveryRejected)
    {
        File.WriteAllText(PathUtils.PathUnder(root, "recovery-rejection.json"), JsonSerializer.Serialize(new { error.Code, error.Message }));
        System.Console.Error.WriteLine($"Recovery rejected. Code: {error.Code}. {error.Message}");
        return 33;
    }
}
// The replay runs outside the checkout. Its protocol arguments never go to the Aspire host.
var environment = new EnvironmentVariablesConfigurationProvider();
environment.Load();
string[] hostArgs = environment.TryGet("DOTNET_hostBuilder:reloadConfigOnChange", out _)
    ? [] : ["--hostBuilder:reloadConfigOnChange=false"];
if (scenario == "legacy-name")
{
    var probeBuilder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
    {
        Args = hostArgs,
        DisableDashboard = true,
        ProjectDirectory = projectDirectory,
    });
    var historical = probeBuilder.AddAppSurfaceKeycloak("identity", options =>
    {
        options.KeycloakPort = input.KeycloakPort;
        options.WebProofPort = input.WebPort;
        options.UsePersistentDataVolume = true;
        options.RealmImportDirectory = PathUtils.PathUnder(root, "realm-import");
        options.LoginTheme = AcceptanceTheme();
    });
    var dataMount = historical.Resource.Resource.Annotations
        .OfType<ContainerMountAnnotation>()
        .Single(mount => mount.Target == "/opt/keycloak/data");
    var actualName = dataMount.Source ?? throw new InvalidDataException("Aspire generated an anonymous Keycloak data volume.");
    File.WriteAllText(PathUtils.PathUnder(root, "legacy-name.json"), JsonSerializer.Serialize(new
    {
        volume = actualName,
        importPath = historical.RealmImportFile,
    }));
    return 0;
}
Dictionary<string, string> fixtureInput;
using (var stdin = System.Console.OpenStandardInput())
    fixtureInput = JsonSerializer.Deserialize<Dictionary<string, string>>(stdin)
        ?? throw new InvalidDataException("Missing fixture credentials.");
var legacy = scenario.StartsWith("legacy-", StringComparison.Ordinal);
var neutral = fixture.Kind == SupervisedFixture.Neutral;
var skoolit = fixture.Kind == SupervisedFixture.Skoolit;
var acceptance = fixture.Kind is SupervisedFixture.Neutral or SupervisedFixture.Skoolit;
const string googleAlias = "google";
(bool Declare, bool BindSecret, bool Remove) googleBroker = scenario switch
{
    "skoolit-google" or "post-seed-clean" => (true, true, false),
    "skoolit-google-id-only" => (true, false, false),
    "skoolit-google-secret-only" => (false, true, false),
    "skoolit-google-removed" when skoolit => (false, false, true),
    _ when scenario.StartsWith("drift-", StringComparison.Ordinal) => (true, true, false),
    _ => (false, false, false)
};
var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = hostArgs, DisableDashboard = true, ProjectDirectory = projectDirectory });
builder.Services.AddSingleton<IHostLifetime, ControlledLifetime>();
var user = builder.AddParameter("local-admin-user", () => "proof-admin");
var pass = builder.AddParameter("local-admin-password", () => fixtureInput["admin"], secret: true);
var client = fixture.IsPublicClient ? null
    : builder.AddParameter("local-client", () => fixtureInput["client"], secret: true);
var seedPassword = builder.AddParameter("seed-password", () => fixtureInput["user"], secret: true);
var credentials = new AppSurfaceKeycloakCredentialBindings { ClientSecret = client };
if (googleBroker.BindSecret)
    credentials.IdentityProviderSecrets.Add(googleAlias, builder.AddParameter("proof-broker", () => fixtureInput["broker"], secret: true));
AppSurfaceKeycloakResource wrapper;
try
{
    wrapper = builder.AddAppSurfaceKeycloak("identity", user, pass, credentials, options =>
    {
        options.Realm = fixture.Realm;
        options.ClientId = fixture.ClientId;
        options.CallbackPath = fixture.CallbackPath;
        options.SignedOutCallbackPath = fixture.SignedOutCallbackPath;
        options.KeycloakPort = input.KeycloakPort;
        options.WebProofPort = input.WebPort;
        options.ClientMode = fixture.IsPublicClient ? KeycloakClientMode.Public : KeycloakClientMode.Confidential;
        var usesLegacyGeneratedName = scenario is "legacy-repeat" or "legacy-missing" or "legacy-moved";
        options.PersistentVolumeName = usesLegacyGeneratedName ? null : input.VolumeName;
        options.UsePersistentDataVolume = usesLegacyGeneratedName;
        options.RequireIdentitySeed = true;
        options.SeededUsers.Clear();
        options.SupervisedExecution = execution;
        if (scenario == "skoolit-tunnel")
            options.Authority = new Uri($"{SupervisedFixtureIdentity.TunnelAuthorityOrigin}/realms/{fixture.Realm}");
        if (scenario == "skoolit-unapproved-issuer")
            options.Authority = new Uri("https://unapproved.getskoolit.com/realms/skoolit");
        if (acceptance)
        {
            int[] ports = skoolit ? [input.WebPort, 5000, 5055] : [input.WebPort];
            var origins = (from port in ports.Distinct()
                           from host in new[] { "localhost", "127.0.0.1" }
                           select new Uri($"http://{host}:{port}")).ToList();
            if (skoolit)
            {
                var publicWeb = new Uri(SupervisedFixtureIdentity.TunnelWebOrigin);
                options.ApprovedHttpsOrigins.Add(publicWeb);
                options.ApprovedHttpsOrigins.Add(new Uri(SupervisedFixtureIdentity.TunnelAuthorityOrigin));
                origins.Add(publicWeb);
            }
            foreach (var origin in origins)
            {
                options.WebOrigins.Add(origin);
                options.RedirectUris.Add(new Uri(origin, options.CallbackPath));
                options.PostLogoutRedirectUris.Add(new Uri(origin, options.SignedOutCallbackPath));
            }
            options.LoginTheme = AcceptanceTheme();
        }
        if (skoolit)
        {
            options.Mappers.Add(new("skoolit app user id", SupervisedFixtureIdentity.ApplicationSubjectClaim,
                UserAttribute: SupervisedFixtureIdentity.SkoolitApplicationSubjectAttribute));
            options.Mappers.Add(new("skoolit identity provider alias", "identity_provider", SessionNote: "identity_provider"));
        }
        else if (!neutral) options.Mappers.Add(new("managed-role", "fixture_role", "viewer"));
        if (googleBroker.Remove) options.RemovedIdentityProviderAliases.Add(googleAlias);
        if (googleBroker.Declare) options.IdentityProviders.Add(new(googleAlias, "synthetic-proof-client"));
    });
}
catch (AppSurfaceKeycloakException error) when (
    acceptance && error.Code == "ASKEYC027"
    || scenario == "skoolit-unapproved-issuer" && error.Code == "ASKEYC001")
{
    File.WriteAllText(PathUtils.PathUnder(root, "registration-rejection.json"), JsonSerializer.Serialize(new { error.Code }));
    return 44;
}
var run = wrapper.SupervisedRun!;
run.LifecycleObservation = async (phase, ct) =>
{
    File.WriteAllText(PathUtils.PathUnder(root, "lifecycle-" + phase + ".json"), run.RunDirectory);
    if (holdForManagedReadback && phase is ("worker-completed" or "seeds-completed"))
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var release = PathUtils.PathUnder(root, phase + ".release");
        while (!File.Exists(release)) await Task.Delay(20, deadline.Token);
        if (File.ReadAllText(release) != "unchanged") throw new InvalidDataException("Managed-state acceptance rejected.");
    }
    var target = scenario.StartsWith("loss-", StringComparison.Ordinal) ? scenario[5..] : scenario.StartsWith("cancel-", StringComparison.Ordinal) ? scenario[7..] : null;
    if (target != phase) return;
    File.WriteAllText(PathUtils.PathUnder(root, "phase.ready"), phase);
    while (!File.Exists(PathUtils.PathUnder(root, "phase.release"))) await Task.Delay(20, ct);
};
var publicInputs = new Dictionary<string, string>
{
    ["SeedMode"] = scenario is "seed-failure" or "skoolit-seed-failure" ? "fail"
        : scenario.StartsWith("drift-", StringComparison.Ordinal) ? scenario : "success",
    ["DeclaredPublic"] = scenario == "public-secret" ? fixtureInput["client"] : "safe",
};
if (scenario == "skoolit-tunnel") publicInputs["PublicWebOrigin"] = SupervisedFixtureIdentity.TunnelWebOrigin;
run.WithPublicInputs(publicInputs);
var probeSeed = scenario.EndsWith("required-seed-started", StringComparison.Ordinal) || scenario == "launch-failure";
run.WithSeed(new("required-seed", input.Payload, probeSeed ? "LifecycleProbe.dll" : "SupervisedSeed.dll", probeSeed ? [scenario == "launch-failure" ? "fail" : "hold"] : ["/proof/public/config.json", "/proof/private/input.json", "/proof/state/seed-result.json"])
{
    PrivateInputs = new Dictionary<string, Aspire.Hosting.ApplicationModel.IResourceBuilder<Aspire.Hosting.ApplicationModel.ParameterResource>>
    {{"AdminUsername",user},{"AdminPassword",pass},{"UserPassword",seedPassword}}.ToImmutableDictionary()
});
run.WithWeb(new("real-web", input.Payload, "SupervisedWeb.dll", ["/proof/public/config.json"]));
run.InjectUnverifiedStop = scenario == "uncertain-stop";
run.BeforeCleanObservation = async ct =>
{
    File.WriteAllText(PathUtils.PathUnder(root, "preclean.ready"), run.RunDirectory);
    while (!File.Exists(PathUtils.PathUnder(root, "preclean.release"))) await Task.Delay(30, ct);
};
// The driver polls this path while the AppHost is live. Publish only after closing the complete record.
var registration = PathUtils.PathUnder(root, "registration.json");
var pendingRegistration = Path.ChangeExtension(registration, ".pending");
using (var file = new FileStream(pendingRegistration, FileMode.CreateNew, FileAccess.Write, FileShare.None))
{
    JsonSerializer.Serialize(file, new
    {
        run.OwnerId,
        run.RunDirectory,
        staged = Directory.Exists(run.RunDirectory),
        api = "AddAppSurfaceKeycloak",
    });
}
AtomicFilePublication.Publish(pendingRegistration, registration);
var app = builder.Build();
using var cancel = new CancellationTokenSource();
using var sig = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; cancel.Cancel(); });
var finish = run.RunAsync(app, cancel.Token);
while (!finish.IsCompleted)
{
    if (File.Exists(PathUtils.PathUnder(root, "stop.request"))) { cancel.Cancel(); break; }
    await Task.Delay(50);
}
var result = await finish;
File.WriteAllText(PathUtils.PathUnder(root, "host-result.json"), JsonSerializer.Serialize(result));
return result.ExitCode;

sealed record Input(string LeaseRoot, string VolumeName, int KeycloakPort, int WebPort, string Payload, string? ExpectedOwner,
    string Fixture, string Scenario, string? ProjectDirectory = null, string? ThemeDirectory = null, string? ThemeImageReference = null,
    bool? HoldForManagedReadback = null);
sealed class ControlledLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
