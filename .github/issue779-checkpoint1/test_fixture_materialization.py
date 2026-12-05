"""Source-bound materialization checks for the fixed N01–N03 baseline."""

import hashlib
import importlib.util
import json
from pathlib import Path
import subprocess
import time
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

    def test_fixed_fixture_reassembles_exact_captured_bytes(self):
        raw = slot.checkpoint_source("None", SOURCE_ROOT, self.capture,
                                     deadline=time.monotonic() + 10)
        self.assertEqual("876baa089443ef246d63929cca6d35ad33f654d30483c307c943b085709ca8b5",
                         hashlib.sha256(raw).hexdigest())
        self.assertEqual({"None"}, set(fixture_source.TEMPLATES))
        self.assertEqual(("N01", "N02", "N03"), binding.CASE_SETS["None"])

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
