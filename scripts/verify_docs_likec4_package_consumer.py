"""Importable checks used by the packed LikeC4 consumer proof."""

from __future__ import annotations

import argparse
from dataclasses import asdict, dataclass
from html.parser import HTMLParser
import hashlib
import json
import pathlib
import xml.etree.ElementTree as ET
from urllib.parse import unquote, urlsplit


_CONSUMER_PACKAGES = (
    "ForgeTrust.AppSurface.Docs",
    "ForgeTrust.AppSurface.Docs.LikeC4",
)


@dataclass(frozen=True)
class GeneratedReceipt:
    digest: str
    file_count: int
    bundles: str


@dataclass(frozen=True)
class StaticExportReceipt:
    document_path: str
    document_url: str
    mount_count: int
    viewer_paths: str


def validate_fixture(
    project_path: str | pathlib.Path,
    pilot_path: str | pathlib.Path,
    extension_path: str | pathlib.Path,
    icon_path: str | pathlib.Path,
) -> None:
    """Require the standalone packed consumer and its checked-in model inputs."""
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
    pilot = pathlib.Path(pilot_path).read_text(encoding="utf-8")
    extension = pathlib.Path(extension_path).read_text(encoding="utf-8")
    icon = pathlib.Path(icon_path).read_text(encoding="utf-8")
    if not pilot.strip() or "view index" not in pilot or "dynamic view sidebar" not in pilot:
        raise SystemExit("The consumer must stage the nonempty RazorWire pilot .c4 model")
    if not extension.strip() or ".likec4" not in str(extension_path) or "package_deployment" not in extension:
        raise SystemExit("The consumer fixture must add a .likec4 extension with a reachable deployment view")
    if "icon ./icons/razorwire-runtime.svg" not in extension or "<svg" not in icon:
        raise SystemExit("The consumer .likec4 extension must resolve its checked-in local SVG icon")


def replace_title(model_path: str | pathlib.Path, title: str) -> None:
    """Change the one deterministic title before rebuilding the consumer."""
    path = pathlib.Path(model_path)
    source = path.read_text(encoding="utf-8")
    before = "title 'Packaged consumer overview'"
    after = f"title '{title}'"
    if source.count(before) != 1:
        raise SystemExit("The deterministic LikeC4 fixture title was not found before the explicit CLI rebuild")
    with path.open("w", encoding="utf-8", newline="\n") as updated_model:
        updated_model.write(source.replace(before, after, 1))


def verify_restore_graph(assets_path: str | pathlib.Path, expected_version: str) -> list[str]:
    """Require the candidate packages and no project references in the restored consumer graph.

    Return the exact resolved package identities in report order.
    """
    with pathlib.Path(assets_path).open(encoding="utf-8") as source:
        assets = json.load(source)
    libraries = assets.get("libraries")
    targets = assets.get("targets")
    if not isinstance(libraries, dict) or not libraries or not isinstance(targets, dict) or not targets:
        raise SystemExit("The consumer restore graph has no libraries or targets")

    expected = sorted(f"{package_id}/{expected_version}" for package_id in _CONSUMER_PACKAGES)
    package_ids = {package_id.casefold() for package_id in _CONSUMER_PACKAGES}
    for section_name, section in [("libraries", libraries), *targets.items()]:
        if not isinstance(section, dict):
            raise SystemExit(f"The consumer restore graph has an invalid {section_name} section")
        project_references = [
            identity for identity, metadata in section.items()
            if not isinstance(metadata, dict) or metadata.get("type") == "project"
        ]
        if project_references:
            raise SystemExit(f"The consumer restore graph contains project references or invalid entries: {project_references}")
        candidates = {
            identity: metadata for identity, metadata in section.items()
            if identity.split("/", 1)[0].casefold() in package_ids
        }
        resolved = sorted(candidates)
        if resolved != expected or any(metadata.get("type") != "package" for metadata in candidates.values()):
            raise SystemExit(f"Expected exactly {expected} in restore graph {section_name}, found {resolved}")

    restore = assets.get("project", {}).get("restore", {})
    for framework in restore.get("frameworks", {}).values():
        if framework.get("projectReferences"):
            raise SystemExit("The consumer restore graph contains local project references")
    return expected


