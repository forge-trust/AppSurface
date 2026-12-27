#!/bin/sh
# Run outside the checkout with one exact package, one source and a new private cache.
set -eu
umask 077
: "${OUT:?absolute absent output}" "${VERSION:?exact normalized package version}" \
  "${PURE_SHA256:?approved package SHA-256}" "${FEED:?flat feed or nuget.org}" "${FIXTURES:?absolute fixture directory}"
case "$OUT:$FIXTURES" in /*:/*) ;; *) exit 2 ;; esac
case "$VERSION" in ''|*[!0-9a-z.-]*) exit 2 ;; esac
case "$FEED" in /*|https://api.nuget.org/v3/index.json) ;; *) exit 2 ;; esac
mkdir "$OUT"
cp "$(dirname "$0")/../../../global.json" "$OUT"
cp "$(dirname "$0")/Program.cs" "$OUT"
cp "$(dirname "$0")/Native.cs" "$OUT"
unset ALPINE_NATIVE_STAGE
cp -R "$FIXTURES/amd64" "$FIXTURES/arm64" "$OUT/"
cd "$OUT"
export NUGET_PACKAGES="$OUT/cache" NUGET_HTTP_CACHE_PATH="$OUT/http" NUGET_SCRATCH="$OUT/scratch" VERSION
cat > Consumer.csproj <<EOF_PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs;Native.cs" />
    <PackageReference Include="ForgeTrust.AppSurface.Auth.Keycloak" Version="[$VERSION]" />
  </ItemGroup>
</Project>
EOF_PROJECT
cat > NuGet.Config <<'EOF_CONFIG'
<configuration>
  <packageSources><clear/><add key="only" value="%FEED%"/></packageSources>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
</configuration>
EOF_CONFIG
export FEED
dotnet restore --configfile NuGet.Config --no-http-cache
id=forgetrust.appsurface.auth.keycloak
printf '%s  %s\n' "$PURE_SHA256" "$NUGET_PACKAGES/$id/$VERSION/$id.$VERSION.nupkg" | shasum -a 256 -c -
dotnet build --no-restore -c Release -m:1
for arch in amd64 arm64; do
  (cd "$arch" && dotnet ../bin/Release/net10.0/Consumer.dll > controlled.json)
  cat "$arch/controlled.json"
done
