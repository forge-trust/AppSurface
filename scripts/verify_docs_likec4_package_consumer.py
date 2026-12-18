"""Importable checks used by the packed LikeC4 consumer proof."""

from __future__ import annotations

from html.parser import HTMLParser
import hashlib
import json
import pathlib
from urllib.parse import unquote, urlsplit


_CONSUMER_PACKAGES = (
    "ForgeTrust.AppSurface.Docs",
    "ForgeTrust.AppSurface.Docs.LikeC4",
)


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


def _verify_generated_root(
    root: pathlib.Path,
    expected_version: str,
    use_generation_directory: bool,
    expected_overview_title: str | None = None,
) -> tuple[str, int, str]:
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
    return digest.hexdigest(), len(files), ",".join(bundles)


def verify_generated_output(
    output_root: str | pathlib.Path,
    expected_version: str,
    published_root: str | pathlib.Path | None = None,
    expected_overview_title: str | None = None,
) -> str:
    """Validate a generated manifest and return its tab-delimited proof receipt."""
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
            if current[0] == published[0]:
                published_matches.append(published)
        if not published_matches:
            details = "; ".join(published_errors)
            raise SystemExit(
                "The built consumer output does not contain the current LikeC4 manifest and bundles "
                f"at the manifest-relative or generation-relative paths: {details}"
            )
    return "\t".join((current[0], str(current[1]), current[2]))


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


def verify_static_export(export_root: str | pathlib.Path, release_prefix: str) -> str:
    """Validate a strict static export and return its tab-delimited proof receipt."""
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
    return f"{document_path}\t{static_document_url}\t{markup.mount_count}\t{','.join(markup.viewer_paths)}"


def verify_cli_display_version(display_version: str, expected_candidate_version: str) -> None:
    """Require the CLI's single display line to equal the candidate display version."""
    if display_version != expected_candidate_version:
        raise SystemExit(
            f"The installed candidate CLI did not report package version {expected_candidate_version}: {display_version}"
        )
