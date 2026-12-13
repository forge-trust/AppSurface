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
assets_file_path="$consumer_directory/obj/project.assets.json"
generated_output_root="$consumer_directory/obj/Release/net10.0/appsurface-docs/likec4"
published_asset_root="$consumer_directory/bin/Release/net10.0/appsurface-docs/likec4"
pilot_model_path="$repository_root/Web/ForgeTrust.RazorWire/Docs/razorwire.c4"
consumer_extension_path="$repository_root/examples/appsurface-likec4-package-consumer/Architecture/package-consumer.likec4"
consumer_icon_path="$repository_root/examples/appsurface-likec4-package-consumer/Architecture/icons/razorwire-runtime.svg"

if [[ -e "$consumer_directory" || -e "$tool_directory" || -e "$toolchain_cache_directory" || -e "$static_export_directory" ]]; then
  printf 'The proof work directory already contains consumer or tool output. Use a fresh work directory: %s\n' "$work_directory" >&2
  exit 1
fi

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

python3 - "$consumer_project_path" "$consumer_directory/Architecture/razorwire.c4" "$consumer_directory/Architecture/package-consumer.likec4" "$consumer_directory/Architecture/icons/razorwire-runtime.svg" <<'PY'
import sys
import xml.etree.ElementTree as ET

project_path, pilot_path, extension_path, icon_path = sys.argv[1:]
project = ET.parse(project_path).getroot()
references = {
    item.attrib.get("Include"): item.attrib.get("Version")
    for item in project.findall(".//PackageReference")
}
expected = {
    "ForgeTrust.AppSurface.Docs": "$(AppSurfacePackageVersion)",
    "ForgeTrust.AppSurface.Docs.LikeC4": "$(AppSurfacePackageVersion)",
}
if references != expected:
    raise SystemExit(f"The consumer must directly reference only the packed Docs packages: {references}")
if project.findall(".//ProjectReference"):
    raise SystemExit("The packed consumer fixture must not contain ProjectReference items")
models = project.findall(".//AppSurfaceDocsLikeC4Project")
if len(models) != 1 or models[0].attrib != {"Include": "Architecture", "Name": "razorwire"}:
    raise SystemExit("The consumer must configure the razorwire LikeC4 model directory")
with open(pilot_path, encoding="utf-8") as source:
    pilot = source.read()
with open(extension_path, encoding="utf-8") as source:
    extension = source.read()
with open(icon_path, encoding="utf-8") as source:
    icon = source.read()
if not pilot.strip() or "view index" not in pilot or "dynamic view sidebar" not in pilot:
    raise SystemExit("The consumer must stage the nonempty RazorWire pilot .c4 model")
if not extension.strip() or ".likec4" not in extension_path or "package_deployment" not in extension:
    raise SystemExit("The consumer fixture must add a .likec4 extension with a reachable deployment view")
if "icon ./icons/razorwire-runtime.svg" not in extension or "<svg" not in icon:
    raise SystemExit("The consumer .likec4 extension must resolve its checked-in local SVG icon")
PY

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

