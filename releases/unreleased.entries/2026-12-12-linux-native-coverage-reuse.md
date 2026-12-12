<!-- appsurface:unreleased-entry section="included" -->

- Pull requests that need native coverage no longer run the Linux native tests twice. The build workflow takes the
  Linux capture from the full solution collection; Windows and macOS still run their own native lanes.
  [Linux capture from solution collection](../../guides/coverage-fan-in.md#linux-capture-from-solution-collection)
