<!-- appsurface:unreleased-entry section="included" -->

- [`appsurface export`](../../Cli/ForgeTrust.AppSurface.Cli/README.md#social-card-images) now validates link preview images and writes absolute image URLs with `--public-origin`. Fix missing local preview images before upgrading because a broken reference now fails export even without a generated card. Use the [social card tag helper](../../Web/ForgeTrust.AppSurface.Web/README.md#social-card-tag-helper) and an installed Chrome-compatible browser to generate one PNG per site or page.
