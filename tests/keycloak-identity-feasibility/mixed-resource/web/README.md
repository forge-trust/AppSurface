# Mixed-resource web proof

This is the private web payload for the [mixed-resource fixture](../host/MixedHost.csproj). It links the existing
[supervised web](../../supervised-web/README.md) with `MIXED_RESOURCE` enabled. It uses the AppSurface OIDC adapter,
the pure Keycloak project, and Npgsql. It has no Aspire reference or public registration API. The ordinary supervised
web build retains its existing behavior.

After `/proof` verifies the seed identity, the mixed build reads the issuer and subject from the authenticated
ticket's `supervised.validated-issuer` and `supervised.validated-subject` properties. It accepts exactly one row in
`public.app_subjects(issuer text, subject text, app_id text)` with the same issuer and subject and the exact
application subject selected by the public fixture profile. The sample profile uses `mixed-resource-app-user` and
the Skoolit profile uses its declared application subject. The query uses parameters and `C` collation for exact text
comparison. The database owner creates the table with a unique `(issuer, subject)` key and grants `portal_reader`
SELECT on the table.

The web requires `PGDATABASE`, supplied by the [mixed AppHost](../host/Program.cs) as `school_portal`. An absent value or the `postgres` fallback
fails closed. It connects through `/var/run/postgresql` on port 5432 to that explicitly selected database as
`portal_reader`. Only the reader password is mounted at `/proof/database/password`. The file is UTF-8, at most 4,096
bytes, with an optional terminal newline. Other whitespace is preserved. Connections are unpooled, connection and
command timeouts are three seconds, and the whole lookup has a five-second cancellation deadline. Missing or invalid
credentials, database errors, absent or duplicate rows, mismatched IDs, and cancellation all deny the proof. No
exception messages, connection strings, passwords, or query values are logged. The socket is private to the fixture
and PostgreSQL must require password authentication on it. The expected application subject is read from the mounted
`/proof/public/config.json` profile, allowing the existing Skoolit fixture profile as well as the sample profile.

## Focused checks

Build the web payload in Release and run the isolated in-memory checks with the repository's shared caches.

```sh
. "$HOME/.config/developer-caches/env.sh"
dotnet build tests/keycloak-identity-feasibility/mixed-resource/web/MixedWeb.csproj -c Release
dotnet run --project tests/keycloak-identity-feasibility/mixed-resource/web/checks/MixedWeb.Checks.csproj -c Release
```

| `protects` | `fails_when` | `no_claim` |
| --- | --- | --- |
| Validated ticket properties drive the lookup | An unauthenticated or incomplete ticket reaches the lookup, or claims replace the stored identity | These checks do not validate an OIDC token |
| The application mapping is exact and fail-closed | A missing, differently cased, or padded app ID, an exception, or cancellation grants the proof | The in-memory checks do not establish PostgreSQL connectivity |
| The mixed payload links the supervised web with an opt-in hook | The mixed Release build fails or the ordinary web behavior changes | A build alone does not prove startup ordering, socket isolation, or shutdown |

The [host fixture](../host/Program.cs) owns the startup, connectivity, and shutdown evidence. Keep its database
mapping and reader grants in sync with this contract. The fixture remains provisional and does not establish a
public API or release readiness.
