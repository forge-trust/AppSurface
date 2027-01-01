# Keycloak identity configuration contract

The pure [Keycloak identity configuration types](../Auth/ForgeTrust.AppSurface.Auth.Keycloak/KeycloakDesiredConfiguration.cs) describe non-secret realm and client identity state for a supported local AppHost run. They provide a stable desired-state snapshot for validation and reconciliation. They do not expose Keycloak administrator operations, manage application accounts, or authorize a production realm mutation. For Aspire resource wiring and the existing local proof workflow, see the [Keycloak Aspire package guide](../Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/README.md).

## Define one run's identity

Construct a [KeycloakDesiredConfiguration](../Auth/ForgeTrust.AppSurface.Auth.Keycloak/KeycloakDesiredConfiguration.cs) with an explicit client mode and initialized immutable arrays. Public mode preserves the existing public-client shape; confidential mode requires its client secret through a separate protected adapter binding. No secret belongs in this record or in any mapper, provider label, URI, or diagnostic.

```csharp
using System.Collections.Immutable;
using ForgeTrust.AppSurface.Auth.Keycloak;

var identity = new KeycloakDesiredConfiguration(
    Realm: "sample",
    ClientId: "sample-web",
    Authority: new Uri("https://localhost:8443/realms/sample"),
    ClientMode: KeycloakClientMode.Public,
    RedirectUris: [new Uri("http://localhost:5000/signin-oidc")],
    PostLogoutRedirectUris: [new Uri("http://localhost:5000/signout-callback-oidc")],
    WebOrigins: [new Uri("http://localhost:5000/")],
    Mappers: [],
    IdentityProviders: [],
    RemovedMapperNames: [],
    RemovedIdentityProviderAliases: []);

identity.Validate();
```

`Validate()` runs synchronously without contacting Keycloak, resolving parameters, or creating realm files. The issuer, browser callbacks, and web origins must use absolute URIs. The reconciliation core's validator checks the declaration's semantics. Invalid declarations produce a generic `ArgumentException` with no declaration values in the message. Validation covers the declaration's local shape and supported bounds. Server readiness and successful login require runtime verification.

The record and its nested values are immutable: URI objects, strings, `ImmutableArray<T>`, and the mapper/provider records do not expose mutable state. Use a `with` copy to describe a changed run. Default, uninitialized `ImmutableArray<T>` values are invalid; use `[]` for an intentional empty mapper, provider, origin, or removal list. Redirect and post-logout lists must each contain at least one URI. Projection writes the issuer and callback URIs using `Uri.AbsoluteUri`, preserving their escaped path representation for Keycloak matching, and writes web origins as `Uri.GetLeftPart(UriPartial.Authority)`, which drops any trailing slash or path from an origin. Duplicate checks use ordinal string equality for redirect URIs, post-logout URIs, web origins, mapper names, provider aliases, and explicit removal names. `ApprovedHttpsOrigins` are shape-checked and bounded but repeated entries are accepted.

## Client and issuer rules

`Realm` and the application `ClientId` are required identifiers containing 1–128 ASCII letters, digits, hyphens, underscores, or periods. `Authority` must be an HTTPS issuer whose path is exactly `/realms/{Realm}`. A loopback issuer is accepted for local use. A non-loopback issuer must match one of the exact `ApprovedHttpsOrigins`.

Callback URIs must be absolute and unique. HTTP is limited to loopback; HTTPS callbacks must match an approved origin when they are not loopback. Callback URIs cannot contain a wildcard, query, fragment, or user information. `WebOrigins` are exact origins rather than callback paths and follow the same loopback-or-approved-origin rule. Wildcard origins are rejected.

Each approved external origin must be an HTTPS origin on port 443, without a wildcard, path other than `/`, query, fragment, or user information. Up to 32 approved origins are accepted. The optional `TransportOrigin` describes the local worker's administrative HTTP transport, not the public issuer: it must be HTTPS loopback. Set it explicitly when the public issuer is remote and the local worker must connect to Keycloak through a separate loopback endpoint. This configuration does not permit remote administrative transport.

`KeycloakClientMode.Public` and `KeycloakClientMode.Confidential` are explicit choices; the constructor does not guess a mode. The default `AllowPublicDowngrade` value is `false`. Set it to `true` only when intentionally changing an existing confidential client to public. It does not erase dormant server-side credential data. A client mode change is handled as part of a new run, not by a browser request.

