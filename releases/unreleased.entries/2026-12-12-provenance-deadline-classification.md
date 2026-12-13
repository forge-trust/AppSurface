<!-- appsurface:unreleased-entry section="included" -->

- Coverage provenance no longer mistakes an expired Git probe deadline for a canceled command on a busy host. Both
  probes now rely on the one shared 500 ms deadline instead of a second timer that could fire first. The limit and the
  retained provenance are unchanged.
  [Coverage storage provenance](../../guides/coverage-storage.md)
