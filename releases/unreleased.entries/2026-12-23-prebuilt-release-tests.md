<!-- appsurface:unreleased-entry section="taking-shape" -->

- The [protected Release test pilot](../../guides/evidencehost-cookbook.md#protected-release-test-pilot)
  lets a Linux ARM64 worker build once and run fresh, filtered tests against the verified output.
  Upgrade all [Evidence contract readers](../../Evidence/ForgeTrust.AppSurface.Evidence.Contracts/README.md#protected-test-build-contract)
  before opting in. Existing string project paths keep the ordinary restore and build.
