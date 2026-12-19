"""Source-bound materialization checks for the fixed N01–N03 baseline."""

import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import tarfile
import tempfile
import time
import unittest
from unittest.mock import patch

import binding
from .fixture_test_support import fixture_inputs, fixture_source

from . import REPOSITORY, ROOT


SOURCE_PREFIX = ROOT.relative_to(REPOSITORY).as_posix() + "/"


def load_module(name, relative):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


slot = load_module("c1_baseline_slot", "procedures/slot/bridge.py")
dispatcher = load_module("c1_baseline_dispatcher", "procedures/dispatcher_source.py")
retainer = load_module("c1_baseline_retainer", "procedures/retainer_source.py")


def retained_archive(entries):
    """Build a small USTAR in the supplied order, preserving duplicate names for rejection tests."""
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode="w:", format=tarfile.USTAR_FORMAT) as archive:
        for name, raw in entries:
            member = tarfile.TarInfo(name)
            member.mode, member.size = 0o600, len(raw)
            archive.addfile(member, io.BytesIO(raw))
    return output.getvalue()


class CapturedProcedures(unittest.TestCase):
    def setUp(self):
        inventory = json.loads((ROOT / "procedures/inventory.json").read_bytes())
        self.procedures = set(inventory["ports"]["None"]["procedures"])
        self.capture = {"files": {
            SOURCE_PREFIX + row["ported_path"]: {"sha256": row["ported_sha256"]}
            for row in inventory["files"] if row.get("ported_path")
        }}

        record = ROOT / "procedures/slot/records-none.py"
        self.capture["files"][record.relative_to(REPOSITORY).as_posix()] = {
            "sha256": hashlib.sha256(record.read_bytes()).hexdigest()}


class ArchiveEndTests(unittest.TestCase):
    def test_nested_n03_receipt_uses_normal_rejection(self):
        parser = load_module("c1_n03_result_test", "procedures/parsers/check_n03_result.py")
        raw = b"[" * 2000 + b"]" * 2000 + b"\n"
        with self.assertRaisesRegex(ValueError, "n03-closed-data-rejected"):
            parser.require_n03_result(raw, "a" * 40)

    def test_archive_requires_complete_zero_end_marker_and_padding(self):
        reader = load_module("c1_archive_end", "procedures/parsers/inspect_retained_archive.py")
        entries = [
            ("fixture-stdout.log", b"x"),
            ("retention-selection.json", slot.canonical({
                "schema": "issue779-native-retention-selection-v1", "selection_status": "parent-empty",
                "data_file_count": 1, "data_bytes": 1, "missing_fixed_file_count": 0,
            })),
        ]
        allowed = {name for name, _ in entries}
        raw = retained_archive(entries)
        with tarfile.open(fileobj=io.BytesIO(raw), mode="r:") as archive:
            list(archive)
            end = archive.offset
        for valid in (raw, raw[:end + 1024]):
            self.assertEqual(dict(entries), reader.unpack_members(valid, allowed, need=slot.need))
        for invalid in (raw[:end + 512], raw[:-1], raw[:end + 512] + b"x" + raw[end + 513:]):
            with self.subTest(size=len(invalid)), self.assertRaisesRegex(ValueError, "archive-end"):
                reader.unpack_members(invalid, allowed, need=slot.need)


