<!-- appsurface:unreleased-entry section="included" -->

- Pull requests that change shared build inputs now run the [filesystem path check](../../CONTRIBUTING.md#git-aware-pull-request-check) with a compiler-hosted [Roslyn analyzer](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#distributed-path-checks) for compatible projects. The final comparison combines all compiler owners in both Debug and Release. Contributors can still reproduce it locally with one command.