verify_generated_output() {
  python3 - "$@" <<'PY'
import hashlib
import json
import pathlib
import sys

output_root = pathlib.Path(sys.argv[1]).resolve()
expected_version = sys.argv[2]
published_root = pathlib.Path(sys.argv[3]).resolve() if len(sys.argv) > 3 else None

def verify(root, use_generation_directory):
    manifest_path = root / "manifest.json"
    if not manifest_path.is_file() or manifest_path.stat().st_size == 0:
        raise SystemExit(f"The packaged LikeC4 build did not produce a nonempty manifest at {manifest_path}")
    manifest_bytes = manifest_path.read_bytes()
    manifest = json.loads(manifest_bytes)
    if manifest.get("schemaVersion") != 1:
        raise SystemExit(f"The LikeC4 manifest has an unsupported schema at {manifest_path}")
    if manifest.get("packageId") != "ForgeTrust.AppSurface.Docs.LikeC4":
        raise SystemExit(f"The LikeC4 manifest does not identify its generator package at {manifest_path}")
    if manifest.get("packageVersion") != expected_version:
        raise SystemExit(
            f"The LikeC4 manifest version {manifest.get('packageVersion')!r} does not match candidate {expected_version!r}"
        )
    generation_directory = manifest.get("generationDirectory", "")
    if not isinstance(generation_directory, str) or not generation_directory.strip() or "\\" in generation_directory:
        raise SystemExit(f"The LikeC4 manifest contains an invalid generation directory: {generation_directory!r}")
    generation_segments = pathlib.PurePosixPath(generation_directory)
    if generation_segments.is_absolute() or not generation_segments.parts or ".." in generation_segments.parts:
        raise SystemExit(f"The LikeC4 generation directory escapes its output root: {generation_directory}")
    if use_generation_directory:
        generation_root = (root.joinpath(*generation_segments.parts)).resolve()
        try:
            generation_root.relative_to(root)
        except ValueError:
            raise SystemExit(f"The LikeC4 generation directory escapes its output root: {generation_directory}") from None
    else:
        generation_root = root
    files = manifest.get("files")
    if not isinstance(files, list) or not files:
        raise SystemExit(f"The LikeC4 manifest contains no generated files: {manifest_path}")
    projects = manifest.get("projects")
    if not isinstance(projects, list) or not projects:
        raise SystemExit(f"The LikeC4 manifest contains no configured model projects: {manifest_path}")
    razorwire_project = next(
        (project for project in projects if isinstance(project, dict) and project.get("name") == "razorwire"),
        None,
    )
    if razorwire_project is None:
        raise SystemExit(f"The LikeC4 manifest does not contain the configured razorwire project: {manifest_path}")
    views = razorwire_project.get("views")
    if not isinstance(views, list):
        raise SystemExit(f"The LikeC4 manifest has no views for its razorwire project: {manifest_path}")
    view_ids = {view.get("id") for view in views if isinstance(view, dict)}
    required_views = {"index", "sidebar", "counter", "chat", "package_overview", "package_deployment"}
    if not required_views.issubset(view_ids):
        raise SystemExit(f"The LikeC4 manifest is missing configured pilot or extension views: {sorted(required_views - view_ids)}")
    digest = hashlib.sha256()
    digest.update(manifest_bytes)
    bundles = []
    for entry in files:
        relative = entry.get("path") if isinstance(entry, dict) else None
        if not isinstance(relative, str) or not relative or "\\" in relative:
            raise SystemExit(f"The LikeC4 manifest contains an invalid file path: {entry!r}")
        relative_segments = pathlib.PurePosixPath(relative)
        if relative_segments.is_absolute() or ".." in relative_segments.parts:
            raise SystemExit(f"The LikeC4 manifest path escapes its generation directory: {relative}")
        asset_path = generation_root.joinpath(*relative_segments.parts).resolve()
        try:
            asset_path.relative_to(generation_root)
        except ValueError:
            raise SystemExit(f"The LikeC4 manifest path escapes its generation directory: {relative}") from None
        if not asset_path.is_file():
            raise SystemExit(f"The LikeC4 manifest references a missing generated file: {asset_path}")
        content = asset_path.read_bytes()
        digest.update(relative.encode("utf-8"))
        digest.update(content)
        if asset_path.suffix.lower() in {".js", ".mjs"} and content:
            bundles.append(relative)
    if not bundles:
        raise SystemExit(f"The LikeC4 manifest contains no nonempty JavaScript viewer bundle: {manifest_path}")
    return digest.hexdigest(), len(files), ",".join(bundles)

current = verify(output_root, use_generation_directory=True)
if published_root is not None:
    published_matches = []
    published_errors = []
    for use_generation_directory in (False, True):
        try:
            published = verify(published_root, use_generation_directory=use_generation_directory)
        except SystemExit as error:
            published_errors.append(str(error))
            continue
        if current[0] == published[0]:
            published_matches.append(published)
    if not published_matches:
        details = "; ".join(published_errors)
        raise SystemExit(
            "The built consumer output does not contain the current LikeC4 manifest and bundles "
            f"at the manifest-relative or generation-relative paths: {details}"
        )
print("\t".join((current[0], str(current[1]), current[2])))
PY
}

