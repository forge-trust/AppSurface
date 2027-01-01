<!-- appsurface:unreleased-entry section="migration-watch" -->

- The [supervised Keycloak security profile](../../docs/supervised-keycloak-execution.md#defaults-and-constraints)
  now targets [Keycloak 26.8.4](https://www.keycloak.org/2026/12/keycloak-2684-released), superseding the
  26.8.2 candidate affected by [CVE-2026-127227](https://github.com/advisories/GHSA-rhfc-r2wr-85hh).
  Review new image and policy digests per platform before use. Preserve existing acceptance history.
  The stock fixture is unchanged. Native qualification and package publication remain pending.
