<!-- appsurface:unreleased-entry section="included" -->

- Short-lived legacy and named Docs hosts now cancel active harvests, discard queued rebuilds, and drain their
  own snapshot refreshes before releasing runtime resources. Custom harvesters can participate by observing the
  supplied cancellation token. [Docs host lifetime](../../Web/ForgeTrust.AppSurface.Docs/README.md#harvest-and-host-lifetime)
- Concrete `Memo` now supports explicit refresh groups and commit receipts for consumers that manage their own
  shutdown. Scoped drains wait for the selected group's background refreshes. [Caching API guide](../../Caching/ForgeTrust.AppSurface.Caching/README.md#explicit-refresh-scopes)