## Mappers and Google identity providers

`Mappers` declares generic claim mappings by stable name. At most 128 are accepted. A mapper name is 1–128 trimmed ASCII letters, digits, spaces, hyphens, underscores, or periods. Claim, user-attribute, and session-note identifiers are 1–128 ASCII letters, digits, hyphens, underscores, or periods. The fixed value is limited to 256 characters; do not use it to carry secrets. A mapper may choose a user attribute or a session note, but not both. Mapper names must be unique. Explicit `RemovedMapperNames` use the same name rules, are limited to 128, must be unique, and cannot also appear in `Mappers`.

`IdentityProviders` currently supports Google OpenID Connect only. Each entry has a unique alias using the same 1–128 character identifier rules as `Realm`, a non-secret Google OAuth client ID of 1–512 characters that is not all whitespace and contains no control characters, and an optional display name. A supplied display name must contain 1–128 non-control characters and cannot be blank. At most 16 providers are accepted. The implementation supplies the fixed `openid profile email` scope and `IMPORT` user-sync mode internally; these are not provider-controlled public fields. Google client secrets are bound separately by the local adapter. Provider configuration being observed does not prove Google accepted those credentials or completed a human login. It grants no Gmail, Calendar, or other Google API authorization.

Provider aliases listed in `RemovedIdentityProviderAliases` are explicit removals. Upserts and removals must be disjoint, and at most 16 removals are accepted. Omitting a provider from both lists does not authorize deleting arbitrary provider state. The same rule applies to unmanaged realm and client fields: this declaration owns only the fields it names.

For the built-in `google` provider only, [local reconciliation](../Auth/ForgeTrust.AppSurface.Auth.Keycloak/RealmReconciliation.cs) accepts an omitted `config.issuer` or the exact string `https://accounts.google.com` on Admin API readback. The comparison is ordinal. Explicit null, other JSON types, blanks, casing changes, bare hosts, lookalikes and trailing slashes fail. The keys `authorizationUrl`, `tokenUrl`, `userInfoUrl` and `logoutUrl` must be absent, even if a value is null. Ordinary writes to package-owned providers strip these five fields and reassert the private Google binding. [Adoption of an existing broker](../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/realm-adoption.md) requires a compatible profile before any transfer.

The [Keycloak 26.8.4 Google factory](https://github.com/keycloak/keycloak/blob/26.8.4/services/src/main/java/org/keycloak/social/google/GoogleIdentityProviderFactory.java#L44-L47) supplies the issuer and the [Google configuration](https://github.com/keycloak/keycloak/blob/26.8.4/services/src/main/java/org/keycloak/social/google/GoogleIdentityProviderConfig.java#L65-L70) checks it against the provider constant. The [fresh-realm control](../Auth/ForgeTrust.AppSurface.Auth.Keycloak/docs/realm-adoption.md#local-proof) records the observed behavior on the stock fixture. Preserve the observed presence and exact value across a seed. A switch between omission and the canonical value is still drift. This readback rule leaves application issuer and token validation unchanged.

Mapper and provider removals require the package ownership marker. After an uncertain delete, the worker confirms absence or requires readback of the same owned target before retrying.

The optional `LoginThemeName` is an identifier for the managed login-theme setting selected by the local adapter. It contains no theme files; the adapter owns local theme-file mounting and custody.

## Bounds, defaults, and common mistakes

The validator accepts at most 32 redirect URIs, 32 post-logout URIs, 32 web origins, 32 approved HTTPS origins, 128 mappers, and 16 Google providers. Removal lists use the corresponding mapper/provider caps. The serialized non-secret declaration is limited to 1 MiB. Values are rejected rather than truncated; repeated values in the collections with duplicate checks and conflicting upsert/removal declarations fail validation. Repeated `ApprovedHttpsOrigins` are accepted.

Common pitfalls are passing default immutable arrays, omitting a callback URI, using a remote callback without approving its exact origin, treating an issuer URI as the local administrative transport, and putting a provider secret into a display or claim value. `Validate()` cannot prove the pinned Keycloak version's readback behavior, worker dependency closure, process-level secret custody, browser code exchange, or external-provider acceptance. Those require the separate local lifecycle and package proofs; this contract remains a supported local configuration boundary, not a production identity controller.
