<!-- appsurface:unreleased-entry section="included" -->

- [Repository validation](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#ci-collection-overlap-and-scheduling)
  now runs overlapping checks once through EvidenceHost. Solution and native coverage use at most two
  concurrent test hosts on each existing runner, including when one project owns the runner.