class RetainedArchiveTests(CapturedProcedures):
    def setUp(self):
        super().setUp()
        deadline = time.monotonic() + 10
        self.reader = slot.load(slot.RETAINED_ARCHIVE_PARSER, self.capture, REPOSITORY, deadline=deadline)
        self.allowed = slot.load_records("None", self.capture, REPOSITORY, deadline=deadline).ARCHIVE_NAMES
        self.logs = [("fixture-stderr.log", b""), ("fixture-stdout.log", b"\xff")]
        self.selection = {
            "schema": "issue779-native-retention-selection-v1", "selection_status": "parent-empty",
            "data_file_count": 2, "data_bytes": 1, "missing_fixed_file_count": 45,
        }

    def unpack(self, entries):
        return self.reader.unpack_members(retained_archive(entries), self.allowed, need=slot.need)

    def test_inventory_matches_the_fixed_retainer_including_both_streams(self):
        script = retainer.materialize("None", lambda path: (ROOT / path).read_bytes()).decode()
        inner = next(line for line in script.splitlines() if line.startswith("inner=("))
        names = inner.removeprefix("inner=(").removesuffix(")").split()
        self.assertCountEqual(self.allowed, names + ["fixture-stdout.log", "fixture-stderr.log",
                                                    "retention-selection.json"])

    def test_selection_matches_data_members_only_and_preserves_raw_bytes(self):
        entries = self.logs + [("retention-selection.json", slot.canonical(self.selection))]
        self.assertEqual(dict(entries), self.unpack(entries))
        for key, values in (("data_bytes", [0, 2, True, 1.0]), ("data_file_count", [1, 3, 2.0]),
                            ("missing_fixed_file_count", [-1, 44, 46, None, "45", 45.0]),
                            ("selection_status", ["unknown"]), ("unexpected", [1])):
            for value in values:
                raw = slot.canonical({**self.selection, key: value})
                with self.subTest(key=key, value=value), self.assertRaisesRegex(ValueError, "selection-schema"):
                    self.unpack(self.logs + [("retention-selection.json", raw)])
        duplicate = b'{"data_bytes":1,' + slot.canonical(self.selection)[1:]
        with self.assertRaisesRegex(ValueError, "duplicate-json"):
            self.unpack(self.logs + [("retention-selection.json", duplicate)])

    def test_retained_reader_rejects_unknown_duplicate_unordered_missing_and_oversize_members(self):
        selection = ("retention-selection.json", slot.canonical(self.selection))
        for entries, reason in (
            ([("unexpected", b"")], "archive-node"),
            (self.logs * 2, "archive-node"),
            ([*reversed(self.logs), selection], "archive-order"),
            (self.logs, "archive-order"),
            ([("logs/n01-observer-terminal.json", bytes(4097))], "archive-node"),
            ([("logs/n03/result.json", bytes(4097))], "archive-node"),
        ):
            with self.subTest(names=[n for n, _ in entries]), self.assertRaisesRegex(ValueError, reason):
                self.unpack(entries)
        with patch.object(self.reader, "MAX_DATA_BYTES", 1):
            entries = self.logs + [selection]
            self.assertEqual(dict(entries), self.unpack(entries))
            with self.assertRaisesRegex(ValueError, "archive-total"):
                self.unpack([("fixture-stderr.log", b"x"), self.logs[1], selection])