def _validate_manifest_relative_path(relative_path: pathlib.PurePath, escape_message: str) -> None:
    if relative_path.is_absolute() or ".." in relative_path.parts:
        raise SystemExit(escape_message)


def _resolve_under_root(
    root: pathlib.Path,
    relative_path: pathlib.PurePath,
    escape_message: str,
) -> pathlib.Path:
    """Resolve a manifest-relative path beneath an already resolved root."""
    _validate_manifest_relative_path(relative_path, escape_message)
    resolved_path = root.joinpath(*relative_path.parts).resolve()
    try:
        resolved_path.relative_to(root)
    except ValueError:
        raise SystemExit(escape_message) from None
    return resolved_path


def _verify_generated_views(
    manifest: dict,
    manifest_path: pathlib.Path,
    expected_overview_title: str | None,
) -> None:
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
    if expected_overview_title is not None:
        overview = next(
            (view for view in views if isinstance(view, dict) and view.get("id") == "package_overview"),
            None,
        )
        if overview is None or overview.get("title") != expected_overview_title:
            raise SystemExit(
                f"The LikeC4 package_overview title does not match the rebuilt fixture title "
                f"{expected_overview_title!r}: {manifest_path}"
            )


def _verify_generated_files(
    files: list,
    generation_root: pathlib.Path,
    manifest_path: pathlib.Path,
    manifest_bytes: bytes,
) -> GeneratedReceipt:
    digest = hashlib.sha256()
    digest.update(manifest_bytes)
    bundles = []
    for entry in files:
        relative = entry.get("path") if isinstance(entry, dict) else None
        if not isinstance(relative, str) or not relative or "\\" in relative:
            raise SystemExit(f"The LikeC4 manifest contains an invalid file path: {entry!r}")
        relative_segments = pathlib.PurePosixPath(relative)
        asset_escape_message = f"The LikeC4 manifest path escapes its generation directory: {relative}"
        asset_path = _resolve_under_root(generation_root, relative_segments, asset_escape_message)
        if not asset_path.is_file():
            raise SystemExit(f"The LikeC4 manifest references a missing generated file: {asset_path}")
        content = asset_path.read_bytes()
        expected_size = entry.get("size")
        expected_sha256 = entry.get("sha256")
        if type(expected_size) is not int or expected_size < 0 or len(content) != expected_size:
            raise SystemExit(f"The LikeC4 generated file size does not match its manifest: {asset_path}")
        if not isinstance(expected_sha256, str) or hashlib.sha256(content).hexdigest() != expected_sha256:
            raise SystemExit(f"The LikeC4 generated file SHA-256 does not match its manifest: {asset_path}")
        digest.update(relative.encode("utf-8"))
        digest.update(content)
        if asset_path.suffix.lower() in {".js", ".mjs"} and content:
            bundles.append(relative)
    if not bundles:
        raise SystemExit(f"The LikeC4 manifest contains no nonempty JavaScript viewer bundle: {manifest_path}")
    return GeneratedReceipt(digest.hexdigest(), len(files), ",".join(bundles))


def _verify_generated_root(
    root: pathlib.Path,
    expected_version: str,
    use_generation_directory: bool,
    expected_overview_title: str | None = None,
) -> GeneratedReceipt:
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
    generation_escape_message = f"The LikeC4 generation directory escapes its output root: {generation_directory}"
    if not generation_segments.parts:
        raise SystemExit(generation_escape_message)
    if use_generation_directory:
        generation_root = _resolve_under_root(root, generation_segments, generation_escape_message)
    else:
        _validate_manifest_relative_path(generation_segments, generation_escape_message)
        generation_root = root
    files = manifest.get("files")
    if not isinstance(files, list) or not files:
        raise SystemExit(f"The LikeC4 manifest contains no generated files: {manifest_path}")
    _verify_generated_views(manifest, manifest_path, expected_overview_title)
    return _verify_generated_files(files, generation_root, manifest_path, manifest_bytes)


