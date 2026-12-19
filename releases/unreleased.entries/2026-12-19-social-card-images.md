<!-- appsurface:unreleased-entry section="included" -->

- [`appsurface export`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#social-card-images) now validates link preview images and writes absolute image URLs with `--public-origin`. Fix missing or malformed local preview images before upgrading. Use a self-contained static SVG or convert complex vector artwork to PNG. Use the [social card tag helper](../../Web/ForgeTrust.AppSurface.Web/README.md#social-card-tag-helper) and an installed Chrome-compatible browser to generate one PNG per site or page.
