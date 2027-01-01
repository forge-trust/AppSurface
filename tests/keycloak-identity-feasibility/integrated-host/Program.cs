using System.Text.Json;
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
    // Stock registration has no mounted theme. Check the entire projection with the reviewed theme name.
    if (creator is null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(ReviewedProfile.Initial()),
            JsonSerializer.SerializeToElement(desired with { LoginThemeName = "harbor" })))
        throw new InvalidDataException("Initial declaration differs from the operator fixture.");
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
CheckImageComparison();
Console.WriteLine("Controlled confidential registration and synthetic image comparison passed.");

static string Unavailable() => throw new InvalidOperationException("Registration resolved a secret.");

// protects=the independent image review and exact display reference before releasing registration
// fails_when=changed inspection, reference, ordered layers, policy or repair identities pass comparison
// no_claim=real image capture, inspection, trusted history, authorization or server launch
static void CheckImageComparison()
{
    var manifest = "sha256:" + new string('a', 64);
    var config = "sha256:" + new string('b', 64);
    // Check the documented display name independently of the driver's comparison.
    var reference = "registry.example/harbor/keycloak:26.8.4@" + manifest;
    var inspection = new string('c', 64);
    var image = new KeycloakInspectionImage(manifest, config, "linux/arm64", [manifest, config]);
    var repair = new { OriginalSha256 = "original", PristineSha256 = "pristine", DerivedSha256 = "derived" };
    var reviewed = JsonSerializer.SerializeToElement(new
    {
        inspectionSha256 = inspection,
        image,
        repair,
        policyDigest = "capture",
        updatePolicySha256 = "update"
    });
    var observed = new { owner = "excluded", image, repair, policyDigest = "capture", updatePolicySha256 = "update" };
    var registration = JsonSerializer.SerializeToElement(observed);
    IntegratedDriver.RequireImageReview(reviewed, registration, inspection, reference);
    Reject(registration, inspection, "registry.example/other/keycloak:26.8.4@" + manifest);
    Reject(registration, new string('d', 64), reference);
    Reject(registration, inspection, reference.Replace(manifest, config, StringComparison.Ordinal));
    Reject(JsonSerializer.SerializeToElement(observed with { image = image with { DiffIds = [config, manifest] } }), inspection, reference);
    Reject(JsonSerializer.SerializeToElement(observed with { policyDigest = "update" }), inspection, reference);
    Reject(JsonSerializer.SerializeToElement(observed with { repair = repair with { DerivedSha256 = "pristine" } }), inspection, reference);
    var staleReference = "registry.example/harbor/keycloak:26.8.2@" + manifest;
    Reject(registration, inspection, staleReference);

    void Reject(JsonElement changed, string hash, string label)
    {
        try
        {
            IntegratedDriver.RequireImageReview(reviewed, changed, hash, label);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidDataException("Substituted launch input passed comparison.");
    }
}
