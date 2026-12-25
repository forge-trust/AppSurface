# Supervised real web and seed fixtures

These are isolated local proof fixtures for the supervised candidate documented in
[`docs/supervised-keycloak-execution.md`](../../../docs/supervised-keycloak-execution.md). Their pinned
macOS ARM64 AppHost/Linux ARM64 Docker profile is provisional and fixture-scoped. The neutral and Skoolit-shaped
configurations are synthetic replay inputs: they do not show a real consumer, real external provider, or tunnel
adopting the package. Both Keycloak packages remain publication-held.

These standalone programs exercise the existing AppSurface Keycloak credential reference and AppSurface OIDC adapter
against the pinned local Keycloak 26.7.2 realm. The parent composition copies each `Program.cs` outside the checkout,
renders the role's project template there with extracted package assemblies, and compiles against the .NET shared
framework with an empty package cache and no package feeds. The focused verifiers render the same templates in their
own temporary directories with the references required by each check.

The [supervised AppHost](../normal-supervised-apphost/Program.cs) and [web fixture](Program.cs)
use the [test configuration reload default](../../../CONTRIBUTING.md#test-host-configuration) when started directly.
Both load JSON once unless the invocation sets `DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE`.
The web fixture also honors `ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE`.
The fixtures read these choices before creating their builders and keep their own protocol arguments separate.

The public configuration is a PascalCase JSON object shared by both programs. The web accepts one argument, the
configuration path. The seed accepts three arguments in order: public configuration path, private input path, and
sanitized receipt path. The configuration contains `Authority`, `AdminAuthority`, `ClientId`, `Realm`, `Username`, `ExpectedRunId`,
`KeycloakHost`, `KeycloakPort`, `CertificatePath`, `ReferencePath`, `WebBaseAddress`, `ListenUrl`, `SeedReceiptPath`,
`WorkerReceiptPath`, `SeedMode`, `ClientMode`, `CallbackPath`, and `SignedOutCallbackPath`. The worker receipt
defaults to `/proof/state/worker-result.json`. The seed mode defaults to `success`; failure and drift modes belong
to the separate adversarial proof cases. `AdminAuthority` is `https://localhost:<KeycloakPort>/realms/<realm>`,
including when `Authority` uses the public tunnel issuer. `Authority` is the logical issuer. The web validates its host
and port while connecting through loopback on `KeycloakPort`. The seed uses `AdminAuthority` for the local Admin API.
Each fixture permits only its configured issuer and a synthetic `seeded-user`.
The confidential web fixture admits 1 to 16,384 bytes of reference JSON, matching the worker's byte limit.
It rejects a short read or trailing bytes before deserializing the reference and resolving the credential.
Run the [Docker-free reference boundary regression](../verify-supervised-web-reference.py) with the pinned SDK
and the successful composition preparation receipt. The verifier stages and checks the package libraries from the
receipt's extracted assembly and worker inventories, using the same inputs as the composition build.

```sh
python3 -B tests/keycloak-identity-feasibility/verify-supervised-web-reference.py \
  --dotnet /path/to/dotnet --composition-preparation /path/to/evidence/receipt.json
```

| Fixture | Realm and client | Mode | Callbacks |
| --- | --- | --- | --- |
| Composition | `sample`, `sample-web` | Confidential | `/signin-oidc`, `/signout-callback-oidc` |
| Neutral | `appsurface-dev`, `appsurface-web` | Public | `/signin-appsurface-oidc`, `/signout-callback-appsurface-oidc` |
| Skoolit configuration | `skoolit`, `skoolit-web` | Confidential | `/signin-oidc`, `/signout-callback-oidc` |

The private seed input carries `AdminUsername`, `AdminPassword`, and `UserPassword`. The synthetic username is fixed
in the fixture. Older fixture transports may include the same username explicitly. The input is read from
the seed-only mount and is never copied to argv, environment variables, receipts, or output. A seed requires a real
worker receipt with the JSON boolean `true` at `result.Ready`. In `fail` mode it writes
`{"createdOrPreserved":false,"expectedSubject":null,"code":"InjectedRequiredSeedFailure"}` and exits 31 before
requesting an Admin API token or looking up or mutating users. In `success` mode it creates the synthetic user when
absent, preserves only the exact synthetic fixture user on a retry, sets the private password, idempotently assigns
the `viewer` realm role, verifies the resulting user and role, writes a lowercamelcase receipt, and exits 0. Invalid
arguments return 64, cancellation returns 124, and other failures return 32 with only a generic stage and exception
type in diagnostics.

The Skoolit seed also declares the single-valued, admin-only `skoolit_app_user_id` profile attribute, reads its value back,
and records the expected synthetic application subject. The web verifies the validated issuer and Keycloak subject
against the seed receipt and checks the projected `appsurface.subject_id` against that synthetic subject.

Each web validates the seed receipt. The confidential web also validates the metadata-only
`KeycloakClientCredentialReference` against the configured run, issuer, and client. During startup the web reads the
credential into memory for `OpenIdConnectOptions.ClientSecret`. The public web requires a null reference path and
uses PKCE without a client secret. Both use the AppSurface cookie and OpenID Connect handlers with authorization
code flow and `SaveTokens` disabled.

The web exposes anonymous `GET /state` with `authenticated`, `subject`, `roles`, `name`, and the application-subject
match boolean. `GET /login` starts
the actual OIDC challenge; `GET /logout` signs out through the cookie and OIDC handlers; `/` is a small browser page;
and `/proof` requires authentication and checks the seeded subject. The seed Admin API disables proxies and redirects
and accepts only the configured localhost endpoint. OIDC backchannels preserve the configured logical issuer for TLS
validation while connecting through loopback on `KeycloakPort`. Both require the mounted leaf certificate's exact
SHA-256 pin, valid dates, and matching hostname. SIGTERM/SIGINT stop both fixtures so the supervisor can own
the bounded 30-second teardown.

The [combined #888 replay](../../../docs/plans/issue-888-keycloak-identity-readiness.md#feasibility-results) also exercises the
exact local Skoolit tunnel-shaped origins. `PublicWebOrigin` selects the fixture's HTTPS application origin.
The copied browser harness maps that exact host and the declared authority to run-owned loopback ports through a
local CONNECT proxy. It terminates application TLS with its own temporary certificate and pins both fixture
certificates in Chromium. The web and seed keep separate transport rules. OIDC backchannel requests preserve the
declared issuer and SNI over loopback, and the seed always addresses `https://localhost:<KeycloakPort>` for
administration. The test-only web accepts the public application host from the proxy, with its loopback HTTP
`/state` endpoint available to the startup observer.

For the isolated theme fixture, the driver sends the browser harness a `ThemeEdit` object with `CssPath`,
`InitialMarker`, and `EditedMarker`. The path points to the staged stylesheet beneath the private theme
directory, and the distinct markers identify the before and after CSS comments. The browser verifies the path,
finds the matching stylesheet on the exact authority, fetches it before and after writing the edit, and records
only the assertions. The driver independently verifies the edited file, read-only mount, and unchanged container
identity. Replay archived inputs with their matching browser harness.