dotnet restore "$consumer_project_path" \
  --configfile "$nuget_config_path" \
  --force-evaluate
dotnet restore "$consumer_project_path" \
  --configfile "$nuget_config_path" \
  --locked-mode
python3 - "$assets_file_path" "$package_version" <<'PY'
import json
import sys

assets_path, expected_version = sys.argv[1:]
expected = {
    "forgetrust.appsurface.docs": "ForgeTrust.AppSurface.Docs",
    "forgetrust.appsurface.docs.likec4": "ForgeTrust.AppSurface.Docs.LikeC4",
}
with open(assets_path, encoding="utf-8") as source:
    assets = json.load(source)
libraries = assets.get("libraries", {})
for normalized_id, package_id in expected.items():
    matches = [
        name for name, metadata in libraries.items()
        if name.lower().startswith(normalized_id + "/") and metadata.get("type") == "package"
    ]
    if matches != [f"{package_id}/{expected_version}"]:
        raise SystemExit(
            f"Expected exactly {package_id}/{expected_version} from the packed feed, found {matches}"
        )
project_references = [
    name for name, metadata in libraries.items()
    if metadata.get("type") == "project" and name.lower().startswith("forgetrust.appsurface")
]
if project_references:
    raise SystemExit(f"The package consumer unexpectedly resolved AppSurface project references: {project_references}")
PY

dotnet build "$consumer_project_path" \
  --configuration Release \
  --no-restore
normal_generation_receipt="$(verify_generated_output "$generated_output_root" "$package_version" "$published_asset_root")"
toolchain_ready_marker="$(find "$toolchain_cache_directory" -type f -name .appsurface-likec4-ready.json -print -quit)"
if [[ -z "$toolchain_ready_marker" ]]; then
  printf 'The cold package-only build did not populate its isolated LikeC4 toolchain cache.\n' >&2
  exit 1
fi

wrong_version_output="$work_directory/wrong-version-verifier.txt"
if verify_generated_output "$generated_output_root" "${package_version}-wrong" > "$wrong_version_output" 2>&1; then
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

python3 - "$consumer_directory/Architecture/razorwire.c4" <<'PY'
from pathlib import Path
import sys

model_path = Path(sys.argv[1])
source = model_path.read_text(encoding="utf-8")
before = "RazorWire · How does HTML reach the page?"
after = "RazorWire · Packed consumer rebuild"
if before not in source:
    raise SystemExit("The deterministic LikeC4 fixture title was not found before the explicit CLI rebuild")
with model_path.open("w", encoding="utf-8", newline="\n") as updated_model:
    updated_model.write(source.replace(before, after, 1))
PY
Configuration=Release npm_config_offline=true npm_config_audit=false npm_config_fund=false \
  "$tool_directory/appsurface" docs likec4 build --project "$consumer_project_path"
explicit_generation_receipt="$(verify_generated_output "$generated_output_root" "$package_version")"

normal_generation_hash="${normal_generation_receipt%%$'\t'*}"
explicit_generation_hash="${explicit_generation_receipt%%$'\t'*}"
if [[ "$normal_generation_hash" == "$explicit_generation_hash" ]]; then
  printf 'The explicit CLI build did not update generated output after the consumer model changed.\n' >&2
  exit 1
fi

Configuration=Release npm_config_offline=true npm_config_audit=false npm_config_fund=false \
  "$tool_directory/appsurface" docs export \
  --project "$consumer_project_path" \
  --framework net10.0 \
  --output "$static_export_directory" \
  --mode cdn \
  --route-root "$static_export_prefix" \
  --docs-root "$static_export_prefix/docs" \
  --strict \
  --startup-timeout-seconds 300

static_export_receipt="$(python3 - "$static_export_directory" "$static_export_prefix" <<'PY'
from html.parser import HTMLParser
from pathlib import Path
import sys

