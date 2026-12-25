<!-- appsurface:unreleased-entry section="included" -->

- Pull requests now run the [filesystem path check](../../CONTRIBUTING.md#git-aware-pull-request-check) during the [shared Release build](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#shared-release-build). The check requires a compiler owner for every tracked C# file and compares findings against the Git merge base. Debug-only branches are outside its scope.
