<!-- appsurface:unreleased-entry section="included" -->

- AppSurface's own pull requests and `--operation local` runs now use scoped patch coverage for changes confined to a leaf package or a single test project. Only the affected test projects run, instead of the full solution and the three-OS native matrix. Every push to `main` still runs the repository-wide gate through the new `--full-coverage true` validator option. [Scoped patch coverage routes](https://github.com/forge-trust/AppSurface/blob/main/tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#scoped-patch-coverage-routes)
