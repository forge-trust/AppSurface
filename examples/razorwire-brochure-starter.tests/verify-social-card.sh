#!/usr/bin/env bash
# Run from the repository root with an installed Chrome-compatible browser.
set -euo pipefail
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cli=Cli/ForgeTrust.AppSurface.Cli
sample=examples/razorwire-brochure-starter/NorthstarBrochureStarter.csproj
dotnet build "$cli" --configuration Release
dotnet publish "$sample" --configuration Release --output "$work/site"
for mode in cdn hybrid; do
  NORTHSTAR_SOCIAL_CARD=1 dotnet run --project "$cli" --configuration Release --no-build -- export \
    --dll "$work/site/NorthstarBrochureStarter.dll" --mode "$mode" --public-origin https://example.org --output "$work/$mode"
  page="$work/$mode/index.html"
  grep -Fq 'property="og:image" content="https://example.org/og.png"' "$page"
  grep -Fq 'name="twitter:image" content="https://example.org/og.png"' "$page"
  if grep -q data-appsurface-card "$page" || test -e "$work/$mode/social-card.html"; then
    echo 'The social card source or a marker was published.' >&2
    exit 1
  fi
  file "$work/$mode/og.png" | grep -F 'PNG image data, 1200 x 630'
done
cmp "$work/cdn/og.png" "$work/hybrid/og.png"
