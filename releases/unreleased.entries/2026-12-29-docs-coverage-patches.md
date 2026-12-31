<!-- appsurface:unreleased-entry section="included" -->

- [AppSurface Docs](../../Web/ForgeTrust.AppSurface.Docs/README.md#dependency-security-boundary)
  updates [HtmlSanitizer to 11.0.113](https://github.com/mganss/HtmlSanitizer/releases/tag/v11.0.113)
  for CSS filtering fixes and [Acornima to 1.9.7](https://github.com/adams85/acornima/releases/tag/v1.9.7)
  for JavaScript parsing fixes. Central package users should keep AngleSharp at 1.11.4
  and AngleSharp.Css at 1.6.2 alongside the new sanitizer.
- The [CLI](../../Cli/ForgeTrust.AppSurface.Cli/README.md), [coverage runtime](../../Evidence/ForgeTrust.AppSurface.Evidence.Coverage/README.md#reportgenerator-runtime-payload)
  and repository tool now use [ReportGenerator 5.6.5](https://github.com/danielpalme/ReportGenerator/releases/tag/v5.6.5).
  Update the packages together and run `dotnet tool restore` in the repository.
- AppSurface and the [Northstar starter](../../examples/razorwire-brochure-starter/README.md#package-first-setup)
  use [CliWrap 3.12.1](https://github.com/Tyrrrz/CliWrap/releases/tag/3.12.1) for process execution.