export_root = Path(sys.argv[1]).resolve()
prefix = sys.argv[2].rstrip("/")
route_manifest_path = export_root / ".appsurface-docs-route-manifest.json"
if not route_manifest_path.is_file() or route_manifest_path.stat().st_size == 0:
    raise SystemExit(f"The strict package CLI export did not write its frozen route manifest: {route_manifest_path}")
route_manifest = __import__("json").loads(route_manifest_path.read_text(encoding="utf-8"))
if route_manifest.get("schema") != "appsurface-docs-route-manifest-v1":
    raise SystemExit(f"The strict package CLI export wrote an unsupported route manifest: {route_manifest_path}")
entries = route_manifest.get("entries")
page_entry = next(
    (entry for entry in entries if isinstance(entry, dict) and entry.get("sourcePath") == "architecture.md"),
    None,
) if isinstance(entries, list) else None
if page_entry is None:
    raise SystemExit("The frozen route manifest does not identify architecture.md as a canonical page")
canonical_artifact = page_entry.get("canonicalArtifactPath")
if not isinstance(canonical_artifact, str) or not canonical_artifact.strip() or "\\" in canonical_artifact:
    raise SystemExit(f"The architecture page has no safe canonical artifact mapping: {page_entry!r}")
artifact_parts = Path(canonical_artifact)
if artifact_parts.is_absolute() or ".." in artifact_parts.parts:
    raise SystemExit(f"The architecture page canonical artifact escapes the export tree: {canonical_artifact}")
document_path = export_root.joinpath(*artifact_parts.parts).resolve()
try:
    document_path.relative_to(export_root)
except ValueError:
    raise SystemExit(f"The architecture page canonical artifact escapes the export tree: {canonical_artifact}") from None
if not document_path.is_file() or document_path.stat().st_size == 0:
    raise SystemExit(f"The strict package CLI export did not write the canonical architecture page: {document_path}")
static_document_url = "/" + artifact_parts.as_posix().lstrip("/")

class ExportMarkup(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.mount_count = 0
        self.viewer_paths = []

    def handle_starttag(self, tag, attrs):
        values = dict(attrs)
        if values.get("data-appsurfacedocs-fence-provider") == "likec4" and values.get("data-appsurfacedocs-fence-payload"):
            self.mount_count += 1
        source = values.get("src", "")
        if tag == "script" and "/_fence-assets/likec4/" in source:
            self.viewer_paths.append(source)

markup = ExportMarkup()
markup.feed(document_path.read_text(encoding="utf-8"))
if markup.mount_count < 7:
    raise SystemExit(f"The prefixed static guide exported only {markup.mount_count} nonempty LikeC4 payload mounts")
if not markup.viewer_paths:
    raise SystemExit("The prefixed static guide contains no LikeC4 viewer module reference")
for viewer_path in markup.viewer_paths:
    if not viewer_path.startswith(f"{prefix}/docs/_fence-assets/likec4/"):
        raise SystemExit(f"The static viewer reference escaped its release prefix: {viewer_path}")
    asset_path = export_root.joinpath(*viewer_path.lstrip("/").split("?", 1)[0].split("/"))
    if not asset_path.is_file() or asset_path.stat().st_size == 0:
        raise SystemExit(f"The static viewer reference has no nonempty exported bundle: {asset_path}")
print(f"{document_path}\t{static_document_url}\t{markup.mount_count}\t{','.join(markup.viewer_paths)}")
PY
)"

python3 - "$assets_file_path" "$package_version" "$docs_package" "$likec4_package" "$cli_package" "$report_path" "$work_directory/appsurface-version.txt" "$normal_generation_receipt" "$explicit_generation_receipt" "$toolchain_ready_marker" "$static_export_receipt" <<'PY'
import hashlib
import json
import os
import sys

assets_path, version, docs_path, likec4_path, cli_path, report_path, cli_version_path, normal_receipt, explicit_receipt, toolchain_marker, static_receipt = sys.argv[1:]
with open(assets_path, encoding="utf-8") as source:
    assets = json.load(source)
