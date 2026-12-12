<!-- appsurface:unreleased-entry section="included" -->

- Maintainers can use "Re-run failed jobs" on the build workflow without repeating coverage jobs that passed.
  Full coverage collection and the native coverage lanes now have 85-minute job limits, because healthy
  collection runs were being cancelled at 60 minutes.
  [Rerunning failed coverage jobs](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#rerunning-failed-coverage-jobs)
