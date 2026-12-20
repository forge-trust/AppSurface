#!/usr/bin/env bash
set -euo pipefail

artifacts_directory=""
package_version=""
work_directory=""
report_path=""

while [[ "$#" -gt 0 ]]; do
  if [[ "$#" -lt 2 ]]; then
    printf 'Missing value for argument: %s\n' "$1" >&2
    exit 2
  fi

  case "$1" in
    --artifacts)
      artifacts_directory="$2"
      shift 2
      ;;
    --package-version)
      package_version="$2"
      shift 2
      ;;
    --work-directory)
      work_directory="$2"
      shift 2
      ;;
    --report-path)
      report_path="$2"
      shift 2
      ;;
    *)
      printf 'Unknown argument: %s\n' "$1" >&2
      exit 2
      ;;
  esac
done

if [[ -z "$artifacts_directory" || -z "$package_version" || -z "$work_directory" || -z "$report_path" ]]; then
  printf 'Usage: %s --artifacts DIR --package-version VERSION --work-directory DIR --report-path FILE\n' "$0" >&2
  exit 2
fi

if [[ ! "$package_version" =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-((0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(\.(0|[1-9][0-9]*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*))?$ ]]; then
  printf 'Package version must be a SemVer stable or prerelease identity without build metadata.\n' >&2
  exit 2
fi

repository_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
artifacts_directory="$(cd "$artifacts_directory" && pwd)"
work_directory="$(mkdir -p "$work_directory" && cd "$work_directory" && pwd)"

if ! existing_work_entry="$(find "$work_directory" -mindepth 1 -maxdepth 1 -print -quit)"; then
  printf 'Could not inspect the proof work directory before staging: %s\n' "$work_directory" >&2
  exit 1
fi
if [[ -n "$existing_work_entry" ]]; then
  printf 'The proof work directory must be empty before staging. Use a fresh work directory: %s\n' "$work_directory" >&2
  exit 1
fi

report_path="$(mkdir -p "$(dirname "$report_path")" && cd "$(dirname "$report_path")" && pwd)/$(basename "$report_path")"

docs_package="$artifacts_directory/ForgeTrust.AppSurface.Docs.$package_version.nupkg"
likec4_package="$artifacts_directory/ForgeTrust.AppSurface.Docs.LikeC4.$package_version.nupkg"
cli_package="$artifacts_directory/ForgeTrust.AppSurface.Cli.$package_version.nupkg"
for package_path in "$docs_package" "$likec4_package" "$cli_package"; do
  if [[ ! -s "$package_path" ]]; then
    printf 'Missing candidate package artifact: %s\n' "$package_path" >&2
    exit 1
  fi
done

consumer_directory="$work_directory/consumer"
nuget_packages_directory="$work_directory/nuget-packages"
nuget_http_cache_directory="$work_directory/nuget-http-cache"
npm_cache_directory="$work_directory/npm-cache"
toolchain_cache_directory="$work_directory/likec4-toolchain-cache"
tool_directory="$work_directory/tools"
static_export_directory="$work_directory/static-export"
static_export_prefix="/product/docs/releases/$package_version"
nuget_config_path="$consumer_directory/NuGet.config"
consumer_project_path="$consumer_directory/Consumer.csproj"
consumer_lock_path="$consumer_directory/packages.lock.json"
assets_file_path="$consumer_directory/obj/project.assets.json"
consumer_framework="net10.0"
generated_output_root="$consumer_directory/obj/Release/$consumer_framework/appsurface-docs/likec4"
published_asset_root="$consumer_directory/bin/Release/$consumer_framework/appsurface-docs/likec4"
pilot_model_path="$repository_root/Web/ForgeTrust.RazorWire/Docs/razorwire.c4"
consumer_extension_path="$repository_root/examples/appsurface-likec4-package-consumer/Architecture/package-consumer.likec4"
consumer_icon_path="$repository_root/examples/appsurface-likec4-package-consumer/Architecture/icons/razorwire-runtime.svg"

mkdir -p "$consumer_directory" "$nuget_packages_directory" "$nuget_http_cache_directory" "$npm_cache_directory" "$tool_directory"
cp "$repository_root/examples/appsurface-likec4-package-consumer/Consumer.csproj" "$consumer_directory/Consumer.csproj"
cp "$repository_root/examples/appsurface-likec4-package-consumer/Program.cs" "$consumer_directory/Program.cs"
cp "$repository_root/examples/appsurface-likec4-package-consumer/README.md" "$consumer_directory/README.md"
cp "$repository_root/examples/appsurface-likec4-package-consumer/appsettings.json" "$consumer_directory/appsettings.json"
cp "$repository_root/examples/appsurface-likec4-package-consumer/architecture.md.fixture" "$consumer_directory/architecture.md"
mkdir -p "$consumer_directory/Architecture"
cp "$pilot_model_path" "$consumer_directory/Architecture/razorwire.c4"
cp "$consumer_extension_path" "$consumer_directory/Architecture/package-consumer.likec4"
mkdir -p "$consumer_directory/Architecture/icons"
cp "$consumer_icon_path" "$consumer_directory/Architecture/icons/razorwire-runtime.svg"

verify_proof() {
  python3 -B "$repository_root/scripts/verify_docs_likec4_package_consumer.py" "$@"
}

verify_proof validate-fixture \
  --project-path "$consumer_project_path" \
  --pilot-path "$consumer_directory/Architecture/razorwire.c4" \
  --extension-path "$consumer_directory/Architecture/package-consumer.likec4" \
  --icon-path "$consumer_directory/Architecture/icons/razorwire-runtime.svg"

python3 - "$package_version" "$toolchain_cache_directory" "$consumer_directory/Directory.Build.props" <<'PY'
import html
import sys

version, cache_root, props_path = sys.argv[1:]
configuration = f'''<Project>
  <PropertyGroup>
    <AppSurfacePackageVersion>{html.escape(version)}</AppSurfacePackageVersion>
    <AppSurfaceDocsLikeC4ToolchainCacheRoot>{html.escape(cache_root)}</AppSurfaceDocsLikeC4ToolchainCacheRoot>
  </PropertyGroup>
</Project>
'''
with open(props_path, "w", encoding="utf-8", newline="\n") as output:
    output.write(configuration)
PY
cat > "$consumer_directory/Directory.Build.targets" <<'EOF'
<Project />
EOF
cat > "$consumer_directory/Directory.Packages.props" <<'EOF'
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
    <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
  </PropertyGroup>
</Project>
EOF

python3 - "$artifacts_directory" "$nuget_config_path" <<'PY'
import html
import sys

artifacts_directory, config_path = sys.argv[1:]
artifact_source = html.escape(artifacts_directory, quote=True)
configuration = f'''<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="candidate-artifacts" value="{artifact_source}" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate-artifacts">
      <package pattern="ForgeTrust.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
'''
with open(config_path, "w", encoding="utf-8", newline="\n") as output:
    output.write(configuration)
PY

export NUGET_PACKAGES="$nuget_packages_directory"
export NUGET_HTTP_CACHE_PATH="$nuget_http_cache_directory"
export npm_config_cache="$npm_cache_directory"
export XDG_CACHE_HOME="$work_directory/cache-home"

dotnet restore "$consumer_project_path" \
  --configfile "$nuget_config_path" \
  --force-evaluate
verify_proof restore --assets-path "$assets_file_path" --version "$package_version"
dotnet restore "$consumer_project_path" \
  --configfile "$nuget_config_path" \
  --locked-mode
verify_proof restore --assets-path "$assets_file_path" --version "$package_version"

dotnet build "$consumer_project_path" \
  --configuration Release \
  --no-restore
normal_generation_receipt="$(verify_proof generated --output-root "$generated_output_root" --version "$package_version" --published-root "$published_asset_root")"
toolchain_ready_marker="$(find "$toolchain_cache_directory" -type f -name .appsurface-likec4-ready.json -print -quit)"
if [[ -z "$toolchain_ready_marker" ]]; then
  printf 'The cold package-only build did not populate its isolated LikeC4 toolchain cache.\n' >&2
  exit 1
fi

wrong_version_output="$work_directory/wrong-version-verifier.txt"
if verify_proof generated --output-root "$generated_output_root" --version "${package_version}-wrong" > "$wrong_version_output" 2>&1; then
  printf 'The generated manifest verifier accepted a mismatched package version.\n' >&2
  exit 1
fi
if ! grep -F -q 'does not match candidate' "$wrong_version_output"; then
  cat "$wrong_version_output" >&2
  printf 'The mismatched package-version check failed for an unexpected reason.\n' >&2
  exit 1
fi

dotnet tool install ForgeTrust.AppSurface.Cli \
  --tool-path "$tool_directory" \
  --version "$package_version" \
  --configfile "$nuget_config_path"

"$tool_directory/appsurface" --version > "$work_directory/appsurface-version.txt"

rebuilt_overview_title="Packed consumer rebuilt overview"
verify_proof replace-title \
  --model-path "$consumer_directory/Architecture/package-consumer.likec4" \
  --title "$rebuilt_overview_title"
Configuration=Release npm_config_offline=true npm_config_audit=false npm_config_fund=false \
  "$tool_directory/appsurface" docs likec4 build --project "$consumer_project_path"
explicit_generation_receipt="$(verify_proof generated --output-root "$generated_output_root" --version "$package_version" --expected-overview-title "$rebuilt_overview_title")"

verify_proof compare --normal-receipt "$normal_generation_receipt" --explicit-receipt "$explicit_generation_receipt"

# The child-host private handoff proves startup independently of Microsoft log output.
Logging__LogLevel__Microsoft=Warning Configuration=Release npm_config_offline=true npm_config_audit=false npm_config_fund=false \
  "$tool_directory/appsurface" docs export \
  --project "$consumer_project_path" \
  --framework "$consumer_framework" \
  --output "$static_export_directory" \
  --mode cdn \
  --route-root "$static_export_prefix" \
  --docs-root "$static_export_prefix/docs" \
  --strict \
  --startup-timeout-seconds 300

static_export_receipt="$(verify_proof static --export-root "$static_export_directory" --release-prefix "$static_export_prefix")"

verify_proof report \
  --assets-path "$assets_file_path" \
  --consumer-lock-path "$consumer_lock_path" \
  --nuget-packages-directory "$nuget_packages_directory" \
  --npm-cache-directory "$npm_cache_directory" \
  --toolchain-cache-directory "$toolchain_cache_directory" \
  --version "$package_version" \
  --docs-path "$docs_package" \
  --likec4-path "$likec4_package" \
  --cli-path "$cli_package" \
  --report-path "$report_path" \
  --cli-version-path "$work_directory/appsurface-version.txt" \
  --normal-receipt "$normal_generation_receipt" \
  --explicit-receipt "$explicit_generation_receipt" \
  --toolchain-marker "$toolchain_ready_marker" \
  --static-receipt "$static_export_receipt"

printf 'Docs LikeC4 packed-consumer proof passed. Report: %s\n' "$report_path"
