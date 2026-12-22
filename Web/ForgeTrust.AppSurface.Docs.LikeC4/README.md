# AppSurface Docs LikeC4

Embed named views from a checked-in [LikeC4 model](https://likec4.dev/dsl/views/) in [AppSurface Docs](../ForgeTrust.AppSurface.Docs/README.md). The optional package compiles the model and bundles the upstream diagram and sequence viewer.

## Enable LikeC4 in a consuming project

Add `ForgeTrust.AppSurface.Docs.LikeC4` to the ASP.NET Core project that hosts Docs. Use the same AppSurface release for the module and Docs. Configure the source model directory and its project name in MSBuild, then enable the provider for each Docs instance that should render that model. Ordinary Docs deployments can keep their existing package references and instance composition.

The model path is relative to the consuming project. Give it the project key that authors will use in Markdown.

```xml
<ItemGroup>
  <AppSurfaceDocsLikeC4Project Include="Architecture" Name="razorwire" />
</ItemGroup>
```

For a default Docs instance, call `services.AddAppSurfaceDocsLikeC4()` during service registration. For a named instance, call `AddLikeC4` on its instance handle:

```csharp
var architecture = services.AddAppSurfaceDocs("architecture", configuration.GetSection("ArchitectureDocs"));
architecture.AddLikeC4(services);
```

Each enabled instance reads the generated manifest from `appsurface-docs/likec4/manifest.json` in the application output directory by default. To use separate published model sets, configure `ManifestPath` for each enabled instance. Use the same path for that generated manifest in the publishing project.

```text
Configured .NET build or appsurface docs likec4 build
  -> shared MSBuild target compiles the checked-in LikeC4 workspace
  -> pinned toolchain writes the manifest and viewer bundles to app output
  -> selected Docs instance resolves the fence and serves its viewer
```

## Embed a named view

Write a Markdown fence with the configured project name and a view ID from that model. The Markdown body is the caption.

```markdown
:::likec4 razorwire sidebar
Follow the request from the browser to MVC and back to the sidebar.
:::
```

Hover over or tap a linked element, then choose **Navigate to view**. For example, follow **Island** in the [RazorWire overview](../ForgeTrust.RazorWire/Docs/architecture.md) to open the sidebar sequence. Choose **Start** and **Next** to follow the request. A caption remains readable if the viewer cannot load.

The toolbar, canvas, and walkthrough use the [Docs theme](../ForgeTrust.AppSurface.Docs/README.md#theme-pairs-migration) in live pages and static exports. The model still controls element colors and shapes. On narrow pages the controls wrap above the diagram. Use **Zoom In** to read a dense view and **Fit View** to return to the overview. In Diagram and Sequence walkthroughs, drag the right edge of the step list to resize it. The zoom controls stack on the right so they stay within reach.

## Build, preview, and export

A normal build of the configured project generates the assets. Run the same target explicitly with the [AppSurface CLI](../../Cli/ForgeTrust.AppSurface.Cli/README.md#appsurface-docs-likec4-build):

```bash
appsurface docs likec4 build --project ./DocsHost/DocsHost.csproj
appsurface docs preview --project ./DocsHost/DocsHost.csproj
appsurface docs export --project ./DocsHost/DocsHost.csproj --output ./dist/docs --strict
```

The package includes the MSBuild task assembly, its dependency manifest and `buildTransitive/likec4.version`. This file preserves the exact package version, including build metadata that NuGet omits from cache paths. Its path validation uses the shared lexical path utility compiled into the task.

The build host needs Node.js 22.24.0 or newer and compatible npm. The first configured build restores the locked JavaScript dependencies. To prepare a cache for offline builds, run the same build once while connected and keep the prepared cache on a compatible build host. A cache from an incompatible platform or toolchain needs to be prepared again. The deployed host and static archive use generated assets.

Use `AppSurfaceDocsLikeC4ToolchainCacheRoot` to select a durable cache on the build host. Concurrent builds on that host can share it. The default uses the platform cache location for the build user. `AppSurfaceDocsLikeC4NodePath` selects Node.js, and `AppSurfaceDocsLikeC4NpmPath` selects an npm executable or `npm-cli.js`. Relative npm paths containing a directory separator resolve from the consuming project directory. Bare executable and Windows shim names use PATH. A JavaScript filename such as `npm-cli.js` resolves from the consuming project directory. On Windows the standard npm launcher resolves to the JavaScript entry in its npm installation. Use `AppSurfaceDocsLikeC4Enabled=false` to skip generation for a project configuration that does not need diagrams.

LikeC4 resolves the project’s model files before each cache lookup. Shared `.c4` and `.likec4` documents referenced by `include.paths` participate in the fingerprint even outside the model workspace. Keep those directories available on the build host, including during offline builds.

Keep `AppSurfaceDocsLikeC4OutputRoot` and the toolchain cache outside scanned model inputs. The default output under `obj` is excluded from the scan. A conflicting path stops the build with `ASLC4B003` because generating files there would invalidate the model fingerprint.

The generator holds SQLite write transactions in the Node process for the toolchain cache key and the output root. Keep both roots on host-local storage with working SQLite file locks. The persistent lock database files must remain in place while builds run. A paused generator retains its locks, and the operating system releases them when that process exits. After an interruption, the next build holding the same lock removes abandoned staging directories for that output or toolchain. Node 22 may emit an experimental SQLite warning.

Each build registers its immutable generation and manifest snapshot. The output root's manifest.json points to the latest completed generation. The generation contains the manifest and declared viewer assets. Compiler modules and temporary files remain in the staging workspace and are removed after generation. Earlier generations remain available to readers that already received their viewer IDs. Finish builds using the older directory-lock implementation before sharing the same roots with this version.

Live Docs reads the bounded manifest contents when resolving a fence and reuses the parsed snapshot while those contents remain identical. A replacement with the same file size and timestamp is detected. A browser can fetch a viewer from the current or immediately preceding published snapshot of that Docs instance. Keep both generations on disk. The provider checks the requested file against its original digest on every read. Pinned exports use only their own inventory.

After upgrading the LikeC4 package, rebuild the consuming project. Live Docs requires an exact match between the module's package version and the version that produced the assets. Exact release archives keep their own bundled viewer. Published pages bind the viewer's script integrity and content security policy to that archive's verified digest.

Register `services.AddAppSurfaceDocsProjectExportHandoff()` in a consuming host used for project-backed preview or export. Use `--instance` to select a named Docs instance. The host reports its single bound loopback origin in the private receipt, so preview and export work with hosting lifetime logs disabled. The selected Docs instance must allow anonymous reads before project-backed static export crawls it. A protected or indeterminate instance produces a diagnostic and no new archive. The live instance and its viewer asset routes continue to use the consuming host's authorization. Model data needed for linked views and details ships with the viewer, so place models in an instance with the appropriate access policy.

Strict export validates the required viewer asset inventory. Check in local icon files and include them with the model when the view must work offline. Use supported package version matches and correct missing model or asset diagnostics before publishing an archive.

<!-- appsurface-release-guidance: begin -->
## Release Guidance

AppSurface ships as a coordinated package family. Before installing this package
from a prerelease feed, check the [package chooser](https://github.com/forge-trust/AppSurface/blob/main/packages/README.md) and [release hub](https://github.com/forge-trust/AppSurface/blob/main/releases/README.md)
for current release risk, migration guidance, and readiness.
<!-- appsurface-release-guidance: end -->