def verify_generated_output(
    output_root: str | pathlib.Path,
    expected_version: str,
    published_root: str | pathlib.Path | None = None,
    expected_overview_title: str | None = None,
) -> GeneratedReceipt:
    """Validate a generated manifest and return its proof receipt."""
    output_path = pathlib.Path(output_root).resolve()
    published_path = pathlib.Path(published_root).resolve() if published_root is not None else None
    current = _verify_generated_root(
        output_path,
        expected_version,
        use_generation_directory=True,
        expected_overview_title=expected_overview_title,
    )
    if published_path is not None:
        published_matches = []
        published_errors = []
        for use_generation_directory in (False, True):
            try:
                published = _verify_generated_root(
                    published_path,
                    expected_version,
                    use_generation_directory=use_generation_directory,
                )
            except SystemExit as error:
                published_errors.append(str(error))
                continue
            if current.digest == published.digest:
                published_matches.append(published)
        if not published_matches:
            details = "; ".join(published_errors)
            raise SystemExit(
                "The built consumer output does not contain the current LikeC4 manifest and bundles "
                f"at the manifest-relative or generation-relative paths: {details}"
            )
    return current


class _ExportMarkup(HTMLParser):
    def __init__(self) -> None:
        super().__init__(convert_charrefs=True)
        self.mount_count = 0
        self.viewer_paths: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        values = dict(attrs)
        if values.get("data-appsurfacedocs-fence-provider") == "likec4" and values.get("data-appsurfacedocs-fence-payload"):
            self.mount_count += 1
        source = values.get("src") or ""
        if tag == "script" and "/_fence-assets/likec4/" in source:
            self.viewer_paths.append(source)


def verify_static_export(export_root: str | pathlib.Path, release_prefix: str) -> StaticExportReceipt:
    """Validate a strict static export and return its proof receipt."""
    root = pathlib.Path(export_root).resolve()
    prefix = release_prefix.rstrip("/")
    route_manifest_path = root / ".appsurface-docs-route-manifest.json"
    if not route_manifest_path.is_file() or route_manifest_path.stat().st_size == 0:
        raise SystemExit(f"The strict package CLI export did not write its frozen route manifest: {route_manifest_path}")
    route_manifest = json.loads(route_manifest_path.read_text(encoding="utf-8"))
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
    artifact_parts = pathlib.Path(canonical_artifact)
    artifact_escape_message = f"The architecture page canonical artifact escapes the export tree: {canonical_artifact}"
    document_path = _resolve_under_root(root, artifact_parts, artifact_escape_message)
    static_document_url = "/" + artifact_parts.as_posix().lstrip("/")
    if not static_document_url.startswith(f"{prefix}/docs/") or artifact_parts.suffix.lower() != ".html":
        raise SystemExit(f"The canonical architecture URL escaped its release docs prefix: {static_document_url}")
    if not document_path.is_file() or document_path.stat().st_size == 0:
        raise SystemExit(f"The strict package CLI export did not write the canonical architecture page: {document_path}")

    markup = _ExportMarkup()
    markup.feed(document_path.read_text(encoding="utf-8"))
    if markup.mount_count < 7:
        raise SystemExit(f"The prefixed static guide exported only {markup.mount_count} nonempty LikeC4 payload mounts")
    if not markup.viewer_paths:
        raise SystemExit("The prefixed static guide contains no LikeC4 viewer module reference")
    for viewer_path in markup.viewer_paths:
        if not viewer_path.startswith(f"{prefix}/docs/_fence-assets/likec4/"):
            raise SystemExit(f"The static viewer reference escaped its release prefix: {viewer_path}")
        viewer_url = urlsplit(viewer_path)
        decoded_path = unquote(viewer_url.path)
        if viewer_url.scheme or viewer_url.netloc or "\\" in decoded_path:
            raise SystemExit(f"The static viewer reference escaped the export tree: {viewer_path}")
        asset_path = _resolve_under_root(
            root,
            pathlib.PurePosixPath(decoded_path.lstrip("/")),
            f"The static viewer reference escaped the export tree: {viewer_path}",
        )
        if not asset_path.is_file() or asset_path.stat().st_size == 0:
            raise SystemExit(f"The static viewer reference has no nonempty exported bundle: {asset_path}")
    return StaticExportReceipt(
        str(document_path), static_document_url, markup.mount_count, ",".join(markup.viewer_paths)
    )


