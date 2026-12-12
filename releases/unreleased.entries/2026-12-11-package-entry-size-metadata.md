<!-- appsurface:unreleased-entry section="included" -->

- Package validation now rejects a required package entry whose contents do not match the size and
  CRC-32 checksum declared in the archive. Before this, .NET 10.0.16 and later could read an entry
  with an understated size as shorter data instead of failing. See
  [Tailwind artifact provenance](../../docs/tailwind-artifact-provenance.md).
