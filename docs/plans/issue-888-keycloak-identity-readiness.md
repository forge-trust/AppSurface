# Keycloak identity readiness for local AppHosts

[AppSurface #888](https://github.com/forge-trust/AppSurface/issues/888) follows the approved Approach B design. A finite Aspire-free worker verifies the managed identity configuration. The Aspire adapter owns the local lifecycle and uses the same protected client capture for the worker and the web app. The required seed owns application identities and completes before the adapter launches the web app. The adoption proof compares managed state after seeding and before releasing web startup.

The November 15 lifecycle experiment found that the supported Aspire stop result could not establish that arbitrary host-project descendants had stopped. Andrew approved the package-supervised boundary for the seed and web workloads with the original 30-second stop bound and stop-before-clean requirement. The [supervised execution guide](../supervised-keycloak-execution.md) describes the resulting contract and its limits.

## Recorded concerns

| Item | Decision and obligation |
| --- | --- |
| R3-1 | Keep reconciliation execution internal to the Aspire-free Keycloak library and its coordinated friend assemblies. The public declarations and capture API have their own contracts. |
| R3-2 | Require typed administrator bindings for configured generic reconciliation. Preserve the default disposable public-client path. Recovery resolves no administrator credentials. |
| R3-3 | The recorded concerns were regenerated from the completed design review. The original verdict remains in the local feasibility archive. |
| R3-4 | Run guarded recovery before graph construction, using the exact expected owner. A successful one-shot request clears its verified marker and exits with `workloads_started=false`. A stale or uncertain request fails closed. |
| R3-5 | Capture the confidential-client credential once per run and deliver the same protected value to the worker and real web app. Verify custody with packaged components and real login. |
| R3-6 | A privileged seed must respect the managed-field contract. The [adoption proof](../supervised-keycloak-execution.md#defaults-and-constraints) checks managed state after seeding through an independent read-only observer. Maintainer and consumer acceptance of the seed contract is required before API commitment. |
| R3-7 | Apply `AllowedEnvironmentNames` during local registration. Preserve the default local policy and the refusal in Aspire Publish mode. |

Andrew is the named AppSurface maintainer, Skoolit consumer maintainer, and release owner. The [design approval](../designs/issue-888-keycloak-identity-readiness.md) and supervised-boundary decision above cover planning. Record each subsequent decision separately, with role, date, reviewed source and fixture, objections and disposition. Resolve objections before API commitment.

## Outstanding decisions after [#956](https://github.com/forge-trust/AppSurface/pull/956)

| Decision to review against the integrated candidate | Maintainer | Consumer owner |
| --- | --- | --- |
| Accept exclusive ownership by local daemon ID and physical volume across aliases, worktrees **and realms**, amending the original realm-specific key. Retain the shared stop deadline and [guarded recovery](../supervised-keycloak-execution.md#shutdown-and-guarded-recovery). | Pending | Pending |
| Accept the [local registration policy](../supervised-keycloak-execution.md#register-and-run), typed bindings, supervised overload and migration guidance. Document breaking Run/environment restrictions and what legacy callers must change. | Pending | Pending |
| Review [volume reuse](../supervised-keycloak-execution.md#legacy-volume-migration) separately from explicit [realm adoption](https://github.com/forge-trust/AppSurface/issues/1008), including backup, drift and interrupted transitions. | Pending | Pending |
| Accept privileged host seeds as trusted. Require independent reads after the worker and after the seed, before releasing web startup. A drift control must keep web blocked. | Pending | Pending |
| Agree on the [platform and workload boundary](../supervised-keycloak-execution.md#candidate-boundary), including the qualified image, mixed graph and unsupported combinations. | Pending | Pending |

Release-owner authorization remains **pending**. Use the [combined acceptance checklist](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/package-consumer/README.md) for the evidence inventory, package-only consumer and release sequence. [Downstream adoption and CI](https://github.com/forge-trust/skoolit/issues/608) remain independent.

## Proof gates

- Use pinned versions and source-bound receipts. The supported local qualification target is a macOS ARM64 AppHost and a Linux ARM64 Docker runtime. Qualify both coverage producers and the existing full solution aggregate and applicable patch thresholds. The local gate uses the complete repository evidence selection on one host.
- Build and execute the extracted worker and package consumers outside the checkout with an empty NuGet cache at runtime and no checkout mount or fallback. Verify the package closure, public capture, and real seed-plus-OIDC behavior. Include neutral and Skoolit configuration fixtures, routed tunnel login/logout, required-seed and managed-field failure controls, and compatible local theme behavior.
- Require a nonzero terminal status for required-gate failures. Confirm stopped ownership independently before cleanup and within the 30-second bound. Preserve the active record if verification fails. Recovery checks exact daemon, host and owner incarnation, volume identity, stopped workload inventory, and unchanged marker bytes before clearing.
- Preserve existing volume state across qualified legacy reuse, including Keycloak-created UID 1000 H2 data, the exact volume name, and seeded identities. Changed-volume, changed-marker, live-owner, and ambiguous migration controls must fail closed.
- Keep the bounded worker reconciliation and retry contract, post-seed readback, protected credential custody, local usage policy, and package publication holds from the approved plan.

## Feasibility results

These runs established the boundary for the named fixtures. Run the same proofs at the final draft commit and retain their source-bound records separately.

| Area | Observed result |
| --- | --- |
| Extracted packages and browser qualification | At `37f3346d24b4e1196c4063b8f7c7d1101ff38bfa`, the cold, neutral, Skoolit-configured, routed tunnel, and legacy UID 1000 groups passed 19 cases, 744 fixture checks, 10 real Chromium journeys, and 270 browser checks. All groups recorded an empty runtime NuGet cache and verified stopped ownership before cleanup. The longest observed stop was 15.36 seconds. |
| Cold first use | The same run observed login at 20.68 seconds and login/logout at 30.16 seconds after AppHost launch. This clock starts with a prepared local toolchain and packages. |
| Linux ARM64 worker | All 29 worker tests passed on the pinned .NET 10.0.402 Linux ARM64 SDK at the same source commit. |
| Legacy volume | Keycloak created the H2 data as UID 1000. The precisely named volume retained UID:GID `1000:0` ownership and seeded identities through the two login/logout paths. |
| Live theme and tunnel | The earlier November 22 combined replay observed a served live theme edit on the same Keycloak container and a real routed Chromium login/logout. The November 26 replay refreshed the routed browser result at the stated candidate. |
| Failure and recovery | The supervised AppHost-loss and post-seed experiments verified owner fencing and teardown, rejection of managed drift before web launch, and guarded unchanged-volume/marker recovery. Changed volume or marker, uncertain launch, and missing owner acknowledgement retained state. |
| Public capture and worker closure | The public consumer called `CaptureAsync` from the extracted pure package. The archive retains the capture, signed fixture, and recursive worker closure proofs. |

The local archive `tracked-feasibility-37f3346d.tar.gz` preserves 293 original tracked feasibility and decision files byte-for-byte at the historical commit, with SHA-256 `f42cfec075d3eeb4b217c74a4680ea3488a7d58f27f4fa9847dbc2d1d4acc7ee`. Raw runtime receipts, package archives, prepared inputs, and failed-run diagnostics are kept with the local runs. The [replay README](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/README.md) identifies the current checked-in drivers and test entry points.
