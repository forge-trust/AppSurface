<!-- appsurface:unreleased-entry section="included" -->

- The [repository evidence collector](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#ci-comparison-revisions)
  now reports the pull request target separately from the merge base and tested head. Planning stops
  when Git finds multiple merge bases, matching the path policy check. The
  [native CI report](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#reading-the-native-verification-report)
  shows the verified result for that lane, including unmet obligations and cleanup failures.
