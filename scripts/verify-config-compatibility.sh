#!/usr/bin/env bash
set -euo pipefail

repo_root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
old_package_version=0.1.0-previous.540b59f7
archive_root=/tmp/appsurface-config-compatibility/archive
package_root=/tmp/appsurface-config-compatibility/previous-packages
fixture_root=/tmp/appsurface-config-compatibility/previous-fixtures
candidate_root=
configuration=Release
compiler_inputs=
snapshot_commit=
source_repository=$repo_root
dotnet_host=${DOTNET_HOST_PATH:-dotnet}
print_baseline_commit=0

usage() {
  cat <<'EOF'
Usage: scripts/verify-config-compatibility.sh [options]

Options:
  --archive DIR             Isolated previous-source checkout.
  --packages DIR            Retained previous nupkg directory.
  --fixtures DIR            Retained fixture build directory.
  --candidate-packages DIR  Candidate package directory to preflight.
  --configuration NAME      Build configuration (default: Release).
  --print-baseline-commit   Print the pinned historical package source commit.
  --prepare-path-policy DIR Build isolated compiler inputs for path-policy in the selected configuration.
  --snapshot COMMIT         Exact Git commit to pack in preparation mode.
  --source-repository DIR   Git repository containing the two commits in preparation mode.
EOF
}

while (($# > 0)); do
  case "$1" in
    --archive) archive_root=$2; shift 2 ;;
    --packages) package_root=$2; shift 2 ;;
    --fixtures) fixture_root=$2; shift 2 ;;
    --candidate-packages) candidate_root=$2; shift 2 ;;
    --configuration) configuration=$2; shift 2 ;;
    --print-baseline-commit) print_baseline_commit=1; shift ;;
    --prepare-path-policy) compiler_inputs=$2; shift 2 ;;
    --snapshot) snapshot_commit=$2; shift 2 ;;
    --source-repository) source_repository=$2; shift 2 ;;
    --help|-h) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done

old_commit=$(<"$repo_root/tests/config-key-compatibility/baseline-commit.txt")
old_commit=${old_commit%$'\r'}
if [[ ! "$old_commit" =~ ^[0-9a-f]{40}$ ]]; then
  echo "Invalid historical Config fixture baseline commit in tests/config-key-compatibility/baseline-commit.txt." >&2
  exit 2
fi
if ((print_baseline_commit)); then
  printf '%s\n' "$old_commit"
  exit 0
fi

package_ids=()
package_id_keys=()
package_projects=()
candidate_version_properties=()
candidate_version_property_keys=()
inventory_path="$repo_root/tests/config-key-compatibility/package-family.tsv"
if [[ ! -f "$inventory_path" || -L "$inventory_path" ]]; then
  echo "Compatibility package inventory is missing or not a regular file: $inventory_path" >&2
  exit 2
fi

