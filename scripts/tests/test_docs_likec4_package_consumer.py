"""Focused validation tests for the packed LikeC4 consumer proof."""

from __future__ import annotations

from dataclasses import asdict
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import verify_docs_likec4_package_consumer as verifier


PRERELEASE_VERSION = "2.4.6-rc.1"
REQUIRED_VIEW_IDS = (
    "index",
    "sidebar",
    "counter",
    "chat",
    "package_overview",
    "package_deployment",
)


def write_generated_output(root: Path) -> dict[str, object]:
    generation_root = root / "generated"
    generation_root.mkdir(parents=True)
    (generation_root / "viewer.mjs").write_bytes(b"viewer bundle")
    manifest = {
        "schemaVersion": 1,
        "packageId": "ForgeTrust.AppSurface.Docs.LikeC4",
        "packageVersion": PRERELEASE_VERSION,
        "generationDirectory": "generated",
        "files": [{
            "path": "viewer.mjs",
            "sha256": hashlib.sha256(b"viewer bundle").hexdigest(),
            "size": len(b"viewer bundle"),
        }],
        "projects": [
            {
                "name": "razorwire",
                "views": [
                    {"id": view_id, "title": "Packaged consumer overview" if view_id == "package_overview" else view_id}
                    for view_id in REQUIRED_VIEW_IDS
                ],
            }
        ],
    }
    (root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
    return manifest


def write_published_output(root: Path, *, nested: bool = False) -> tuple[Path, Path]:
    output_root = root / "generated-output"
    output_root.mkdir()
    write_generated_output(output_root)
    published_root = root / "published-output"
    assets = published_root / "generated" if nested else published_root
    assets.mkdir(parents=True)
    (published_root / "manifest.json").write_bytes((output_root / "manifest.json").read_bytes())
    (assets / "viewer.mjs").write_bytes((output_root / "generated" / "viewer.mjs").read_bytes())
    return output_root, published_root


def write_static_export(root: Path, prefix: str, viewer_prefix: str | None = None) -> str:
    (root / ".appsurface-docs-route-manifest.json").write_text(
        json.dumps(
            {
                "schema": "appsurface-docs-route-manifest-v1",
                "entries": [
                    {
                        "sourcePath": "architecture.md",
                        "canonicalArtifactPath": f"{prefix.lstrip('/')}/docs/architecture.html",
                    }
                ],
            }
        ),
        encoding="utf-8",
    )
    page_path = root.joinpath(*prefix.lstrip("/").split("/"), "docs", "architecture.html")
    page_path.parent.mkdir(parents=True)
    viewer_path = f"{viewer_prefix or prefix}/docs/_fence-assets/likec4/viewer.mjs"
    mounts = "".join(
        '<div data-appsurfacedocs-fence-provider="likec4" '
        'data-appsurfacedocs-fence-payload="payload"></div>'
        for _ in range(7)
    )
    page_path.write_text(
        f'{mounts}<script src="{viewer_path}"></script>',
        encoding="utf-8",
    )
    asset_path = root.joinpath(*viewer_path.lstrip("/").split("/"))
    asset_path.parent.mkdir(parents=True, exist_ok=True)
    asset_path.write_bytes(b"viewer bundle")
    return viewer_path


def write_restore_graph(path: Path) -> dict:
    packages = {
        f"ForgeTrust.AppSurface.Docs/{PRERELEASE_VERSION}": {"type": "package"},
        f"ForgeTrust.AppSurface.Docs.LikeC4/{PRERELEASE_VERSION}": {"type": "package"},
    }
    graph = {
        "libraries": packages.copy(),
        "targets": {"net10.0": packages.copy()},
        "project": {"restore": {"frameworks": {"net10.0": {"projectReferences": {}}}}},
    }
    path.write_text(json.dumps(graph), encoding="utf-8")
    return graph


class FixtureTransitionTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="likec4-fixture-")
        self.addCleanup(self.temporary.cleanup)
        root = Path(self.temporary.name)
        self.project = root / "Consumer.csproj"
        self.pilot = root / "razorwire.c4"
        self.extension = root / "package-consumer.likec4"
        self.icon = root / "razorwire-runtime.svg"
        self.project_source = (
            '<Project><ItemGroup>'
            '<PackageReference Include="ForgeTrust.AppSurface.Docs" Version="$(AppSurfacePackageVersion)" />'
            '<PackageReference Include="ForgeTrust.AppSurface.Docs.LikeC4" Version="$(AppSurfacePackageVersion)" />'
            '<AppSurfaceDocsLikeC4Project Include="Architecture" Name="razorwire" />'
            '</ItemGroup></Project>'
        )
        self.project.write_text(self.project_source, encoding="utf-8")
        self.pilot.write_text("view index\ndynamic view sidebar", encoding="utf-8")
        self.extension.write_text(
            "title 'Packaged consumer overview'\npackage_deployment\nicon ./icons/razorwire-runtime.svg\n",
            encoding="utf-8",
        )
        self.icon.write_text("<svg></svg>", encoding="utf-8")

    def validate(self):
        verifier.validate_fixture(self.project, self.pilot, self.extension, self.icon)

    def test_named_cli_operations_validate_and_replace(self):
        command = [sys.executable, "-B", str(Path(verifier.__file__))]
        result = subprocess.run(
            [
                *command, "validate-fixture",
                "--project-path", str(self.project), "--pilot-path", str(self.pilot),
                "--extension-path", str(self.extension), "--icon-path", str(self.icon),
            ],
            capture_output=True, text=True, check=False,
        )
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stdout)

        result = subprocess.run(
            [*command, "replace-title", "--model-path", str(self.extension), "--title", "Rebuilt overview"],
            capture_output=True, text=True, check=False,
        )
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stdout)
        self.assertIn("title 'Rebuilt overview'", self.extension.read_text(encoding="utf-8"))

    def test_valid_fixture(self):
        self.validate()

    def test_rejects_unexpected_package_and_project_references(self):
        for item, message in (
            ('<PackageReference Include="Other" Version="1.0.0" />', "directly reference only"),
            ('<ProjectReference Include="../Other.csproj" />', "must not contain ProjectReference"),
        ):
            with self.subTest(item=item):
                self.project.write_text(self.project_source.replace("</ItemGroup>", item + "</ItemGroup>"), encoding="utf-8")
                with self.assertRaisesRegex(SystemExit, message):
                    self.validate()

    def test_rejects_incorrect_or_duplicate_model_registration(self):
        for replacement in (
            '<AppSurfaceDocsLikeC4Project Include="Other" Name="razorwire" />',
            '<AppSurfaceDocsLikeC4Project Include="Architecture" Name="other" />',
            '<AppSurfaceDocsLikeC4Project Include="Architecture" Name="razorwire" />' * 2,
        ):
            with self.subTest(replacement=replacement):
                original = '<AppSurfaceDocsLikeC4Project Include="Architecture" Name="razorwire" />'
                self.project.write_text(self.project_source.replace(original, replacement), encoding="utf-8")
                with self.assertRaisesRegex(SystemExit, "must configure the razorwire"):
                    self.validate()

    def test_rejects_missing_local_svg_content_or_reference(self):
        for extension, icon in (
            ("package_deployment", "<svg></svg>"),
            ("package_deployment\nicon ./icons/razorwire-runtime.svg", "not an SVG"),
        ):
            with self.subTest(extension=extension, icon=icon):
                self.extension.write_text(extension, encoding="utf-8")
                self.icon.write_text(icon, encoding="utf-8")
                with self.assertRaisesRegex(SystemExit, "must resolve its checked-in local SVG icon"):
                    self.validate()

    def test_replaces_title_with_utf8_and_lf(self):
        self.extension.write_bytes("café\r\ntitle 'Packaged consumer overview'\r\n".encode("utf-8"))
        verifier.replace_title(self.extension, "Rebuilt overview")
        self.assertEqual("café\ntitle 'Rebuilt overview'\n".encode("utf-8"), self.extension.read_bytes())

    def test_rejects_absent_or_duplicate_title_without_writing(self):
        marker = "title 'Packaged consumer overview'"
        for source in ("no title", marker + "\n" + marker):
            with self.subTest(source=source):
                self.extension.write_text(source, encoding="utf-8")
                with self.assertRaisesRegex(SystemExit, "deterministic LikeC4 fixture title was not found"):
                    verifier.replace_title(self.extension, "Rebuilt overview")
                self.assertEqual(source, self.extension.read_text(encoding="utf-8"))


