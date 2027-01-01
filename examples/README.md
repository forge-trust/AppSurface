# Examples

This directory contains sample applications that use **ForgeTrust.AppSurface**.

For configuration portability, start with the [logical-key proof](config-key-contract/README.md).
It checks identity, precedence, collisions, audit sources, mapping, and migration
against all four built-in providers without credentials.

- [RazorWire brochure starter](razorwire-brochure-starter/README.md) – a package-only MVC field-notes site that proves the smallest practical RazorWire and static-export path without source project references, Tailwind, or a delivery endpoint.
- [Auth ASP.NET Core bridge example](auth-aspnetcore-bridge/README.md) – proves an ASP.NET Core host-owned auth stack can flow named policy results into AppSurface auth contracts.
- [Auth ASP.NET Core DevAuth example](auth-aspnetcore-dev-auth/README.md) – retains the responsive selectable persona marker and pairs an in-process host regression with a staged real-loopback verifier that distinguishes build, child-process, Kestrel-readiness, and DevAuth HTTP failures while retaining only bounded safe evidence.
- [Auth Aspire Keycloak AppHost proof](auth-aspire-keycloak-apphost/README.md) – starts real local Keycloak for AppSurface OIDC proof without making runtime web apps reference Keycloak packages, including a finite #782 completion-gate feasibility spike before the web proof starts.
- [Keycloak Alpine recovery](auth-keycloak-recovery/README.md) – export a candidate, back up protected history and verify the original image and rebuilt context offline on a fresh worker.
- [Auth Web/RazorWire proof](auth-web-razorwire-proof/README.md) – shows a browser-first proof that one ASP.NET Core policy drives both a Minimal API response and a RazorWire-facing state.
- [Aspire AppHost example](aspire-apphost/README.md) – shows local Aspire AppHost composition with AppSurface profiles and reusable Aspire components.
- [Trusted EvidenceHost](evidencehost-trusted/README.md) – runs a release asset check only when the supplied plan and execution context match the protected workflow.
- [Native Aspire deployment example](aspire-deployment-apphost/README.md) – publishes deterministic GCP migration-job artifacts and exposes read-only parity through native Aspire pipeline commands.
- [Console app example](console-app/README.md) – shows how to build a simple console application using [CliFx](https://github.com/Tyrrrz/CliFx) for command definitions.
- [LocalSecrets example](local-secrets/README.md) – shows how to set one local development secret, resolve it through AppSurface Config, and inspect diagnostics without printing the value.
- [File declared secret references](file-secret-references/README.md) – runs the typed `Secret<T>` golden path through disabled, exact environment rescue, enabled Google success, and fail-closed missing-secret scenarios without network access.
- [Remote-to-local secret materialization guide](../Config/ForgeTrust.AppSurface.Config.LocalSecrets/docs/materialize-remote-secrets-for-local-testing.md) – shows how an IAM-authorized developer can clone one pinned Google Secret Manager version into a named local namespace for integration testing without exposing it to the terminal.
- [Web app example](web-app/README.md) – demonstrates starting a minimal ASP.NET Core web application.
- [Web error-page proof](web-error-pages/README.md) – verifies AppSurface Web browser status pages, production exception pages, and API-friendly non-HTML behavior.
- [Tenant theme selection proof](tenant-theme-selection/README.md) – demonstrates host-owned selection of sealed theme pairs from already-authorized context and why tenant cache isolation cannot use a reusable pair id.
- [Web PWA runtime foundation proof](web-pwa-install/README.md) – demonstrates AppSurface Web install metadata, independent accessible application badging, combined offline and push-worker behavior, explicit browser registration, optional protected Web Push subscription and sender proof, server-known push-readiness posture, development diagnostics, and CLI verification.
- [Config validation example](config-validation/README.md) – shows scalar validation on a strongly typed config wrapper and the startup failure shape.
- [Flow approval local example](flow-approval-local/README.md) – shows a typed flow that waits for an approval event and resumes through the in-memory runner.
- [Flow generated authoring example](flow-generated-authoring/README.md) – shows generated outcome cases, typed input/output ports, inferred and explicit graph mapping, and generated lowering into the in-memory runner.
- [Durable PostgreSQL proof](durable-postgresql/README.md) – exercises the public-preview provider, ordered schema and epoch setup, Work/Flow/Schedule boundaries, and explicit worker-host opt-in locally; it is a proof surface, not production operations guidance.
- [Durable external activation host](durable-external-activation/README.md) – provides an executable PostgreSQL 16.16 first start with four restricted roles, explicit schema and epoch setup, CLI Work acceptance, pre-heartbeat probe behavior, an authenticated empty wake, persisted-result inspection, and the activation telemetry proof.
- [Product readiness lab](product-readiness-lab/README.md) – runs a report-first local evaluator that composes AppSurface Web, Auth.AspNetCore, Flow, DurableTask-facing host-shape guidance, Aspire, and Postgres product-state proof. Its paired AppHost `verify` profile starts local Postgres and requires the product-state row to become `proven-locally`.

---
[🏠 Back to Root](../README.md)
