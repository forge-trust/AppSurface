<!-- appsurface:unreleased-entry section="included" -->

- [Coverage fan-in](../../guides/coverage-fan-in.md) runs fewer Git commands when checking
  a checkout and its submodules. It reads each submodule's commit and root together and
  still rechecks the source before publishing evidence.
