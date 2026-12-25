using Aspire.Hosting;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;
using ForgeTrust.AppSurface.Testing;

// protects=ordinary non-friend registration of the complete adopted graph without resolving any secrets
// fails_when=the profile drifts, a dependency cannot register or registration touches the volume or credentials
// no_claim=real image verification, lease, Docker, operator authorization, SQL, browser or NuGet provenance
var root = AppContext.BaseDirectory;
var bindings = new CombinedBindings(Unavailable, Unavailable, Unavailable, Unavailable, Unavailable, Unavailable);
var input = new CombinedRun(root, root, "controlled-keycloak", 8443, 8081, root, root, root, null);
foreach (var creator in new[] { null, new string('a', 32) })
{
    var request = input with { DatabaseCreator = creator, WebPort = creator is null ? 8081 : 5000 };
    var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
    {
        Args = TestHostDefaults.GenericArguments(),
        DisableDashboard = true,
        ProjectDirectory = root
    });
    var projection = IntegratedHost.CheckRegistration(builder, request, bindings);
    var options = new AppSurfaceKeycloakOptions();
    IntegratedHost.Configure(options, request, new(), null);
    var desired = options.CreateDesiredConfiguration();
    var count = creator is null ? 7 : 5;
    if (!projection.RequireClientSecret || projection.Authority != "https://localhost:8443/realms/skoolit"
        || projection.ClientId != "skoolit-web" || desired.ClientMode != KeycloakClientMode.Confidential
        || !options.RequireIdentitySeed || options.SeededUsers.Count != 0 || options.PersistentVolumeName != input.Volume
        || desired.WebOrigins.Length != count || desired.RedirectUris.Length != count
        || desired.PostLogoutRedirectUris.Length != count
        || desired.Mappers is not [{ UserAttribute: "skoolit_app_user_id", Claim: "appsurface.subject_id" },
        { SessionNote: "identity_provider", Claim: "identity_provider" }]
        || desired.IdentityProviders is not [{ Alias: "google", ClientId: "synthetic-proof-client" }]
        || !new[] { "migration", "identity-seed", "subject-map", "real-web" }
            .All(name => builder.Resources.Count(resource => resource.Name == name) == 1))
        throw new InvalidDataException("Public supervised graph changed.");
}
Console.WriteLine("Controlled confidential registration passed for PostgreSQL creation and reuse.");

static string Unavailable() => throw new InvalidOperationException("Registration resolved a secret.");
