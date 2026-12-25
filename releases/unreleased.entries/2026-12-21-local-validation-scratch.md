<!-- appsurface:unreleased-entry section="included" -->

- **Local validation runs up to four fresh checks concurrently across worktrees.** The [validator queue](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#machine-wide-local-validation) starts later runs in ticket order as capacity and disk space allow. Planning and verified reuse remain available. Use `task evidence:plan` to inspect retained scratch and follow the reported recovery steps after a crash.