inventory_row_pattern=$'^([^\t]+)\t([^\t]+)\t([^\t]+)$'
while IFS= read -r row || [[ -n "$row" ]]; do
  row=${row%$'\r'}
  if [[ ! "$row" =~ $inventory_row_pattern ]]; then
    echo "Compatibility package inventory rows must contain exactly three fields." >&2
    exit 2
  fi
  package_id=${BASH_REMATCH[1]}
  project_path=${BASH_REMATCH[2]}
  version_property=${BASH_REMATCH[3]}
  if [[ ! "$package_id" =~ ^[A-Za-z0-9][A-Za-z0-9_.-]*$ ||
      ! "$project_path" =~ ^([A-Za-z0-9_-][A-Za-z0-9_.-]*/)*[A-Za-z0-9_-][A-Za-z0-9_.-]*\.csproj$ ||
      ! "$version_property" =~ ^[A-Za-z_][A-Za-z0-9_]*$ ]]; then
    echo "Compatibility package inventory contains an invalid field." >&2
    exit 2
  fi
  # Compare NuGet IDs and MSBuild properties case-insensitively while retaining their declared spelling.
  package_id_key=$(printf '%s' "$package_id" | LC_ALL=C tr '[:upper:]' '[:lower:]')
  version_property_key=$(printf '%s' "$version_property" | LC_ALL=C tr '[:upper:]' '[:lower:]')
  if ((${#package_ids[@]} > 0)); then
    for existing_index in "${!package_ids[@]}"; do
      if [[ "${package_id_keys[existing_index]}" == "$package_id_key" ||
          "${package_projects[existing_index]}" == "$project_path" ||
          "${candidate_version_property_keys[existing_index]}" == "$version_property_key" ]]; then
        echo "Compatibility package inventory contains a duplicate ID, project, or version property." >&2
        exit 2
      fi
    done
  fi
  package_ids+=("$package_id")
  package_id_keys+=("$package_id_key")
  package_projects+=("$project_path")
  candidate_version_properties+=("$version_property")
  candidate_version_property_keys+=("$version_property_key")
done < "$inventory_path"

if ((${#package_ids[@]} == 0)); then
  echo "Compatibility package inventory is empty." >&2
  exit 2
fi

package_path() {
  local root=$1 id=$2 version=$3
  printf '%s/%s.%s.nupkg' "$root" "$id" "$version"
}

# An entry project's automatic response files do not apply when MSBuild invokes
# it as a child. Keep the original entry points for that entire family.
can_batch_compiler_packages() {
  local source_root=$1 project directory
  [[ -n "$compiler_inputs" && ${#package_projects[@]} -gt 1 ]] || return 1
  for project in "${package_projects[@]}"; do
    directory="$source_root/$project"
    directory=${directory%/*}
    [[ ! -f "$directory/MSBuild.rsp" ]] || return 1
    while [[ -n "$directory" ]]; do
      [[ ! -f "$directory/Directory.Build.rsp" ]] || return 1
      directory=${directory%/*}
    done
    [[ ! -f /Directory.Build.rsp ]] || return 1
  done
}

write_compiler_pack_driver() {
  # Only the fixed archive name and validated relative inventory paths enter XML.
  local archive=$1 project target
  printf '%s\n' '<Project>' '  <ItemGroup>'
  for project in "${package_projects[@]}"; do
    printf '    <_ConfigProject Include="%s/%s" />\n' "$archive" "$project"
  done
  printf '%s\n' '  </ItemGroup>'
  for target in Restore Pack; do
    printf '  <Target Name="%s">\n' "$target"
    printf '    <MSBuild Projects="@(_ConfigProject)" Targets="%s" BuildInParallel="false" StopOnFirstFailure="true" />\n' "$target"
    printf '%s\n' '  </Target>'
  done
  printf '%s\n' '</Project>'
}

pack_entry() {
  local project=$1 version=$2 output=$3 restore_mode=$4
  shift 4
  "$dotnet_host" restore "$project" "$restore_mode" --disable-build-servers -m:1 -p:Configuration="$configuration" "$@"
  "$dotnet_host" pack "$project" --no-restore --disable-build-servers -m:1 --configuration "$configuration" \
    -p:Version="$version" -p:PackageVersion="$version" --output "$output" "$@"
}

pack_family() {
  local source_root=$1 version=$2 output=$3 restore_mode=$4 project
  if can_batch_compiler_packages "$source_root"; then
    project="$source_root.proj"
    write_compiler_pack_driver "${source_root##*/}" > "$project"
    pack_entry "$project" "$version" "$output" "$restore_mode" -noAutoResponse
  else
    for project in "${package_projects[@]}"; do
      pack_entry "$source_root/$project" "$version" "$output" "$restore_mode"
    done
  fi
}

apply_previous_overlay() {
  # Keep the historical build overlay with the runner, even when comparing a base that predates it.
  local previous_source=$1
  cp "$repo_root/tests/config-key-compatibility/old-build/Directory.Build.targets" "$previous_source/Directory.Build.targets"
}

if [[ -n "$compiler_inputs" || -n "$snapshot_commit" ]]; then
  if [[ -z "$compiler_inputs" || ! "$snapshot_commit" =~ ^[0-9a-f]{40}$ || -n "$candidate_root" ]]; then
    echo "Path-policy preparation requires a fresh output directory and an exact snapshot commit." >&2
    exit 2
  fi
  for commit in "$old_commit" "$snapshot_commit"; do
    if [[ "$(git --no-replace-objects -C "$source_repository" cat-file -t "$commit" 2>/dev/null)" != commit ]]; then
      echo "Path-policy package source commit $commit is unavailable. Fetch that exact commit before retrying." >&2
      exit 2
    fi
  done

  mkdir -m 700 "$compiler_inputs"
  compiler_inputs=$(cd "$compiler_inputs" && pwd -P)
  mkdir "$compiler_inputs"/{previous-source,candidate-source,previous,candidate,pack-cache,http-cache,scratch}
  export NUGET_PACKAGES="$compiler_inputs/pack-cache"
  export NUGET_HTTP_CACHE_PATH="$compiler_inputs/http-cache"
  export NUGET_SCRATCH="$compiler_inputs/scratch"

  git --no-replace-objects -C "$source_repository" archive "$old_commit" | tar -xf - -C "$compiler_inputs/previous-source"
  git --no-replace-objects -C "$source_repository" archive "$snapshot_commit" | tar -xf - -C "$compiler_inputs/candidate-source"
  apply_previous_overlay "$compiler_inputs/previous-source"
  candidate_version="0.2.0-pathpolicy.$snapshot_commit"
  pack_family "$compiler_inputs/previous-source" "$old_package_version" "$compiler_inputs/previous" --force-evaluate
  pack_family "$compiler_inputs/candidate-source" "$candidate_version" "$compiler_inputs/candidate" --locked-mode

  {
    printf '2\t%s\t%s\t%s\t%s\t%s\n' "$snapshot_commit" "$old_commit" "$configuration" "$old_package_version" "$candidate_version"
    for family in previous candidate; do
      version=$old_package_version
      if [[ "$family" == candidate ]]; then version=$candidate_version; fi
      for id in "${package_ids[@]}"; do
        artifact=$(package_path "$compiler_inputs/$family" "$id" "$version")
        if command -v sha256sum >/dev/null; then
          digest=$(sha256sum < "$artifact")
        else
          digest=$(shasum -a 256 < "$artifact")
        fi
        printf '%s\t%s\t%s\n' "$family" "$id" "${digest%% *}"
      done
    done
  } > "$compiler_inputs/packages.tsv"
  exit 0
fi

mkdir -p "$package_root" "$fixture_root"
run_root=$(mktemp -d "$fixture_root/run.XXXXXX")
nuget_cache="$run_root/nuget-packages"
mkdir -p "$nuget_cache"
export NUGET_PACKAGES="$nuget_cache"
: "${NUGET_HTTP_CACHE_PATH:=/tmp/config-compat-http}"
nuget_http_cache="$NUGET_HTTP_CACHE_PATH"
mkdir -p "$nuget_http_cache"
export NUGET_HTTP_CACHE_PATH="$nuget_http_cache"

if [[ ! -d "$archive_root/.git" ]]; then
  mkdir -p "$(dirname "$archive_root")"
  git clone --no-local "$repo_root" "$archive_root"
fi

# A commit fetched by SHA may exist in the source checkout without any ref for clone to copy.
if ! git -C "$archive_root" cat-file -e "$old_commit^{commit}" 2>/dev/null; then
  baseline_source=$repo_root
  if ! git -C "$repo_root" cat-file -e "$old_commit^{commit}" 2>/dev/null; then
    baseline_source=$(git -C "$repo_root" remote get-url origin)
  fi

  # Resolve a relative origin from the source checkout while writing objects only to the archive.
  archive_git_dir=$(git -C "$archive_root" rev-parse --absolute-git-dir)
  git -C "$repo_root" --git-dir="$archive_git_dir" fetch --no-tags --no-recurse-submodules -- "$baseline_source" "$old_commit"
fi

git -C "$archive_root" checkout --detach "$old_commit" >/dev/null
if [[ "$(git -C "$archive_root" rev-parse HEAD)" != "$old_commit" ]]; then
  echo "Unable to prepare exact previous checkout at $old_commit." >&2
  exit 2
fi

apply_previous_overlay "$archive_root"
echo "Building previous package family from $old_commit"
pack_family "$archive_root" "$old_package_version" "$package_root" --force-evaluate

for id in "${package_ids[@]}"; do
  artifact=$(package_path "$package_root" "$id" "$old_package_version")
  if [[ ! -f "$artifact" ]]; then
    echo "Missing previous package: $artifact" >&2
    exit 2
  fi
done

fixture_source="$repo_root/tests/config-key-compatibility/previous-consumer/PreviousConsumer.csproj"
fixture_obj="$run_root/obj"
fixture_bin="$run_root/bin"
mkdir -p "$fixture_obj" "$fixture_bin"

fixture_properties=(
  "-p:AppSurfacePackageVersion=$old_package_version"
  "-p:BaseIntermediateOutputPath=$fixture_obj/"
  "-p:MSBuildProjectExtensionsPath=$fixture_obj/"
)
"$dotnet_host" restore "$fixture_source" --disable-build-servers -m:1 \
  --source "$package_root" \
  --source https://api.nuget.org/v3/index.json \
  "${fixture_properties[@]}"
"$dotnet_host" build "$fixture_source" --no-restore --disable-build-servers -m:1 --configuration "$configuration" \
  "${fixture_properties[@]}" \
  -p:OutputPath="$fixture_bin/"

baseline_output="$fixture_root/baseline-result.txt"
"$dotnet_host" "$fixture_bin/PreviousConsumer.dll" | tee "$baseline_output"
if ! grep -Eq '^BASELINE PASS:' "$baseline_output"; then
  echo "Previous consumer fixture did not report BASELINE PASS." >&2
  exit 1
fi

plugin_source="$repo_root/tests/config-key-compatibility/previous-provider-plugin/PreviousProviderPlugin.csproj"
plugin_obj="$run_root/plugin-obj"
plugin_bin="$run_root/plugin-bin"
mkdir -p "$plugin_obj" "$plugin_bin"
plugin_properties=(
  "-p:AppSurfacePackageVersion=$old_package_version"
  "-p:NuGetLockFilePath=$plugin_obj/packages.lock.json"
  "-p:BaseIntermediateOutputPath=$plugin_obj/"
  "-p:MSBuildProjectExtensionsPath=$plugin_obj/"
)
"$dotnet_host" restore "$plugin_source" --disable-build-servers -m:1 \
  --source "$package_root" \
  --source https://api.nuget.org/v3/index.json \
  -p:RestoreLockedMode=false \
  "${plugin_properties[@]}"
"$dotnet_host" build "$plugin_source" --no-restore --disable-build-servers -m:1 --configuration "$configuration" \
  "${plugin_properties[@]}" \
  -p:OutputPath="$plugin_bin/"
plugin_path="$plugin_bin/PreviousProviderPlugin.dll"
if [[ ! -f "$plugin_path" ]]; then
  echo "Missing previous provider plugin: $plugin_path" >&2
  exit 2
fi

echo "PREVIOUS PACKAGE FAMILY: $package_root"
echo "PREVIOUS FIXTURE OUTPUT: $fixture_root"
echo "PREVIOUS CHECKOUT: $archive_root"
echo "PREVIOUS PROVIDER PLUGIN: $plugin_path"

if [[ -z "$candidate_root" ]]; then
  echo "CANDIDATE FOUNDATION PENDING: provide --candidate-packages DIR after the candidate packages build."
  exit 0
fi

if [[ ! -d "$candidate_root" ]]; then
  echo "Candidate package directory does not exist: $candidate_root" >&2
  exit 2
fi

candidate_package_files=("$candidate_root"/*.nupkg)
if [[ ! -e "${candidate_package_files[0]}" || ${#candidate_package_files[@]} -ne ${#package_ids[@]} ]]; then
  echo "CANDIDATE FOUNDATION INCOMPLETE: expected exactly ${#package_ids[@]} AppSurface packages in $candidate_root" >&2
  exit 2
fi

reference_package_id=${package_ids[0]}
# No other declared ID can extend the longest ID's prefix.
for id in "${package_ids[@]}"; do
  if ((${#id} > ${#reference_package_id})); then
    reference_package_id=$id
  fi
done
reference_matches=("$candidate_root/$reference_package_id."*.nupkg)
if [[ ! -e "${reference_matches[0]}" || ${#reference_matches[@]} -ne 1 ]]; then
  echo "CANDIDATE FOUNDATION INCOMPLETE: expected one $reference_package_id package in $candidate_root" >&2
  exit 2
fi
reference_package_filename=$(basename "${reference_matches[0]}")
candidate_version=${reference_package_filename#${reference_package_id}.}
candidate_version=${candidate_version%.nupkg}

for id in "${package_ids[@]}"; do
  artifact=$(package_path "$candidate_root" "$id" "$candidate_version")
  if [[ ! -f "$artifact" ]]; then
    echo "CANDIDATE FOUNDATION INVALID: missing exact $id package version $candidate_version in $candidate_root" >&2
    exit 2
  fi
done

candidate_obj="$run_root/candidate-obj"
candidate_bin="$run_root/candidate-bin"
mkdir -p "$candidate_obj" "$candidate_bin"
candidate_source="$repo_root/tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj"
candidate_restore_log="$fixture_root/candidate-restore.log"
candidate_properties=(
  "-p:NuGetLockFilePath=$candidate_obj/packages.lock.json"
  "-p:BaseIntermediateOutputPath=$candidate_obj/"
  "-p:MSBuildProjectExtensionsPath=$candidate_obj/"
)
for property in "${candidate_version_properties[@]}"; do
  candidate_properties+=("-p:$property=$candidate_version")
done
"$dotnet_host" restore "$candidate_source" --disable-build-servers -m:1 \
  --source "$candidate_root" \
  --source "$package_root" \
  --source https://api.nuget.org/v3/index.json \
  -p:RestoreLockedMode=false \
  "${candidate_properties[@]}" 2>&1 | tee "$candidate_restore_log"
"$dotnet_host" build "$candidate_source" --no-restore --disable-build-servers -m:1 --configuration "$configuration" \
  "${candidate_properties[@]}" \
  -p:OutputPath="$candidate_bin/"

candidate_bootstrap="$candidate_bin/CandidateBootstrap.dll"

run_bootstrap() {
  local receipt=$1 mode=$2 assembly_path=$3
  "$dotnet_host" "$candidate_bootstrap" "$mode" "$assembly_path" > "$receipt" 2>&1
}

run_bootstrap "$fixture_root/guarded-old-plugin.txt" guarded "$plugin_path"
if ! grep -Eq '^GUARDED REJECTED: Code: config-package-version-mismatch$' "$fixture_root/guarded-old-plugin.txt"; then
  echo "Guarded old-plugin execution did not produce the normative package mismatch diagnostic." >&2
  exit 1
fi

run_bootstrap "$fixture_root/unguarded-old-plugin.txt" unguarded "$plugin_path"
if ! grep -Eq '^UNGUARDED RUNTIME FAILURE: (TypeLoadException|FileLoadException|FileNotFoundException|ReflectionTypeLoadException)$' "$fixture_root/unguarded-old-plugin.txt"; then
  echo "Unguarded old-plugin control did not demonstrate an actual runtime loader failure." >&2
  exit 1
fi

for boundary in startup dependencies host-builder; do
  run_bootstrap "$fixture_root/$boundary.txt" "$boundary" "$plugin_path"
  if ! grep -Eq 'REJECTED: Code: config-package-version-mismatch$' "$fixture_root/$boundary.txt" \
      || ! grep -Eq '^CALLBACKS: root-factory=0 dependency-registration=0$' "$fixture_root/$boundary.txt"; then
    echo "$boundary did not reject the old plugin before module callbacks." >&2
    exit 1
  fi
done

for id in "${package_ids[@]}"; do
  # Each probe loads only its own historical assembly from the exact packed archive.
  package_file=$(package_path "$package_root" "$id" "$old_package_version")
  assembly_root="$run_root/old-package-assemblies/$id"
  assembly="$assembly_root/$id.dll"
  mkdir -p "$assembly_root"
  if ! unzip -p "$package_file" "lib/net10.0/$id.dll" > "$assembly" || [[ ! -s "$assembly" ]]; then
    echo "Unable to extract historical $id assembly from $package_file." >&2
    exit 1
  fi

  label="mixed-old-$id"
  if ! run_bootstrap "$fixture_root/$label.txt" guarded-package "$assembly"; then
    echo "$label failed to run the historical package guard." >&2
    exit 1
  fi
  if ! grep -Eq '^GUARDED REJECTED: Code: config-package-version-mismatch$' "$fixture_root/$label.txt"; then
    echo "$label did not produce the normative package mismatch diagnostic." >&2
    exit 1
  fi
done

cat <<EOF
RUNTIME GUARD PASS: old plugin was loaded as metadata, rejected by ConfigPackageCompatibility.ValidateAssemblies before GetTypes/activation, and produced config-package-version-mismatch.
STARTUP BOUNDARIES PASS: RunAsync(string[]), early RegisterDependencies, and CreateHostBuilder rejected the old plugin with zero root-factory and dependency callbacks.
UNGUARDED CONTROL PASS: old plugin produced an actual loader failure when activation was attempted without the guard.
MIXED FAMILY PASS: each historical package assembly was rejected independently by own-identity validation, with no old plugin loaded.
CANDIDATE BOOTSTRAP: $candidate_bootstrap
EOF
