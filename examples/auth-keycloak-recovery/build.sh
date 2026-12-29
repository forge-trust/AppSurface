#!/bin/sh
# Build a single-package host outside the repository. Input feed must already be trusted.
set -eu
umask 077
: "${OUT:?fresh absolute build directory}" "${FEED:?absolute private flat feed}" \
  "${VERSION:?exact normalized version}" "${PURE_SHA256:?independent package digest}"
case "$OUT:$FEED" in /*:/*) ;; *) exit 2 ;; esac
case "$VERSION" in ''|*[!0-9a-z.-]*) exit 2 ;; esac
case "$PURE_SHA256" in *[!0-9a-f]*) exit 2 ;; esac
test "${#PURE_SHA256}" = 64
source_dir=$(CDPATH='' cd "$(dirname "$0")" && pwd -P)
id=ForgeTrust.AppSurface.Auth.Keycloak
verify_package() {
    test "$(shasum -a 256 "$1" | cut -d ' ' -f 1)" = "$PURE_SHA256"
}

verify_package "$FEED/$id.$VERSION.nupkg"
mkdir "$OUT"
cp "$source_dir"/*.cs "$source_dir/../../ForgeTrust.AppSurface.Core/PathUtils.Lexical.cs" \
    "$source_dir/../../global.json" "$OUT/"
cd "$OUT"
export NUGET_PACKAGES="$OUT/cache" NUGET_HTTP_CACHE_PATH="$OUT/http" NUGET_SCRATCH="$OUT/scratch" FEED
cat > RecoveryHost.csproj <<EOF_PROJECT
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="*.cs" />
    <Using Include="ForgeTrust.AppSurface.Core.PathUtils" Alias="PathUtils" />
    <PackageReference Include="$id" Version="[$VERSION]" />
  </ItemGroup>
</Project>
EOF_PROJECT
cat > NuGet.Config <<'EOF_CONFIG'
<configuration>
  <packageSources><clear/><add key="local" value="%FEED%"/></packageSources>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
</configuration>
EOF_CONFIG
dotnet restore --configfile NuGet.Config --no-http-cache -m:1
lower=forgetrust.appsurface.auth.keycloak
verify_package "$NUGET_PACKAGES/$lower/$VERSION/$lower.$VERSION.nupkg"
jq -e --arg package "$id/$VERSION" '.libraries[$package].type == "package"
    and all(.libraries[]; .type == "package")' obj/project.assets.json >/dev/null
# The NuGet content hash excludes the package signature. Compare it after the isolated restore.
jq -e --slurpfile lock "$source_dir/../../Auth/ForgeTrust.AppSurface.Auth.Keycloak/packages.lock.json" '
    .libraries as $libraries | all($lock[0].dependencies["net10.0"] | to_entries[];
        $libraries[.key + "/" + .value.resolved].sha512 == .value.contentHash)' obj/project.assets.json >/dev/null
dotnet build -c Release --no-restore -m:1 --disable-build-servers
