<!-- appsurface:unreleased-entry section="included" -->

- Evidence coverage producers now report each test as it finishes. Before, a passing project printed nothing until
  its summary, so the 10-minute no-progress watchdog ended any project whose tests took longer than that in total.
  A project that finishes no test for 10 minutes is still stopped. See the
  [coverage producer's time limits](../../Evidence/ForgeTrust.AppSurface.Evidence.Cli/README.md#incomplete-profiles-are-not-complete-evidence)
  and [`coverage run` hang diagnostics](../../Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-hang-diagnostics).
