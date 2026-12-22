# AppSurface repository Docs host

This is the consuming project used for the AppSurface public docs site. It adds the optional [LikeC4 integration](../ForgeTrust.AppSurface.Docs.LikeC4/README.md) to the normal [AppSurface Docs host](../ForgeTrust.AppSurface.Docs/README.md).

The [host project](https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs.RepositoryHost/ForgeTrust.AppSurface.Docs.RepositoryHost.csproj) registers two independent models.

| Markdown project key | Model directory | Start here |
| --- | --- | --- |
| `appsurface` | `concepts/architecture` | [AppSurface architecture](../../concepts/architecture.md) |
| `razorwire` | `Web/ForgeTrust.RazorWire/Docs` | [RazorWire architecture](../ForgeTrust.RazorWire/Docs/architecture.md) |

To extend a guide, edit the relevant `.c4` file, then [embed its named view](../ForgeTrust.AppSurface.Docs.LikeC4/README.md#embed-a-named-view) beside the decision it explains. Keep view IDs stable across edits and check the captions with JavaScript disabled.

From the repository root, run the consuming project through the [AppSurface Docs CLI](../../Cli/ForgeTrust.AppSurface.Cli/README.md). A supported Node.js and npm are required to build the LikeC4 assets.

```bash
repo_host=Web/ForgeTrust.AppSurface.Docs.RepositoryHost/ForgeTrust.AppSurface.Docs.RepositoryHost.csproj
appsurface docs likec4 build --project "$repo_host"
AppSurfaceDocs__Source__RepositoryRoot="$PWD" appsurface docs preview --project "$repo_host"
AppSurfaceDocs__Source__RepositoryRoot="$PWD" appsurface docs export --project "$repo_host" --strict --output dist/docs
```

The app reads the repository location from `AppSurfaceDocs:Source:RepositoryRoot` so a process started from published output can still harvest the source checkout. The generated viewer assets travel with the published app. Use project-backed export to include the viewer in an exact Docs archive.
