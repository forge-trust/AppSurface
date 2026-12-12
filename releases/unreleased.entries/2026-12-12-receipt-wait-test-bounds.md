<!-- appsurface:unreleased-entry section="included" -->

- Evidence receipt cancellation and corruption tests no longer fail when neighbouring tests occupy every
  thread-pool worker on a loaded runner. Receipt acquisition behavior is unchanged: it still stops waiting on
  cancellation and releases its own reservations. [Evidence validation tool](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development)
