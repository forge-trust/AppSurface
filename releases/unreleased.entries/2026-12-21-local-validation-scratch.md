<!-- appsurface:unreleased-entry section="included" -->

- **Local validation checks disk space before starting a fresh run.** The [repository validator](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#retained-workspaces-and-disk-pressure) defers new work when a checkout retains at least 2.5 GiB of scratch or the volume has less than 6 GiB free. Run `task evidence:plan` to inspect retained workspaces. Interrupted runs keep their evidence for recovery, and a matching verified pass can still be reused.
