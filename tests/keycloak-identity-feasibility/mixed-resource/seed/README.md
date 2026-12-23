# Mixed-resource identity seed

This executable is an internal test fixture for the mixed-resource Aspire graph. It links the existing [supervised seed](../../supervised-seed/Program.cs), [receipt and identity contract](../../SeedReceipt.cs), and [pinned transport](../../SupervisedFixtureTransport.cs) directly. The project has no additional package references or seed implementation. It uses the repository's SDK and central package settings, and disables the restore lockfile for this fixture.

## Build and invocation

From the repository root, use the shared developer caches for a normal local build.

```sh
. ~/.config/developer-caches/env.sh
dotnet build tests/keycloak-identity-feasibility/mixed-resource/seed/MixedSeed.csproj -c Release
```

The graph launches the resulting `MixedSeed.dll` with exactly three arguments, in this order.

```sh
dotnet MixedSeed.dll /proof/public/config.json /proof/private/input.json /proof/state/seed-result.json
```

The command above illustrates the container paths. A local invocation needs matching synthetic files, a writable receipt directory, and the isolated fixture's Keycloak endpoint. The public configuration declares the fixture identity, run ID, loopback Keycloak address and pinned certificate. The private input supplies the synthetic administrator and user credentials. Keep credentials out of logs and public configuration. The seed reads the worker receipt from `workerReceiptPath`, which defaults to `/proof/state/worker-result.json`.

The worker receipt must contain the JSON boolean `true` at `result.Ready` before the seed contacts Keycloak. A successful seed writes the receipt to the third argument and exits zero. The caller should wait for that exit and validate the receipt before starting the web workload. The injected `fail` seed mode writes a failure receipt and exits 31. An incorrect argument count exits 64, other failures exit 32 with a stage diagnostic, and cancellation exits 124. The seed has a 25-second cancellation budget and the HTTP client has an 8-second timeout.

## Test cards

### Linked fixture build

- **protects** — The mixed graph compiles the same seed, receipt contract and transport as the supervised fixture.
- **fails_when** — A linked source is missing, no longer compiles for .NET 10, or introduces a warning treated as an error.
- **no_claim** — A successful build alone does not establish runtime startup order or connectivity.

### Required worker receipt

- **protects** — The seed rejects missing, malformed or non-ready worker results before making an Admin API request.
- **fails_when** — An absent receipt, a missing `result.Ready`, or a value other than JSON `true` permits seed work. The [Docker-free receipt regression](../../verify-supervised-seed-receipt.py) exercises the shared seed source.
- **no_claim** — The receipt check does not establish worker provenance or prove that the worker used the intended network.

### Required identity seed

- **protects** — With synthetic inputs, the seed creates or preserves the expected user, sets its password, verifies the `viewer` role and records the subject. A required failure has a nonzero exit.
- **fails_when** — The existing user has unexpected attributes, the role cannot be verified, or the graph starts the web workload after a failed seed.
- **no_claim** — The seed does not prove a web login, token validation, or the full combined replay. Those require the graph and the corresponding integration checks.

### Pinned transport

- **protects** — Admin requests use the shared loopback transport with certificate pinning and redirects disabled.
- **fails_when** — A request to an unapproved authority or a certificate that fails the pin, name or validity checks is accepted.
- **no_claim** — The transport alone does not prove that the Aspire resources are private or that shutdown completed.

Use only test-owned resources and synthetic credentials. The graph owns the finite process lifecycle, startup barriers, private connectivity checks and shutdown observations. This fixture carries no public API or release commitment.