class RestoreGraphTests(unittest.TestCase):
    def test_accepts_exact_candidate_identities_in_all_targets(self):
        with tempfile.TemporaryDirectory(prefix="likec4-restore-") as directory:
            assets_path = Path(directory) / "project.assets.json"
            graph = write_restore_graph(assets_path)
            graph["targets"]["net10.0/osx-arm64"] = graph["targets"]["net10.0"].copy()
            assets_path.write_text(json.dumps(graph), encoding="utf-8")

            self.assertEqual(
                [
                    f"ForgeTrust.AppSurface.Docs.LikeC4/{PRERELEASE_VERSION}",
                    f"ForgeTrust.AppSurface.Docs/{PRERELEASE_VERSION}",
                ],
                verifier.verify_restore_graph(assets_path, PRERELEASE_VERSION),
            )

    def test_rejects_wrong_versions_and_duplicate_case_variants_in_each_section(self):
        for section in ("libraries", "target"):
            for replacement in (
                "ForgeTrust.AppSurface.Docs/2.4.6",
                f"forgetrust.appsurface.docs/{PRERELEASE_VERSION}",
            ):
                with self.subTest(section=section, replacement=replacement):
                    with tempfile.TemporaryDirectory(prefix="likec4-restore-identity-") as directory:
                        assets_path = Path(directory) / "project.assets.json"
                        graph = write_restore_graph(assets_path)
                        entries = graph["libraries"] if section == "libraries" else graph["targets"]["net10.0"]
                        entries[replacement] = {"type": "package"}
                        assets_path.write_text(json.dumps(graph), encoding="utf-8")
                        with self.assertRaisesRegex(SystemExit, "Expected exactly"):
                            verifier.verify_restore_graph(assets_path, PRERELEASE_VERSION)

    def test_rejects_local_projects_in_graph_and_restore_metadata(self):
        for section in ("libraries", "target", "restore"):
            with self.subTest(section=section):
                with tempfile.TemporaryDirectory(prefix="likec4-restore-project-") as directory:
                    assets_path = Path(directory) / "project.assets.json"
                    graph = write_restore_graph(assets_path)
                    if section == "restore":
                        graph["project"]["restore"]["frameworks"]["net10.0"]["projectReferences"]["../local.csproj"] = {}
                    else:
                        entries = graph["libraries"] if section == "libraries" else graph["targets"]["net10.0"]
                        entries["Unrelated.Local/1.0.0"] = {"type": "project"}
                    assets_path.write_text(json.dumps(graph), encoding="utf-8")
                    with self.assertRaisesRegex(SystemExit, "project references"):
                        verifier.verify_restore_graph(assets_path, PRERELEASE_VERSION)

    def test_rejects_candidate_with_non_package_type(self):
        for section in ("libraries", "target"):
            with self.subTest(section=section):
                with tempfile.TemporaryDirectory(prefix="likec4-restore-type-") as directory:
                    assets_path = Path(directory) / "project.assets.json"
                    graph = write_restore_graph(assets_path)
                    entries = graph["libraries"] if section == "libraries" else graph["targets"]["net10.0"]
                    entries[f"ForgeTrust.AppSurface.Docs/{PRERELEASE_VERSION}"] = {"type": "reference"}
                    assets_path.write_text(json.dumps(graph), encoding="utf-8")
                    with self.assertRaisesRegex(SystemExit, "Expected exactly"):
                        verifier.verify_restore_graph(assets_path, PRERELEASE_VERSION)

    def test_rejects_missing_candidate_in_any_target_or_empty_graph(self):
        for section in ("libraries", "target", "targets"):
            with self.subTest(section=section):
                with tempfile.TemporaryDirectory(prefix="likec4-restore-missing-") as directory:
                    assets_path = Path(directory) / "project.assets.json"
                    graph = write_restore_graph(assets_path)
                    if section == "targets":
                        graph["targets"] = {}
                    else:
                        entries = graph["libraries"] if section == "libraries" else graph["targets"]["net10.0"]
                        entries.pop(f"ForgeTrust.AppSurface.Docs/{PRERELEASE_VERSION}")
                    assets_path.write_text(json.dumps(graph), encoding="utf-8")
                    with self.assertRaisesRegex(SystemExit, "Expected exactly|no libraries or targets"):
                        verifier.verify_restore_graph(assets_path, PRERELEASE_VERSION)


