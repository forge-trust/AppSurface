"""Source-bound materialization checks for the fixed N01–N03 baseline."""

import hashlib
import importlib.util
import json
from pathlib import Path
import subprocess
import time
import tempfile
from unittest.mock import patch
import unittest

import binding
from fixture_test_support import ROOT, fixture_inputs, fixture_source


SOURCE_ROOT = ROOT.parents[1]
SOURCE_PREFIX = ROOT.relative_to(SOURCE_ROOT).as_posix() + "/"


def load_module(name, relative):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


slot = load_module("c1_baseline_slot", "procedures/slot/bridge.py")
dispatcher = load_module("c1_baseline_dispatcher", "procedures/dispatcher_source.py")
retainer = load_module("c1_baseline_retainer", "procedures/retainer_source.py")


class BaselineMaterializationTests(unittest.TestCase):
    def setUp(self):
        inventory = json.loads((ROOT / "procedures/inventory.json").read_bytes())
        self.procedures = set(inventory["ports"]["None"]["procedures"])
        self.capture = {"files": {
            SOURCE_PREFIX + row["ported_path"]: {"sha256": row["ported_sha256"]}
            for row in inventory["files"] if row.get("ported_path")
        }}

        record = ROOT / "procedures/slot/records-none.py"
        self.capture["files"][record.relative_to(SOURCE_ROOT).as_posix()] = {
            "sha256": hashlib.sha256(record.read_bytes()).hexdigest()}

    def test_fixed_fixture_reassembles_exact_captured_bytes(self):
        raw = slot.checkpoint_source("None", SOURCE_ROOT, self.capture,
                                     deadline=time.monotonic() + 10)
        self.assertEqual("67d8cd6761c2d97cbdc7cebb1ae7a85c57ef1f4fed9e2e51846ba45c8b97a53f",
                         hashlib.sha256(raw).hexdigest())
        self.assertEqual({"None"}, set(fixture_source.TEMPLATES))
        self.assertEqual(("N01", "N02", "N03"), binding.CASE_SETS["None"])

    def test_layout_failure_rolls_back_only_our_empty_directories(self):
        body = (ROOT / "procedures/fragments/fixture-workspace-layout.sh").read_text()
        body = body[body.index("log=$private/logs"):]
        with tempfile.TemporaryDirectory() as directory:
            script = """
set -eu
stage=stage private=private guard=guard
left() { return 0; }
fail() { echo "$1"; exit 1; }
try_bounded() {
    if [[ $1 == mkdir && $5 == private/logs ]]; then return 1; fi
    "$@"
}
""" + body
            for collision in (False, True):
                if collision:
                    (Path(directory) / "guard").mkdir()
                result = subprocess.run(["bash", "-c", script], cwd=directory, capture_output=True, timeout=5)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertEqual(b"fixture-layout\n", result.stdout)
                self.assertEqual(["guard"] if collision else [], [p.name for p in Path(directory).iterdir()])

    def test_retained_result_binds_input_separately_from_unit_generation(self):
        records = slot.load_records("None", self.capture, SOURCE_ROOT, deadline=time.monotonic() + 10)
        fixture = {"generation": "a" * 32, "input_generation": "b" * 32}
        values = {"fixture-result.json": fixture}
        with patch.object(records, "inspect_archive", return_value=values), \
                patch.object(records, "validate_native_result") as validate, patch.object(records, "validate_n03_archive"):
            args = dict(source="1"*40, base="2"*40, entry_sha="3"*64, modules={})
            with self.assertRaises(records.Rejected) as caught:
                records.validate(b"", generation=fixture["generation"], **args)
            self.assertEqual("fixture-generation", caught.exception.category)
            validate.assert_not_called()
            records.validate(b"", generation=fixture["input_generation"], **args)
            validate.assert_called_once_with(fixture)

    def test_rendered_n03_result_matches_parser_and_missing_newline_is_rejected(self):
        records = slot.load_records("None", self.capture, SOURCE_ROOT, deadline=time.monotonic() + 10)
        records.SOURCE = "1" * 40
        script = slot.checkpoint_source("None", SOURCE_ROOT, self.capture, deadline=time.monotonic() + 10).decode()
        writer = script[script.index("  try_bounded jq -cS -n --arg source"):]
        writer = writer.split(' >"$n03log/result.pending"', 1)[0]
        setup = 'source_revision=' + records.SOURCE + '\nsampled_pid=12 broker_actual_pid=13\ntry_bounded() { "$@"; }\n'
        raw = subprocess.check_output(["bash", "-c", setup + writer], timeout=5)
        for data in (raw, raw.rstrip(b"\n")):
            digest = hashlib.sha256(data).hexdigest()
            values = {"logs/n03/result.json": json.loads(data), "n03-result-raw": data,
                      "n03-result-sha256": digest, "fixture-result.json": {"n03_result_sha256": digest}}
            with patch.object(records, "require_n03_live_records") as live:
                if data.endswith(b"\n"):
                    records.validate_n03_archive(values)
                    live.assert_called_once()
                else:
                    with self.assertRaisesRegex(ValueError, "n03-closed-data-rejected"):
                        records.validate_n03_archive(values)
                    live.assert_not_called()

    def test_materializer_rejects_a_changed_fragment_pin(self):
        capture = json.loads(json.dumps(self.capture))
        rel = SOURCE_PREFIX + "procedures/fragments/n03-n01-run.sh"
        capture["files"][rel]["sha256"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "installed-procedure"):
            slot.checkpoint_source("None", SOURCE_ROOT, capture, deadline=time.monotonic() + 10)

    def test_renderer_reads_only_declared_none_dependencies(self):
        used = fixture_inputs("None")
        self.assertEqual(len(used), len(set(used)))
        self.assertLessEqual(set(used), self.procedures)
        self.assertEqual({"None"}, set(json.loads((ROOT / "procedures/checkpoint-fixtures.json").read_bytes())))

    def test_dispatcher_and_retainer_keep_their_exact_original_programs(self):
        read = lambda relative: (ROOT / relative).read_bytes()
        scripts = (
            dispatcher.materialize("None", read),
            retainer.materialize("None", read),
        )
        expected = (
            "b9c94b96ab6fe54ceeaa425e24e77ed2f270506eed2be222b7fd0dd527e6fade",
            "30e643a42b4d0d65fb77d07f34a0efdd811328240d25f4f30b8c0d11714b909f",
        )
        self.assertEqual(len(scripts), len(expected))
        for raw, digest in zip(scripts, expected):
            self.assertEqual(digest, hashlib.sha256(raw).hexdigest())
            checked = subprocess.run(["bash", "-n"], input=raw, capture_output=True, check=False)
            self.assertEqual(0, checked.returncode, checked.stderr.decode("utf-8", "replace"))


if __name__ == "__main__":
    unittest.main()
