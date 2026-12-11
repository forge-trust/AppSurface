<!-- appsurface:unreleased-entry section="included" -->

- Package validation now rejects a required package entry whose declared size is too small for the
  data stored in the archive. The check runs before the entry is read, so every .NET 10 runtime patch
  gives the same result. Before this, .NET 10.0.16 and later read such an entry as shorter data
  instead of failing. See [Tailwind artifact provenance](../../docs/tailwind-artifact-provenance.md).
