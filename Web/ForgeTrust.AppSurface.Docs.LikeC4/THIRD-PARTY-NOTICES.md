# Third-Party Notices

The ForgeTrust.AppSurface.Docs.LikeC4 NuGet package contains the integration
code, MSBuild task, and npm lockfile. On the consuming project's build machine,
npm restores the versions and integrity hashes recorded in
`buildTransitive/assets/package-lock.json`.

| Direct npm dependency | Version | License |
| --- | --- | --- |
| [LikeC4](https://github.com/likec4/likec4) | 1.61.1 | MIT |
| [React](https://github.com/facebook/react) | 19.3.1 | MIT |
| [React DOM](https://github.com/facebook/react) | 19.3.1 | MIT |
| [IBM Plex Sans via Fontsource](https://github.com/fontsource/fontsource) | 5.3.1 | SIL Open Font License 1.1 |
| [esbuild](https://github.com/evanw/esbuild) | 0.28.1 | MIT |
| [Motion](https://github.com/motiondivision/motion) | 14.14.0 | MIT |

The dependency closure and upstream source references are recorded in the
lockfile. The generated browser bundle preserves upstream legal comments and
includes notices from the npm packages whose files are included in it. The
bundle and its notices travel together through live Docs and static export.
