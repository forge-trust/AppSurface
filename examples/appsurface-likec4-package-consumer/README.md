# Packaged LikeC4 consumer

This standalone ASP.NET Core host references AppSurface Docs and its optional LikeC4 module only through NuGet packages. The release proof copies this project outside the repository tree, restores the exact candidate packages from its isolated artifact feed, builds it, and invokes the packaged `appsurface docs likec4 build` command against the same project.

The proof harness supplies `AppSurfacePackageVersion` and private NuGet, npm, and LikeC4 toolchain caches. It also installs the candidate AppSurface CLI as a local tool in the proof work directory. The package-only check runs without browser binaries. The package artifact workflow then runs the filtered Playwright consumer test against the built host and prefixed static export before retaining its report and removing the temporary workspace.

The proof copies the real RazorWire pilot `.c4` model into the isolated consumer, then combines it with a focused checked-in `.likec4` extension and local SVG icon. The mixed inputs exercise named element and sequence views, a reachable deployment view, and the package-generated viewer assets without keeping a duplicate of the pilot model.
