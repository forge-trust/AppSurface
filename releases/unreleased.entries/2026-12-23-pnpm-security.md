<!-- appsurface:unreleased-entry section="included" -->

- Use [pnpm 11.29.1](https://github.com/pnpm/pnpm/releases/tag/v11.29.1) when rebuilding
  [Web assets](../../Web/ForgeTrust.RazorWire/Docs/runtime-contract-pipeline.md). The workspace, build and
  publishing workflows now use a version that fixes [lockfile path traversal](https://github.com/advisories/GHSA-c59q-g84q-2gj5)
  and [build script authorization](https://github.com/advisories/GHSA-5wx6-mg75-v57r).
