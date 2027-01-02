<!-- appsurface:unreleased-entry section="included" -->

- Use [pnpm 11.29.2](https://github.com/pnpm/pnpm/releases/tag/v11.29.2) for
  [Web asset builds](../../Web/ForgeTrust.RazorWire/Docs/runtime-contract-pipeline.md).
  It supersedes 11.29.1 and restricts trust in a revoked Node.js release key.
- Rebuild projects that use the [Docs LikeC4 viewer](../../Web/ForgeTrust.AppSurface.Docs.LikeC4/README.md)
  to embed [IBM Plex Sans 6.0.3](https://www.npmjs.com/package/@fontsource-variable/ibm-plex-sans/v/6.0.3).
  The viewer lockfile also updates [Vite’s React plugin](https://www.npmjs.com/package/@vitejs/plugin-react/v/6.4.0) to 6.4.0.
- New [Durable worker projects](../durable-worker-template-shape-v1.md) use
  [xunit.runner.visualstudio 4.0.2](https://www.nuget.org/packages/xunit.runner.visualstudio/4.0.2)
  with xUnit 2.9.3. Existing projects keep their current test adapter.
