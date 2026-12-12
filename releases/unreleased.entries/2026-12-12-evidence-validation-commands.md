<!-- appsurface:unreleased-entry section="migration-watch" -->

- **Repository validation uses named commands.** Contributors who run the [AppSurface validation tool](../../tools/ForgeTrust.AppSurface.Evidence.Validation/README.md#commands-and-exit-codes) now put the command first: replace `--operation local` with `local`, and replace the bare `--package` mode with `package-recipe --package`. Each command has its own `--help`, and unknown, missing or invalid options are named and return exit code `2`. Published packages are not affected.
