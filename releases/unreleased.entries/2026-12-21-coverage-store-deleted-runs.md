<!-- appsurface:unreleased-entry section="included" -->

- Coverage commands now drop a run from the [coverage store](../../guides/coverage-storage.md#deleted-runs) when its
  output directory was deleted or replaced. Before, those runs stayed registered forever. Every run slowed down as the
  registry grew, and once it reached 16 MiB or 10,000 runs, no new run was registered. A full store now recovers on the
  next coverage run, and `appsurface coverage storage maintain` previews what would be dropped. Archived and pinned
  runs, and runs on unreadable or unmounted paths, are kept.
