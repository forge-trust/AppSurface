<!-- appsurface:unreleased-entry section="included" -->

- [Local package checks](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#shared-validation-cache)
  reuse NuGet's global packages folder for locked public dependencies across worktrees.
  Package installation and cold-cache tests keep their isolated restores.
