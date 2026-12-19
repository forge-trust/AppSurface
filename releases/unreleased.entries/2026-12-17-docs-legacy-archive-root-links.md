<!-- appsurface:unreleased-entry section="included" -->

- Hosts that mount published AppSurface Docs releases now serve each older archive with its own frozen stylesheet,
  and the archive's docs-home link stays inside the mounted version. Older archives linked `/docs.html` and
  root files such as `/css/site.gen.css`. Any host other than the standalone Docs app returned 404 for them, and a
  static `appsurface export` of the host failed. See
  [older archives and root-level links](../../Web/ForgeTrust.AppSurface.Docs/README.md#older-archives-and-root-level-links).
- When a host sets `AppSurfaceDocs:Identity:HomeHref`, the logo on released docs pages now links to that home page.
  Before, it led to the release's docs root, so a site with its own home page had no way back from released docs.
  See [`HomeHref`](../../Web/ForgeTrust.AppSurface.Docs/README.md#older-archives-and-root-level-links).
