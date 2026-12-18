"""Focused validation tests for the packed LikeC4 consumer proof."""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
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

            self.assertNotEqual(normal_receipt.split("\t")[0], rebuilt_receipt.split("\t")[0])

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

    def test_valid_output_matches_published_asset_and_returns_receipt(self):
        with tempfile.TemporaryDirectory(prefix="likec4-generated-") as directory:
            output_root = Path(directory) / "generated-output"
            output_root.mkdir()
            write_generated_output(output_root)
            published_root = Path(directory) / "published-output"
            published_root.mkdir()
            (published_root / "manifest.json").write_bytes((output_root / "manifest.json").read_bytes())
            (published_root / "viewer.mjs").write_bytes((output_root / "generated" / "viewer.mjs").read_bytes())

            receipt = verifier.verify_generated_output(
                output_root,
                PRERELEASE_VERSION,
                published_root,
            )

            digest, file_count, bundles = receipt.split("\t")
            self.assertEqual(64, len(digest))
            self.assertEqual("1", file_count)
            self.assertEqual("viewer.mjs", bundles)

    def test_flat_published_layout_ignores_symlinked_unused_generation_directory(self):
        with tempfile.TemporaryDirectory(prefix="likec4-published-flat-symlink-") as directory:
            output_root = Path(directory) / "generated-output"
            output_root.mkdir()
            write_generated_output(output_root)
            published_root = Path(directory) / "published-output"
            published_root.mkdir()
            (published_root / "manifest.json").write_bytes((output_root / "manifest.json").read_bytes())
            (published_root / "viewer.mjs").write_bytes((output_root / "generated" / "viewer.mjs").read_bytes())
            outside_root = Path(directory) / "outside"
            outside_root.mkdir()
            (published_root / "generated").symlink_to(outside_root, target_is_directory=True)

            receipt = verifier.verify_generated_output(
                output_root,
                PRERELEASE_VERSION,
                published_root,
            )

            digest, file_count, bundles = receipt.split("\t")
            self.assertEqual(64, len(digest))
            self.assertEqual("1", file_count)
            self.assertEqual("viewer.mjs", bundles)

    def test_valid_output_matches_published_asset_under_generation_directory(self):
        with tempfile.TemporaryDirectory(prefix="likec4-published-generation-") as directory:
            output_root = Path(directory) / "generated-output"
            output_root.mkdir()
            write_generated_output(output_root)
            published_root = Path(directory) / "published-output"
            published_root.mkdir()
            (published_root / "manifest.json").write_bytes((output_root / "manifest.json").read_bytes())
            published_generation = published_root / "generated"
            published_generation.mkdir()
            (published_generation / "viewer.mjs").write_bytes(
                (output_root / "generated" / "viewer.mjs").read_bytes()
            )

            receipt = verifier.verify_generated_output(
                output_root,
                PRERELEASE_VERSION,
                published_root,
            )

            digest, file_count, bundles = receipt.split("\t")
            self.assertEqual(64, len(digest))
            self.assertEqual("1", file_count)
            self.assertEqual("viewer.mjs", bundles)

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

            document_path, document_url, mount_count, viewer_paths = receipt.split("\t", 3)
            expected_url = f"{prefix}/docs/architecture.html"
            self.assertEqual(str(export_root.resolve().joinpath(*expected_url.lstrip("/").split("/"))), document_path)
            self.assertEqual(expected_url, document_url)
            self.assertEqual("7", mount_count)
            self.assertEqual(viewer_path, viewer_paths)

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

            self.assertTrue(verifier.verify_static_export(export_root, prefix).endswith("?v=1#viewer"))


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