libraries = assets.get("libraries", {})
expected = ("ForgeTrust.AppSurface.Docs", "ForgeTrust.AppSurface.Docs.LikeC4")
resolved = sorted(
    identity for identity, metadata in libraries.items()
    if metadata.get("type") == "package" and identity.split("/", 1)[0] in expected
)
expected_resolved = sorted(f"{package_id}/{version}" for package_id in expected)
if resolved != expected_resolved:
    raise SystemExit(f"Final restore graph does not match candidate package versions: {resolved}")

def sha512(path):
    digest = hashlib.sha512()
    with open(path, "rb") as package:
        for chunk in iter(lambda: package.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()

with open(cli_version_path, encoding="utf-8") as source:
    cli_version = source.read().strip()
if version not in cli_version:
    raise SystemExit(f"The installed candidate CLI did not report package version {version}: {cli_version}")
normal_digest, normal_file_count, normal_bundles = normal_receipt.split("\t", 2)
explicit_digest, explicit_file_count, explicit_bundles = explicit_receipt.split("\t", 2)
static_document, static_document_url, static_mount_count, static_viewer_paths = static_receipt.split("\t", 3)
rows = [
    "# AppSurface Docs LikeC4 packed-consumer proof",
    "",
    f"- Candidate version: `{version}`",
    "- Consumer: copied standalone ASP.NET Core project with direct PackageReference entries and no AppSurface ProjectReference entries",
    "- Restore: isolated candidate artifact feed for ForgeTrust packages plus nuget.org for third-party packages",
    "- Restore lock: generated with `--force-evaluate` and verified with `--locked-mode`",
    "- Model input: the consumer declares one nonempty LikeC4 model directory containing named and sequence views",
    "- Build: `dotnet build` completed from the packed packages and copied a nonempty manifest and viewer bundle into the consumer output",
    f"- Normal build manifest and bundle set: `{normal_digest}` with {normal_file_count} files including `{normal_bundles}`",
    f"- Cold toolchain build: first package-only Release build populated the private cache at `{toolchain_marker}`",
    "- Wrong-version check: the generated-manifest verifier rejected a mismatched expected integration package version",
    "- Explicit build: the candidate CLI rebuilt the same consumer after the model title changed with npm offline mode enabled, using the prewarmed private toolchain cache",
    f"- Explicit build manifest and bundle set: `{explicit_digest}` with {explicit_file_count} files including `{explicit_bundles}`",
    f"- Strict static export: installed candidate CLI published the consumer with `--strict` in CDN mode under `/product/docs/releases/{version}/docs` while npm offline mode was enabled",
    f"- Static page and viewer mounts: canonical route-manifest artifact `{static_document_url}` at `{static_document}` contains {static_mount_count} nonempty LikeC4 payloads and prefixed viewer scripts `{static_viewer_paths}` with nonempty exported bundles",
    f"- CLI version output: `{cli_version}`",
    "- Package SHA-512 receipts:",
]
for package_id, package_path in (
    ("ForgeTrust.AppSurface.Docs", docs_path),
    ("ForgeTrust.AppSurface.Docs.LikeC4", likec4_path),
    ("ForgeTrust.AppSurface.Cli", cli_path),
):
    rows.append(f"  - `{package_id}.{version}.nupkg`: `{sha512(package_path)}`")
rows.extend([
    "- Resolved AppSurface packages:",
    *[f"  - `{identity}`" for identity in expected_resolved],
    f"- Consumer lock file: `{os.path.join(os.path.dirname(os.path.dirname(assets_path)), 'packages.lock.json')}`",
    f"- Consumer assets graph: `{assets_path}`",
    f"- Private NuGet package cache: `{os.path.dirname(os.path.dirname(os.path.dirname(assets_path)))}/nuget-packages`",
    f"- Private npm cache: `{os.path.dirname(os.path.dirname(os.path.dirname(assets_path)))}/npm-cache`",
    f"- Private LikeC4 toolchain cache: `{os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(assets_path))), 'likec4-toolchain-cache')}`",
    "",
])
with open(report_path, "w", encoding="utf-8", newline="\n") as report:
    report.write("\n".join(rows))
PY

printf 'Docs LikeC4 packed-consumer proof passed. Report: %s\n' "$report_path"
