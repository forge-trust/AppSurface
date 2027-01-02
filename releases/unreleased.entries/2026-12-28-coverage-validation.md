<!-- appsurface:unreleased-entry section="included" -->

- [Local validation](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#local-development)
  makes fewer Git calls when checking whether a previous pass can be reused. It still inspects
  unexpected files under `TestResults/` and rechecks the source after packing.