class BaselineMaterializationTests(CapturedProcedures):
    def test_fixed_fixture_reassembles_exact_captured_bytes(self):
        raw = slot.checkpoint_source("None", REPOSITORY, self.capture,
                                     deadline=time.monotonic() + 10)
        inventory = json.loads((ROOT / "procedures/inventory.json").read_bytes())
        checkpoint, = (row for row in inventory["files"]
                       if row.get("materialized_path") == "procedures/slot/checkpoint-none.sh")
        digest = hashlib.sha256(raw).hexdigest()
        self.assertEqual("6bea4883a8a9225dec12eb20f5522b28d53b31274f25c0092ed7e5c81c83093f", digest)
        self.assertEqual(checkpoint["materialized_sha256"], digest)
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

    def test_retained_result_binds_input_and_revisions_on_each_validation(self):
        records = slot.load_records("None", self.capture, REPOSITORY, deadline=time.monotonic() + 10)
        script = slot.checkpoint_source("None", REPOSITORY, self.capture, deadline=time.monotonic() + 10).decode()
        # Exercise only the fixture's data writer. No native run or success receipt is published.
        line, = (line for line in script.splitlines() if ' >"$private/fixture-result.pending"' in line
                 and "try_bounded jq -jcS -n --arg g " in line)
        writer = line.split(' >"$private/fixture-result.pending"', 1)[0]
        setup = """
try_bounded() { "$@"; }
G=$1 n03_helper_generation=$2 source_revision=$3 base_revision=$4 policy_sha=$5 n03_result_sha256=$6
owner=appsurface-evidence-owner-$G.service worker=appsurface-evidence-worker-$G.service
n01=0 n02=1 n03_exit=0
"""
        unit_generation, input_generation = "a" * 32, "b" * 32
        for source, base in (("1" * 40, "2" * 40), ("3" * 40, "4" * 40)):
            raw = subprocess.check_output(["bash", "-c", setup + writer, "--", unit_generation,
                                           input_generation, source, base, "5" * 64, "6" * 64], timeout=5)
            members = {"fixture-result.json": raw}
            expected = dict(source=source, base=base, generation=input_generation)
            with patch.object(records, "validate_n03_archive") as check_peer:
                for field, wrong, category in (("generation", unit_generation, "fixture-generation"),
                                               ("source", base, "native-case-receipt"),
                                               ("base", source, "native-case-receipt")):
                    with self.subTest(field=field, source=source), self.assertRaises(records.Rejected) as caught:
                        records.validate(members, **{**expected, field: wrong})
                    self.assertEqual(category, caught.exception.category)
                check_peer.assert_not_called()
                records.validate(members, **expected)
                check_peer.assert_called_once_with(members, source=source, expected_hash="6" * 64)

    def test_rendered_n03_result_binds_exact_bytes_and_source(self):
        records = slot.load_records("None", self.capture, REPOSITORY, deadline=time.monotonic() + 10)
        source = "1" * 40
        script = slot.checkpoint_source("None", REPOSITORY, self.capture, deadline=time.monotonic() + 10).decode()
        writer = script[script.index("  try_bounded jq -cS -n --arg source"):]
        writer = writer.split(' >"$n03log/result.pending"', 1)[0]
        setup = 'source_revision=' + source + '\nsampled_pid=12 broker_actual_pid=13\ntry_bounded() { "$@"; }\n'
        raw = subprocess.check_output(["bash", "-c", setup + writer], timeout=5)
        digest = hashlib.sha256(raw).hexdigest()
        for data, revision in ((raw.rstrip(b"\n"), source), (raw, "2" * 40)):
            with self.assertRaisesRegex(ValueError, "n03-closed-data-rejected"):
                records.validate_n03_archive({"logs/n03/result.json": data}, source=revision,
                                             expected_hash=hashlib.sha256(data).hexdigest())

        # Use the actual sample formatter without running a worker or sampling any process.
        line, = (line for line in script.splitlines() if "issue779-n03-owned-image-sample-v1" in line)
        sample_writer = line.split(' >"$output"', 1)[0]

        def sample(pid, uid, ticks):
            setup = """
bounded() { "$@"; }
pid=$1 u1=$2:$2:$2:$2 s1=$3 g1=65534:65534:65534:65534
cg1=0::/system.slice/issue779-native-tool-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa-1.service
"""
            return subprocess.check_output(["bash", "-c", setup + sample_writer, "--", pid, uid, ticks], timeout=5)

        broker = sample("13", "1002", "20")
        members = {"logs/n03/result.json": raw, "logs/n03/worker-live.json": sample("12", "1001", "10"),
                   "logs/n03/broker-live.json": broker, "logs/n03/broker-live-after.json": broker}
        records.validate_n03_archive(members, source=source, expected_hash=digest)
        with self.assertRaises(records.Rejected) as caught:
            records.validate_n03_archive(members, source=source, expected_hash="0" * 64)
        self.assertEqual("n03-result-binding", caught.exception.category)
        members["logs/n03/broker-live-after.json"] = sample("13", "1002", "21")
        with self.assertRaises(records.Rejected) as caught:
            records.validate_n03_archive(members, source=source, expected_hash=digest)
        self.assertEqual("n03-broker-continuity", caught.exception.category)

    def test_materializer_rejects_a_changed_fragment_pin(self):
        capture = json.loads(json.dumps(self.capture))
        rel = SOURCE_PREFIX + "procedures/fragments/n03-n01-run.sh"
        capture["files"][rel]["sha256"] = "0" * 64
        with self.assertRaisesRegex(ValueError, "installed-procedure"):
            slot.checkpoint_source("None", REPOSITORY, capture, deadline=time.monotonic() + 10)

    def test_renderer_reads_only_declared_none_dependencies(self):
        used = fixture_inputs("None")
        self.assertEqual(len(used), len(set(used)))
        self.assertLessEqual(set(used), self.procedures)
        self.assertEqual({"None"}, set(json.loads((ROOT / "procedures/checkpoint-fixtures.json").read_bytes())))

    def test_fixed_programs_use_every_shell_fragment_in_the_inventory_and_checkout(self):
        prefix = "procedures/fragments/"
        used = set()

        def read(path):
            if path.startswith(prefix):
                used.add(path)
            return (ROOT / path).read_bytes()

        for renderer in (fixture_source, dispatcher, retainer):
            renderer.materialize("None", read)
        self.assertEqual({path for path in self.procedures if path.startswith(prefix)}, used)
        self.assertEqual({path.relative_to(ROOT).as_posix() for path in (ROOT / prefix).rglob("*")
                          if path.name.endswith((".sh", ".sh.in"))}, used)

    def test_renderer_rejects_other_selectors_and_extra_manifest_fields(self):
        with self.assertRaisesRegex(ValueError, "checkpoint-template-selector"):
            fixture_source.materialize("Other", self.fail)
        manifest = json.loads((ROOT / fixture_source.MANIFEST).read_bytes())
        manifest["None"]["payload"] = []

        def read(path):
            return slot.canonical(manifest) if path == fixture_source.MANIFEST else (ROOT / path).read_bytes()

        with self.assertRaisesRegex(ValueError, "checkpoint-template-fields"):
            fixture_source.materialize("None", read)

    def test_dispatcher_and_retainer_keep_their_exact_original_programs(self):
        read = lambda relative: (ROOT / relative).read_bytes()
        scripts = (
            dispatcher.materialize("None", read),
            retainer.materialize("None", read),
        )
        expected = (
            "b9c94b96ab6fe54ceeaa425e24e77ed2f270506eed2be222b7fd0dd527e6fade",
            "f79052752e7b3bca37b2d7ed797ab88ccfa69da4b8779c7dd6b305eb310d2aab",
        )
        self.assertEqual(len(scripts), len(expected))
        for raw, digest in zip(scripts, expected):
            self.assertEqual(digest, hashlib.sha256(raw).hexdigest())
            checked = subprocess.run(["bash", "-n"], input=raw, capture_output=True, check=False)
            self.assertEqual(0, checked.returncode, checked.stderr.decode("utf-8", "replace"))


if __name__ == "__main__":
    unittest.main()