class GeneratedManifestTests(unittest.TestCase):
    def test_rebuilt_overview_title_is_verified_in_the_manifest(self):
        with tempfile.TemporaryDirectory(prefix="likec4-rebuilt-title-") as directory:
            output_root = Path(directory)
            manifest = write_generated_output(output_root)
            normal_receipt = verifier.verify_generated_output(output_root, PRERELEASE_VERSION)
            views = manifest["projects"][0]["views"]
            overview = next(view for view in views if view["id"] == "package_overview")
            overview["title"] = "Packed consumer rebuilt overview"
            (output_root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

            rebuilt_receipt = verifier.verify_generated_output(
                output_root,
                PRERELEASE_VERSION,
                expected_overview_title="Packed consumer rebuilt overview",
            )

            self.assertNotEqual(normal_receipt.digest, rebuilt_receipt.digest)

    def test_rejects_rebuilt_title_missing_from_overview(self):
        with tempfile.TemporaryDirectory(prefix="likec4-stale-title-") as directory:
            output_root = Path(directory)
            manifest = write_generated_output(output_root)
            views = manifest["projects"][0]["views"]
            overview = next(view for view in views if view["id"] == "package_overview")
            other_view = next(view for view in views if view["id"] == "package_deployment")
            other_view["title"] = "Packed consumer rebuilt overview"

            for title in ("Packaged consumer overview", None):
                with self.subTest(title=title):
                    if title is None:
                        overview.pop("title", None)
                    else:
                        overview["title"] = title
                    (output_root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
                    with self.assertRaisesRegex(SystemExit, "package_overview title does not match"):
                        verifier.verify_generated_output(
                            output_root,
                            PRERELEASE_VERSION,
                            expected_overview_title="Packed consumer rebuilt overview",
                        )

    def assert_published_receipt(self, output_root: Path, published_root: Path) -> None:
        receipt = verifier.verify_generated_output(output_root, PRERELEASE_VERSION, published_root)
        self.assertEqual(64, len(receipt.digest))
        self.assertEqual(1, receipt.file_count)
        self.assertEqual("viewer.mjs", receipt.bundles)

    def test_valid_output_matches_published_asset_and_returns_receipt(self):
        with tempfile.TemporaryDirectory(prefix="likec4-generated-") as directory:
            output_root, published_root = write_published_output(Path(directory))
            self.assert_published_receipt(output_root, published_root)

    def test_flat_published_layout_ignores_symlinked_unused_generation_directory(self):
        with tempfile.TemporaryDirectory(prefix="likec4-published-flat-symlink-") as directory:
            output_root, published_root = write_published_output(Path(directory))
            outside_root = Path(directory) / "outside"
            outside_root.mkdir()
            (published_root / "generated").symlink_to(outside_root, target_is_directory=True)

            self.assert_published_receipt(output_root, published_root)

    def test_valid_output_matches_published_asset_under_generation_directory(self):
        with tempfile.TemporaryDirectory(prefix="likec4-published-generation-") as directory:
            output_root, published_root = write_published_output(Path(directory), nested=True)
            self.assert_published_receipt(output_root, published_root)

    def test_checks_size_and_sha256_for_each_generated_and_published_asset(self):
        for layout in ("generated", "published-flat", "published-generation"):
            for corruption in ("same-size", "different-size"):
                with self.subTest(layout=layout, corruption=corruption):
                    with tempfile.TemporaryDirectory(prefix="likec4-integrity-") as directory:
                        output_root = Path(directory) / "output"
                        output_root.mkdir()
                        manifest = write_generated_output(output_root)
                        second = b"second asset"
                        (output_root / "generated" / "second.js").write_bytes(second)
                        manifest["files"].append({
                            "path": "second.js",
                            "sha256": hashlib.sha256(second).hexdigest(),
                            "size": len(second),
                        })
                        (output_root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
                        published_root = Path(directory) / "published"
                        published_root.mkdir()
                        (published_root / "manifest.json").write_bytes((output_root / "manifest.json").read_bytes())
                        published_assets = published_root / "generated" if layout == "published-generation" else published_root
                        published_assets.mkdir(exist_ok=True)
                        for name in ("viewer.mjs", "second.js"):
                            (published_assets / name).write_bytes((output_root / "generated" / name).read_bytes())
                        target = output_root / "generated" if layout == "generated" else published_assets
                        (target / "second.js").write_bytes(b"X" * len(second) if corruption == "same-size" else b"short")
                        with self.assertRaisesRegex(SystemExit, "SHA-256" if corruption == "same-size" else "size"):
                            verifier.verify_generated_output(output_root, PRERELEASE_VERSION, published_root)

    def test_rejects_missing_or_invalid_integrity_fields(self):
        for field, value in (("sha256", None), ("sha256", "wrong"), ("size", None), ("size", True)):
            with self.subTest(field=field, value=value):
                with tempfile.TemporaryDirectory(prefix="likec4-integrity-field-") as directory:
                    output_root = Path(directory)
                    manifest = write_generated_output(output_root)
                    if value is None:
                        del manifest["files"][0][field]
                    else:
                        manifest["files"][0][field] = value
                    (output_root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
                    with self.assertRaisesRegex(SystemExit, "SHA-256|size"):
                        verifier.verify_generated_output(output_root, PRERELEASE_VERSION)

    def test_rejects_mismatched_package_version_with_existing_diagnostic(self):
        with tempfile.TemporaryDirectory(prefix="likec4-version-") as directory:
            output_root = Path(directory)
            write_generated_output(output_root)

            with self.assertRaisesRegex(SystemExit, "does not match candidate"):
                verifier.verify_generated_output(output_root, "2.4.6-rc.2")

    def test_rejects_generation_directory_escape(self):
        with tempfile.TemporaryDirectory(prefix="likec4-generation-") as directory:
            output_root = Path(directory)
            manifest = write_generated_output(output_root)
            manifest["generationDirectory"] = "../outside"
            (output_root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

            with self.assertRaisesRegex(SystemExit, "generation directory escapes its output root"):
                verifier.verify_generated_output(output_root, PRERELEASE_VERSION)

    def test_rejects_symlinked_generation_directory_escape(self):
        with tempfile.TemporaryDirectory(prefix="likec4-generation-symlink-") as directory:
            output_root = Path(directory) / "output"
            output_root.mkdir()
            write_generated_output(output_root)
            generated_root = output_root / "generated"
            (generated_root / "viewer.mjs").unlink()
            generated_root.rmdir()
            outside_root = Path(directory) / "outside"
            outside_root.mkdir()
            generated_root.symlink_to(outside_root, target_is_directory=True)

            with self.assertRaisesRegex(SystemExit, "generation directory escapes its output root"):
                verifier.verify_generated_output(output_root, PRERELEASE_VERSION)

    def test_rejects_manifest_file_include_escape(self):
        with tempfile.TemporaryDirectory(prefix="likec4-include-") as directory:
            output_root = Path(directory)
            manifest = write_generated_output(output_root)
            manifest["files"][0]["path"] = "../outside.mjs"
            (output_root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

            with self.assertRaisesRegex(SystemExit, "manifest path escapes its generation directory"):
                verifier.verify_generated_output(output_root, PRERELEASE_VERSION)

    def test_rejects_symlinked_manifest_file_include_escape(self):
        with tempfile.TemporaryDirectory(prefix="likec4-symlink-") as directory:
            output_root = Path(directory)
            manifest = write_generated_output(output_root)
            outside_path = output_root / "outside.mjs"
            outside_path.write_bytes(b"outside")
            (output_root / "generated" / "linked.mjs").symlink_to(outside_path)
            manifest["files"][0]["path"] = "linked.mjs"
            (output_root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

            with self.assertRaisesRegex(SystemExit, "manifest path escapes its generation directory"):
                verifier.verify_generated_output(output_root, PRERELEASE_VERSION)


class StaticExportTests(unittest.TestCase):
    def test_valid_prefixed_static_export_returns_existing_receipt_shape(self):
        with tempfile.TemporaryDirectory(prefix="likec4-static-") as directory:
            export_root = Path(directory)
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            viewer_path = write_static_export(export_root, prefix)

            receipt = verifier.verify_static_export(export_root, prefix)

            expected_url = f"{prefix}/docs/architecture.html"
            self.assertEqual(str(export_root.resolve().joinpath(*expected_url.lstrip("/").split("/"))), receipt.document_path)
            self.assertEqual(expected_url, receipt.document_url)
            self.assertEqual(7, receipt.mount_count)
            self.assertEqual(viewer_path, receipt.viewer_paths)

    def test_rejects_canonical_artifact_path_escape(self):
        with tempfile.TemporaryDirectory(prefix="likec4-static-artifact-escape-") as directory:
            export_root = Path(directory)
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            write_static_export(export_root, prefix)
            route_manifest_path = export_root / ".appsurface-docs-route-manifest.json"
            route_manifest = json.loads(route_manifest_path.read_text(encoding="utf-8"))
            route_manifest["entries"][0]["canonicalArtifactPath"] = "../architecture.html"
            route_manifest_path.write_text(json.dumps(route_manifest), encoding="utf-8")

            with self.assertRaisesRegex(SystemExit, "canonical artifact escapes the export tree"):
                verifier.verify_static_export(export_root, prefix)

    def test_rejects_canonical_artifact_outside_release_docs_prefix(self):
        with tempfile.TemporaryDirectory(prefix="likec4-static-canonical-prefix-") as directory:
            export_root = Path(directory)
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            write_static_export(export_root, prefix)
            route_manifest_path = export_root / ".appsurface-docs-route-manifest.json"
            route_manifest = json.loads(route_manifest_path.read_text(encoding="utf-8"))
            for artifact in (
                "routes/architecture.html",
                f"product/docs/releases/{PRERELEASE_VERSION}-other/docs/architecture.html",
                f"product/docs/releases/{PRERELEASE_VERSION}/docs-other/architecture.html",
            ):
                with self.subTest(artifact=artifact):
                    route_manifest["entries"][0]["canonicalArtifactPath"] = artifact
                    route_manifest_path.write_text(json.dumps(route_manifest), encoding="utf-8")
                    with self.assertRaisesRegex(SystemExit, "canonical architecture URL escaped"):
                        verifier.verify_static_export(export_root, prefix)

    def test_rejects_symlinked_canonical_artifact_escape(self):
        with tempfile.TemporaryDirectory(prefix="likec4-static-artifact-symlink-") as directory:
            export_root = Path(directory) / "export"
            export_root.mkdir()
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            write_static_export(export_root, prefix)
            outside_page = Path(directory) / "outside.html"
            outside_page.write_text("outside", encoding="utf-8")
            canonical_page = export_root.joinpath(*prefix.lstrip("/").split("/"), "docs", "architecture.html")
            canonical_page.unlink()
            canonical_page.symlink_to(outside_page)

            with self.assertRaisesRegex(SystemExit, "canonical artifact escapes the export tree"):
                verifier.verify_static_export(export_root, prefix)

    def test_rejects_viewer_reference_outside_release_prefix(self):
        with tempfile.TemporaryDirectory(prefix="likec4-static-prefix-") as directory:
            export_root = Path(directory)
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            write_static_export(export_root, prefix, viewer_prefix="/product/docs/releases/2.4.5")

            with self.assertRaisesRegex(SystemExit, "escaped its release prefix"):
                verifier.verify_static_export(export_root, prefix)

    def test_rejects_viewer_traversal_and_symlink_outside_export(self):
        with tempfile.TemporaryDirectory(prefix="likec4-static-viewer-escape-") as directory:
            export_root = Path(directory) / "export"
            export_root.mkdir()
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            viewer_path = write_static_export(export_root, prefix)
            page_path = export_root.joinpath(*prefix.lstrip("/").split("/"), "docs", "architecture.html")
            page = page_path.read_text(encoding="utf-8")
            asset_path = export_root.joinpath(*viewer_path.lstrip("/").split("/"))
            outside_asset = Path(directory) / "outside.mjs"
            outside_asset.write_bytes(b"outside")
            asset_path.unlink()
            asset_path.symlink_to(outside_asset)
            with self.assertRaisesRegex(SystemExit, "viewer reference escaped the export tree"):
                verifier.verify_static_export(export_root, prefix)

            for segment in ("../outside.mjs", "%2e%2e/outside.mjs", "..%5coutside.mjs"):
                with self.subTest(segment=segment):
                    unsafe_viewer = viewer_path.replace("viewer.mjs", segment)
                    page_path.write_text(page.replace(viewer_path, unsafe_viewer), encoding="utf-8")
                    with self.assertRaisesRegex(SystemExit, "viewer reference escaped the export tree"):
                        verifier.verify_static_export(export_root, prefix)

    def test_accepts_viewer_query_and_fragment(self):
        with tempfile.TemporaryDirectory(prefix="likec4-static-viewer-query-") as directory:
            export_root = Path(directory)
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            viewer_path = write_static_export(export_root, prefix)
            page_path = export_root.joinpath(*prefix.lstrip("/").split("/"), "docs", "architecture.html")
            page = page_path.read_text(encoding="utf-8")
            page_path.write_text(page.replace(viewer_path, viewer_path + "?v=1#viewer"), encoding="utf-8")

            self.assertTrue(verifier.verify_static_export(export_root, prefix).viewer_paths.endswith("?v=1#viewer"))


class NamedCliContractTests(unittest.TestCase):
    def run_command(self, *arguments):
        return subprocess.run(
            [sys.executable, "-B", str(Path(verifier.__file__)), *arguments],
            capture_output=True, text=True, check=False,
        )

    def test_generated_returns_named_receipt_and_rejects_wrong_version(self):
        with tempfile.TemporaryDirectory(prefix="likec4-cli-generated-") as directory:
            root = Path(directory)
            write_generated_output(root)
            result = self.run_command(
                "generated", "--output-root", str(root), "--version", PRERELEASE_VERSION,
                "--expected-overview-title", "Packaged consumer overview",
            )
            self.assertEqual(0, result.returncode, result.stderr)
            receipt = json.loads(result.stdout)
            self.assertEqual({"digest", "file_count", "bundles"}, set(receipt))
            self.assertEqual(asdict(verifier.verify_generated_output(root, PRERELEASE_VERSION)), receipt)

            rejected = self.run_command("generated", "--output-root", str(root), "--version", "2.4.5")
            self.assertNotEqual(0, rejected.returncode)
            self.assertEqual("", rejected.stdout)
            self.assertIn("does not match candidate", rejected.stderr)

    def test_generated_cli_rejects_stale_overview_title_then_accepts_rebuilt_manifest(self):
        with tempfile.TemporaryDirectory(prefix="likec4-cli-title-") as directory:
            root = Path(directory)
            manifest = write_generated_output(root)
            rebuilt_title = "Packed consumer rebuilt overview"
            arguments = (
                "generated", "--output-root", str(root), "--version", PRERELEASE_VERSION,
                "--expected-overview-title", rebuilt_title,
            )

            rejected = self.run_command(*arguments)
            self.assertNotEqual(0, rejected.returncode)
            self.assertEqual("", rejected.stdout)
            self.assertIn("package_overview title does not match", rejected.stderr)

            overview = next(
                view
                for view in manifest["projects"][0]["views"]
                if view["id"] == "package_overview"
            )
            overview["title"] = rebuilt_title
            (root / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")

            accepted = self.run_command(*arguments)
            self.assertEqual(0, accepted.returncode, accepted.stderr)
            self.assertEqual({"digest", "file_count", "bundles"}, set(json.loads(accepted.stdout)))

    def test_static_returns_named_receipt_and_rejects_wrong_prefix(self):
        with tempfile.TemporaryDirectory(prefix="likec4-cli-static-") as directory:
            root = Path(directory)
            prefix = f"/product/docs/releases/{PRERELEASE_VERSION}"
            viewer_path = write_static_export(root, prefix)
            result = self.run_command("static", "--export-root", str(root), "--release-prefix", prefix)
            self.assertEqual(0, result.returncode, result.stderr)
            receipt = json.loads(result.stdout)
            self.assertEqual(
                {"document_path", "document_url", "mount_count", "viewer_paths"}, set(receipt)
            )
            self.assertEqual(asdict(verifier.verify_static_export(root, prefix)), receipt)
            self.assertEqual(viewer_path, receipt["viewer_paths"])

            rejected = self.run_command(
                "static", "--export-root", str(root), "--release-prefix", "/another-release"
            )
            self.assertNotEqual(0, rejected.returncode)
            self.assertEqual("", rejected.stdout)

    def test_compare_accepts_distinct_receipts_and_rejects_unchanged_output(self):
        normal = asdict(verifier.GeneratedReceipt("normal", 1, "viewer.mjs"))
        explicit = asdict(verifier.GeneratedReceipt("explicit", 2, "viewer.mjs"))
        result = self.run_command(
            "compare", "--normal-receipt", json.dumps(normal),
            "--explicit-receipt", json.dumps(explicit),
        )
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("", result.stdout)

        unchanged_digest = {**normal, "file_count": 2}
        rejected = self.run_command(
            "compare", "--normal-receipt", json.dumps(normal),
            "--explicit-receipt", json.dumps(unchanged_digest),
        )
        self.assertNotEqual(0, rejected.returncode)
        self.assertIn("did not update generated output", rejected.stderr)

    def test_commands_require_the_named_arguments_used_by_the_shell(self):
        for command, required in (
            ("validate-fixture", ("--project-path", "--pilot-path", "--extension-path", "--icon-path")),
            ("replace-title", ("--model-path", "--title")),
            ("generated", ("--output-root", "--version")),
            ("static", ("--export-root", "--release-prefix")),
            ("compare", ("--normal-receipt", "--explicit-receipt")),
        ):
            with self.subTest(command=command):
                result = self.run_command(command)
                self.assertEqual(2, result.returncode)
                self.assertEqual("", result.stdout)
                for argument in required:
                    self.assertIn(argument, result.stderr)


class ProofScriptContractTests(unittest.TestCase):
    script_path = Path(verifier.__file__).with_name("verify-docs-likec4-package-consumer.sh")

    def create_candidate_artifacts(self, root: Path) -> Path:
        artifacts = root / "artifacts"
        artifacts.mkdir()
        for package_name in (
            "ForgeTrust.AppSurface.Docs",
            "ForgeTrust.AppSurface.Docs.LikeC4",
            "ForgeTrust.AppSurface.Cli",
        ):
            (artifacts / f"{package_name}.{PRERELEASE_VERSION}.nupkg").write_bytes(b"candidate")
        return artifacts

    def run_proof_script(self, artifacts: Path, work_directory: Path, environment=None):
        return subprocess.run(
            [
                "bash", str(self.script_path),
                "--artifacts", str(artifacts),
                "--package-version", PRERELEASE_VERSION,
                "--work-directory", str(work_directory),
                "--report-path", str(work_directory.parent / "proof.md"),
            ],
            capture_output=True, text=True, check=False, env=environment,
        )

    def test_rejects_a_preexisting_nuget_cache_before_staging(self):
        with tempfile.TemporaryDirectory(prefix="likec4-script-cache-") as directory:
            root = Path(directory)
            artifacts = self.create_candidate_artifacts(root)
            work_directory = root / "work"
            (work_directory / "nuget-packages").mkdir(parents=True)
            (work_directory / "nuget-packages" / "stale-package.nupkg").write_bytes(b"stale")

            result = self.run_proof_script(artifacts, work_directory)

            self.assertEqual(1, result.returncode, result.stderr)
            self.assertIn("must be empty before staging", result.stderr)
            self.assertFalse((work_directory / "consumer").exists())

    def test_fails_closed_when_workspace_inspection_fails(self):
        with tempfile.TemporaryDirectory(prefix="likec4-script-find-") as directory:
            root = Path(directory)
            artifacts = self.create_candidate_artifacts(root)
            work_directory = root / "work"
            work_directory.mkdir()
            fake_bin = root / "bin"
            fake_bin.mkdir()
            fake_find = fake_bin / "find"
            fake_find.write_text("#!/bin/sh\nexit 17\n", encoding="utf-8")
            fake_find.chmod(0o755)
            environment = os.environ.copy()
            environment["PATH"] = f"{fake_bin}{os.pathsep}{environment['PATH']}"

            result = self.run_proof_script(artifacts, work_directory, environment)

            self.assertEqual(1, result.returncode, result.stderr)
            self.assertIn("Could not inspect the proof work directory", result.stderr)
            self.assertFalse((work_directory / "consumer").exists())

    def test_export_scopes_logging_override_to_handoff_startup(self):
        script = self.script_path.read_text(encoding="utf-8")
        logging_override = "Logging__LogLevel__Microsoft=Warning"
        build_command = script.index('"$tool_directory/appsurface" docs likec4 build')
        override = script.index(logging_override)
        export_command = script.index('"$tool_directory/appsurface" docs export')

        self.assertEqual(1, script.count(logging_override))
        self.assertLess(build_command, override)
        self.assertLess(override, export_command)
        self.assertIn("--startup-timeout-seconds 300", script)


class ReportTests(unittest.TestCase):
    def test_report_preserves_markdown_and_hashes_candidate_archives(self):
        with tempfile.TemporaryDirectory(prefix="likec4-report-") as directory:
            root = Path(directory)
            assets = root / "consumer" / "obj" / "project.assets.json"
            assets.parent.mkdir(parents=True)
            write_restore_graph(assets)
            version_path = root / "appsurface-version.txt"
            version_path.write_text(PRERELEASE_VERSION + "\n", encoding="utf-8")
            packages = {}
            for name, content in (
                ("docs", b"docs archive"),
                ("likec4", b"likec4 archive"),
                ("cli", b"cli archive"),
            ):
                path = root / (name + ".nupkg")
                path.write_bytes(content)
                packages[name] = str(path)

            normal = verifier.GeneratedReceipt("normal-digest", 2, "normal.mjs,other.js")
            explicit = verifier.GeneratedReceipt("explicit-digest", 3, "explicit.mjs")
            static = verifier.StaticExportReceipt(
                "/export/architecture.html", "/product/docs/architecture.html", 7, "/viewer.mjs"
            )
            consumer_lock = root / "separate-locks" / "packages.lock.json"
            nuget_packages = root / "separate-nuget" / "packages"
            npm_cache = root / "separate-npm" / "cache"
            toolchain_cache = root / "separate-toolchain" / "cache"
            arguments = dict(
                assets_path=str(assets),
                consumer_lock_path=str(consumer_lock),
                nuget_packages_directory=str(nuget_packages),
                npm_cache_directory=str(npm_cache),
                toolchain_cache_directory=str(toolchain_cache),
                version=PRERELEASE_VERSION,
                docs_path=packages["docs"],
                likec4_path=packages["likec4"],
                cli_path=packages["cli"],
                cli_version_path=str(version_path),
                normal_receipt=normal,
                explicit_receipt=explicit,
                toolchain_marker=str(root / "ready.json"),
                static_receipt=static,
            )
            expected = f"""# AppSurface Docs LikeC4 packed-consumer proof

- Candidate version: `{PRERELEASE_VERSION}`
- Consumer: copied standalone ASP.NET Core project with direct PackageReference entries and no AppSurface ProjectReference entries
- Restore: isolated candidate artifact feed for ForgeTrust packages plus nuget.org for third-party packages
- Restore lock: generated with `--force-evaluate` and verified with `--locked-mode`
- Model input: the consumer declares one nonempty LikeC4 model directory containing named and sequence views
- Build: `dotnet build` completed from the packed packages and copied a nonempty manifest and viewer bundle into the consumer output
- Normal build manifest and bundle set: `normal-digest` with 2 files including `normal.mjs,other.js`
- Cold toolchain build: first package-only Release build populated the private cache at `{root / "ready.json"}`
- Wrong-version check: the generated-manifest verifier rejected a mismatched expected integration package version
- Explicit build: the candidate CLI rebuilt the same consumer after the model title changed with npm offline mode enabled, using the prewarmed private toolchain cache
- Explicit build manifest and bundle set: `explicit-digest` with 3 files including `explicit.mjs`
- Strict static export: installed candidate CLI published the consumer with `--strict` in CDN mode under `/product/docs/releases/{PRERELEASE_VERSION}/docs` while npm offline mode was enabled
- Static page and viewer mounts: canonical route-manifest artifact `/product/docs/architecture.html` at `/export/architecture.html` contains 7 nonempty LikeC4 payloads and prefixed viewer scripts `/viewer.mjs` with nonempty exported bundles
- CLI version output: `{PRERELEASE_VERSION}`
- Package SHA-512 receipts:
  - `ForgeTrust.AppSurface.Docs.{PRERELEASE_VERSION}.nupkg`: `{hashlib.sha512(b"docs archive").hexdigest()}`
  - `ForgeTrust.AppSurface.Docs.LikeC4.{PRERELEASE_VERSION}.nupkg`: `{hashlib.sha512(b"likec4 archive").hexdigest()}`
  - `ForgeTrust.AppSurface.Cli.{PRERELEASE_VERSION}.nupkg`: `{hashlib.sha512(b"cli archive").hexdigest()}`
- Resolved AppSurface packages:
  - `ForgeTrust.AppSurface.Docs.LikeC4/{PRERELEASE_VERSION}`
  - `ForgeTrust.AppSurface.Docs/{PRERELEASE_VERSION}`
- Consumer lock file: `{consumer_lock}`
- Consumer assets graph: `{assets}`
- Private NuGet package cache: `{nuget_packages}`
- Private npm cache: `{npm_cache}`
- Private LikeC4 toolchain cache: `{toolchain_cache}`
"""
            self.assertEqual(expected, verifier.render_report(**arguments))

            report_path = root / "proof.likec4.md"
            result = subprocess.run(
                [
                    sys.executable, "-B", str(Path(verifier.__file__)), "report",
                    "--assets-path", str(assets), "--version", PRERELEASE_VERSION,
                    "--consumer-lock-path", str(consumer_lock),
                    "--nuget-packages-directory", str(nuget_packages),
                    "--npm-cache-directory", str(npm_cache),
                    "--toolchain-cache-directory", str(toolchain_cache),
                    "--docs-path", packages["docs"], "--likec4-path", packages["likec4"],
                    "--cli-path", packages["cli"], "--report-path", str(report_path),
                    "--cli-version-path", str(version_path),
                    "--normal-receipt", json.dumps(asdict(normal)),
                    "--explicit-receipt", json.dumps(asdict(explicit)),
                    "--toolchain-marker", arguments["toolchain_marker"],
                    "--static-receipt", json.dumps(asdict(static)),
                ],
                capture_output=True, text=True, check=False,
            )
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual(expected.encode("utf-8"), report_path.read_bytes())

            version_path.write_text("2.4.6\n", encoding="utf-8")
            with self.assertRaisesRegex(SystemExit, "did not report package version"):
                verifier.render_report(**arguments)


class CliDisplayVersionTests(unittest.TestCase):
    def test_accepts_exact_stable_display_version(self):
        verifier.verify_cli_display_version("1.2.3", "1.2.3")

    def test_accepts_exact_prerelease_display_version(self):
        verifier.verify_cli_display_version(PRERELEASE_VERSION, PRERELEASE_VERSION)

    def test_rejects_prefixed_or_mismatched_versions(self):
        for display_version, expected_version in (
            ("AppSurface CLI 1.2.3", "1.2.3"),
            ("1.2.30", "1.2.3"),
            ("2.4.6", PRERELEASE_VERSION),
            (f"AppSurface CLI {PRERELEASE_VERSION}", PRERELEASE_VERSION),
        ):
            with self.subTest(display_version=display_version, expected_version=expected_version):
                with self.assertRaisesRegex(SystemExit, "did not report package version"):
                    verifier.verify_cli_display_version(display_version, expected_version)


if __name__ == "__main__":
    unittest.main()