def verify_cli_display_version(display_version: str, expected_candidate_version: str) -> None:
    """Require the CLI's single display line to equal the candidate display version."""
    if display_version != expected_candidate_version:
        raise SystemExit(
            f"The installed candidate CLI did not report package version {expected_candidate_version}: {display_version}"
        )


def sha512(path: str | pathlib.Path) -> str:
    """Hash the exact candidate archive used by the proof."""
    digest = hashlib.sha512()
    with open(path, "rb") as package:
        for chunk in iter(lambda: package.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def render_report(
    *,
    assets_path: str,
    consumer_lock_path: str,
    nuget_packages_directory: str,
    npm_cache_directory: str,
    toolchain_cache_directory: str,
    version: str,
    docs_path: str,
    likec4_path: str,
    cli_path: str,
    cli_version_path: str,
    normal_receipt: GeneratedReceipt,
    explicit_receipt: GeneratedReceipt,
    toolchain_marker: str,
    static_receipt: StaticExportReceipt,
) -> str:
    """Render the retained proof using the verified receipts and candidate hashes."""
    expected_resolved = verify_restore_graph(assets_path, version)
    with open(cli_version_path, encoding="utf-8") as source:
        cli_version = source.read().strip()
    verify_cli_display_version(cli_version, version)
    rows = [
        "# AppSurface Docs LikeC4 packed-consumer proof",
        "",
        f"- Candidate version: `{version}`",
        "- Consumer: copied standalone ASP.NET Core project with direct PackageReference entries and no AppSurface ProjectReference entries",
        "- Restore: isolated candidate artifact feed for ForgeTrust packages plus nuget.org for third-party packages",
        "- Restore lock: generated with `--force-evaluate` and verified with `--locked-mode`",
        "- Model input: the consumer declares one nonempty LikeC4 model directory containing named and sequence views",
        "- Build: `dotnet build` completed from the packed packages and copied a nonempty manifest and viewer bundle into the consumer output",
        f"- Normal build manifest and bundle set: `{normal_receipt.digest}` with {normal_receipt.file_count} files including `{normal_receipt.bundles}`",
        f"- Cold toolchain build: first package-only Release build populated the private cache at `{toolchain_marker}`",
        "- Wrong-version check: the generated-manifest verifier rejected a mismatched expected integration package version",
        "- Explicit build: the candidate CLI rebuilt the same consumer after the model title changed with npm offline mode enabled, using the prewarmed private toolchain cache",
        f"- Explicit build manifest and bundle set: `{explicit_receipt.digest}` with {explicit_receipt.file_count} files including `{explicit_receipt.bundles}`",
        f"- Strict static export: installed candidate CLI published the consumer with `--strict` in CDN mode under `/product/docs/releases/{version}/docs` while npm offline mode was enabled",
        f"- Static page and viewer mounts: canonical route-manifest artifact `{static_receipt.document_url}` at `{static_receipt.document_path}` contains {static_receipt.mount_count} nonempty LikeC4 payloads and prefixed viewer scripts `{static_receipt.viewer_paths}` with nonempty exported bundles",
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
        f"- Consumer lock file: `{consumer_lock_path}`",
        f"- Consumer assets graph: `{assets_path}`",
        f"- Private NuGet package cache: `{nuget_packages_directory}`",
        f"- Private npm cache: `{npm_cache_directory}`",
        f"- Private LikeC4 toolchain cache: `{toolchain_cache_directory}`",
        "",
    ])
    return "\n".join(rows)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)

    fixture = commands.add_parser("validate-fixture")
    fixture.add_argument("--project-path", required=True)
    fixture.add_argument("--pilot-path", required=True)
    fixture.add_argument("--extension-path", required=True)
    fixture.add_argument("--icon-path", required=True)

    title = commands.add_parser("replace-title")
    title.add_argument("--model-path", required=True)
    title.add_argument("--title", required=True)

    restore = commands.add_parser("restore")
    restore.add_argument("--assets-path", required=True)
    restore.add_argument("--version", required=True)

    generated = commands.add_parser("generated")
    generated.add_argument("--output-root", required=True)
    generated.add_argument("--version", required=True)
    generated.add_argument("--published-root")
    generated.add_argument("--expected-overview-title")

    static = commands.add_parser("static")
    static.add_argument("--export-root", required=True)
    static.add_argument("--release-prefix", required=True)

    compare = commands.add_parser("compare")
    compare.add_argument("--normal-receipt", required=True)
    compare.add_argument("--explicit-receipt", required=True)

    report = commands.add_parser("report")
    for name in (
        "assets-path", "version", "docs-path", "likec4-path", "cli-path",
        "consumer-lock-path", "nuget-packages-directory", "npm-cache-directory", "toolchain-cache-directory",
        "report-path", "cli-version-path", "normal-receipt", "explicit-receipt",
        "toolchain-marker", "static-receipt",
    ):
        report.add_argument("--" + name, required=True)

    args = parser.parse_args()
    if args.command == "validate-fixture":
        validate_fixture(args.project_path, args.pilot_path, args.extension_path, args.icon_path)
    elif args.command == "replace-title":
        replace_title(args.model_path, args.title)
    elif args.command == "restore":
        verify_restore_graph(args.assets_path, args.version)
    elif args.command == "generated":
        receipt = verify_generated_output(
            args.output_root, args.version, args.published_root, args.expected_overview_title
        )
        print(json.dumps(asdict(receipt)))
    elif args.command == "static":
        receipt = verify_static_export(args.export_root, args.release_prefix)
        print(json.dumps(asdict(receipt)))
    elif args.command == "compare":
        normal = GeneratedReceipt(**json.loads(args.normal_receipt))
        explicit = GeneratedReceipt(**json.loads(args.explicit_receipt))
        if normal.digest == explicit.digest:
            raise SystemExit("The explicit CLI build did not update generated output after the consumer model changed.")
    elif args.command == "report":
        content = render_report(
            assets_path=args.assets_path,
            consumer_lock_path=args.consumer_lock_path,
            nuget_packages_directory=args.nuget_packages_directory,
            npm_cache_directory=args.npm_cache_directory,
            toolchain_cache_directory=args.toolchain_cache_directory,
            version=args.version,
            docs_path=args.docs_path,
            likec4_path=args.likec4_path,
            cli_path=args.cli_path,
            cli_version_path=args.cli_version_path,
            normal_receipt=GeneratedReceipt(**json.loads(args.normal_receipt)),
            explicit_receipt=GeneratedReceipt(**json.loads(args.explicit_receipt)),
            toolchain_marker=args.toolchain_marker,
            static_receipt=StaticExportReceipt(**json.loads(args.static_receipt)),
        )
        with open(args.report_path, "w", encoding="utf-8", newline="\n") as output:
            output.write(content)


if __name__ == "__main__":
    main()
