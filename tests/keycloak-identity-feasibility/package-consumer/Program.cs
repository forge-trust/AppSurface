using System.Text.Json;
using ForgeTrust.AppSurface.Auth.Aspire.Keycloak;
using ForgeTrust.AppSurface.Auth.Keycloak;

// protects=public API and defaults in an ordinary PackageReference consumer
// fails_when=validation, the public projection or the declaration drifts
// no_claim=supervised registration, live Keycloak or confidential credential custody
if (!int.TryParse(Environment.GetEnvironmentVariable("FIXTURE_PORT"), out var port))
{
    return 64;
}

var options = new AppSurfaceKeycloakOptions { KeycloakPort = port };
var desired = options.CreateDesiredConfiguration();
desired.Validate();
var projection = options.CreateConfigurationProjection();
if (desired.ClientMode != KeycloakClientMode.Public || !desired.IdentityProviders.IsEmpty
    || desired.AllowPublicDowngrade || projection.RequireClientSecret
    || projection.Authority != desired.Authority.AbsoluteUri || projection.ClientId != desired.ClientId
    || projection.CallbackPath != desired.RedirectUris.Single().AbsolutePath
    || projection.SignedOutCallbackPath != desired.PostLogoutRedirectUris.Single().AbsolutePath)
{
    return 1;
}

// Test-only input for the private worker protocol. A real AppHost delegates this to the adapter.
System.Console.WriteLine(JsonSerializer.Serialize(new
{
    desired.Realm,
    desired.ClientId,
    Authority = desired.Authority.AbsoluteUri,
    Confidential = false,
    desired.AllowPublicDowngrade,
    desired.RedirectUris,
    desired.PostLogoutRedirectUris,
    WebOrigins = desired.WebOrigins.Select(origin => origin.GetLeftPart(UriPartial.Authority)),
    desired.Mappers,
    Brokers = desired.IdentityProviders,
    RemoveMappers = desired.RemovedMapperNames,
    RemoveBrokers = desired.RemovedIdentityProviderAliases
}));
return 0;
