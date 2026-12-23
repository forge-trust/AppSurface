<!-- appsurface:unreleased-entry section="included" -->

### Dependency security updates

If you manage package versions centrally, keep [MessagePack 2.5.315](https://github.com/Cysharp/MessagePack-CSharp/releases/tag/v2.5.315)
or later for the [Aspire integration](../../Aspire/ForgeTrust.AppSurface.Aspire/README.md#dependency-security).
The Aspire minimum remains 13.6.5.

[AppSurface Docs](../../Web/ForgeTrust.AppSurface.Docs/README.md#dependency-security-boundary) now requires
exactly HtmlSanitizer 11.0.103, AngleSharp 1.11.3 and AngleSharp.Css 1.6.1. Update all three pins together.

[Core](../../ForgeTrust.AppSurface.Core/README.md) and [Tailwind](../../Web/ForgeTrust.AppSurface.Web.Tailwind/README.md)
now use [CliWrap 3.12.0](https://github.com/Tyrrrz/CliWrap/releases/tag/3.12) for safer
[Windows batch arguments](https://github.com/Tyrrrz/CliWrap/security/advisories/GHSA-jv6r-pvrw-6pw4).
The repository's coverage tooling also updates [SharpCompress to 0.50.12](https://github.com/adamhathcock/sharpcompress/security/advisories/GHSA-5rmx-wmjg-v3rg)
to prevent hangs when reading malformed Zip64 archives.
