# AppSurface repository Docs host

This is the consuming project used for the AppSurface public docs site. It adds the optional [LikeC4 integration](../ForgeTrust.AppSurface.Docs.LikeC4/README.md) to the normal [AppSurface Docs host](../ForgeTrust.AppSurface.Docs/README.md). Its first model is the [RazorWire architecture guide](../ForgeTrust.RazorWire/Docs/architecture.md).

From the repository root, run the consuming project through the [AppSurface Docs CLI](../../Cli/ForgeTrust.AppSurface.Cli/README.md). A supported Node.js and npm are required to build the LikeC4 assets.

```bash
repo_host=Web/ForgeTrust.AppSurface.Docs.RepositoryHost/ForgeTrust.AppSurface.Docs.RepositoryHost.csproj
appsurface docs likec4 build --project "$repo_host"
AppSurfaceDocs__Source__RepositoryRoot="$PWD" appsurface docs preview --project "$repo_host"
AppSurfaceDocs__Source__RepositoryRoot="$PWD" appsurface docs export --project "$repo_host" --strict --output dist/docs
```

The app reads the repository location from `AppSurfaceDocs:Source:RepositoryRoot` so a process started from published output can still harvest the source checkout. The generated viewer assets travel with the published app. Use project-backed export to include the viewer in an exact Docs archive.
