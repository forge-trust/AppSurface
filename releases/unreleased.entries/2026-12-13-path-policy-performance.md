<!-- appsurface:unreleased-entry section="included" -->

- The [pull request path check](../../CONTRIBUTING.md#git-aware-pull-request-check) now shares dependency builds across compatible projects and runs Debug and Release in parallel. It preserves each caller’s framework selection and project reference properties, including overrides from build targets that only appear after restore. The same improvements apply to local `path-policy` runs.
- The [path check](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#repository-filesystem-path-policy) honors automatic MSBuild response files and rescans affected projects when only a nested include changes, regardless of its file extension.
