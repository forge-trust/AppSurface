<!-- appsurface:unreleased-entry section="included" -->

- Maintainers can use "Re-run failed jobs" on the build workflow without repeating coverage jobs that passed.
  Full coverage collection also has a 90-minute job limit, because healthy runs were being cancelled at 60 minutes.
  [Rerunning failed coverage jobs](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#rerunning-failed-coverage-jobs)
