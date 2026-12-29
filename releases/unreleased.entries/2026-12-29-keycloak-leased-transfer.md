<!-- appsurface:unreleased-entry section="taking-shape" -->

- You can now [rehearse a Keycloak realm transfer](https://github.com/forge-trust/AppSurface/blob/main/tests/keycloak-identity-feasibility/integrated-host/README.md)
  with synthetic data on macOS ARM64. Before writing to the test realm, the rehearsal acquires the test
  volume lease, verifies an isolated restore of the JSON backup and consumes a simulated one-use approval.
  At registration, the AppHost checks the inspected image inputs against the review. Live migration and
  release remain pending.
