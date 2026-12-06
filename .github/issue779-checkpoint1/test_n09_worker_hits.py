"""Portable data checks; synthetic records here are not native evidence."""

import io
from pathlib import Path
import stat
import sys
import tarfile
import tempfile
import time
import unittest
from types import SimpleNamespace
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import binding
import observation_worker_hits as worker_hits


GENERATION = "c" * 32
WORKFLOW = "unit-test-workflow"
SOURCE = "a" * 40
SOURCE_CAPTURE = "b" * 64
BUILD_RECEIPT = "c" * 64
PROCEDURE = "d" * 64


def _archive(members):
    stream = io.BytesIO()
    with tarfile.open(fileobj=stream, mode="w:", format=tarfile.USTAR_FORMAT) as archive:
        for name, raw in sorted(members.items()):
            entry = tarfile.TarInfo(name)
            entry.size = len(raw)
            entry.mode = 0o600
            entry.uid = entry.gid = entry.mtime = 0
            archive.addfile(entry, io.BytesIO(raw))
    return stream.getvalue()


def _archive_members():
    fixture = binding.canonical({
        "schema": worker_hits.FIXTURE_SCHEMAS["N09"],
        "generation": GENERATION,
        "root_launch_exit": 1,
        "fixture_processes_joined": True,
        "fresh_generated_groups_empty": True,
    })
    live = binding.canonical({"pid": 4321})
    return {"fixture-result.json": fixture, "worker-live.json": live}


def _handoff(*, source=SOURCE, workflow=WORKFLOW, stale_evidence_digest=False,
             wrong_archive_digest=False):
    archive_raw = _archive(_archive_members())
    evidence = {
        "schema": "issue779-checkpoint1-n09-evidence-v1",
        "selector": "N09",
        "workflow_identity": workflow,
        "procedure_sha256": PROCEDURE,
        "source": source,
        "source_capture_sha256": SOURCE_CAPTURE,
        "build_receipt_sha256": BUILD_RECEIPT,
        "archive_bytes": len(archive_raw),
        "archive_sha256": "0" * 64 if wrong_archive_digest else binding.digest(archive_raw),
    }
    evidence_raw = binding.canonical(evidence)
    case_evidence_digest = binding.digest(evidence_raw)
    if stale_evidence_digest:
        evidence_raw = b" " + evidence_raw
    result = {
        "selector": "N09",
        "source": SOURCE,
        "source_capture_sha256": SOURCE_CAPTURE,
        "build_receipt_sha256": BUILD_RECEIPT,
        "cases": [{
            "case": "N09",
            "passed": True,
            "skipped": False,
            "procedure_sha256": PROCEDURE,
            "evidence_sha256": case_evidence_digest,
        }],
    }
    files = {
        "result.json": binding.canonical(result),
        "N09-evidence.json": evidence_raw,
        "native-private.tar": archive_raw,
    }
    return result, files, archive_raw


class N09WorkerArchiveHandoffDataControls(unittest.TestCase):
    def _read_fixture(self, *, source=SOURCE, workflow=WORKFLOW,
                      stale_evidence_digest=False, wrong_archive_digest=False):
        result, files, _ = _handoff(source=source, workflow=workflow,
                                    stale_evidence_digest=stale_evidence_digest,
                                    wrong_archive_digest=wrong_archive_digest)
        with tempfile.TemporaryDirectory() as temporary:
            output = Path(temporary).resolve()
            actual_lstat = Path.lstat

            def read_file(path, _maximum, *, deadline):
                self.assertGreater(deadline, time.monotonic())
                return files[path.name]

            def lstat(path):
                if path == output:
                    # Isolate the byte-binding test from the native root-custody
                    # check. This synthetic stat does not model native custody.
                    return SimpleNamespace(st_mode=stat.S_IFDIR | 0o700, st_uid=0, st_gid=0)
                return actual_lstat(path)

            with (patch.object(worker_hits, "_read_native_file", side_effect=read_file),
                  patch.object(Path, "lstat", autospec=True, side_effect=lstat)):
                return worker_hits.read_n09_fixture(
                    output, result, WORKFLOW, deadline=time.monotonic() + 5)

    def test_archive_reader_returns_only_bounded_fixture_and_live_members(self):
        members = _archive_members()
        fixture_raw, live = worker_hits.read_n09_archive(
            _archive(members), deadline=time.monotonic() + 5)
        self.assertEqual(fixture_raw, members["fixture-result.json"])
        self.assertEqual(live, {"pid": 4321})

    def test_archive_without_worker_live_member_is_rejected(self):
        fixture = _archive_members()["fixture-result.json"]
        with self.assertRaises(ValueError):
            worker_hits.read_n09_archive(
                _archive({"fixture-result.json": fixture}), deadline=time.monotonic() + 5)

    def test_evidence_byte_digest_must_match_completed_result(self):
        with self.assertRaises(ValueError):
            self._read_fixture(stale_evidence_digest=True)

    def test_evidence_source_and_workflow_must_match_completed_result(self):
        with self.subTest("source"):
            with self.assertRaises(ValueError):
                self._read_fixture(source="e" * 40)
        with self.subTest("workflow"):
            with self.assertRaises(ValueError):
                self._read_fixture(workflow="different-workflow")

    def test_evidence_archive_digest_must_match_exact_archive_bytes(self):
        with self.assertRaises(ValueError):
            self._read_fixture(wrong_archive_digest=True)

    def test_fixture_joined_predicates_keep_selector_specific_terminals(self):
        n09 = {"schema": worker_hits.FIXTURE_SCHEMAS["N09"], "generation": GENERATION,
               "root_launch_exit": 1, "fixture_processes_joined": True,
               "fresh_generated_groups_empty": True}
        self.assertTrue(worker_hits.fixture_joined(n09, "N09"))
        self.assertFalse(worker_hits.fixture_joined({**n09, "root_launch_exit": True}, "N09"))
        self.assertFalse(worker_hits.fixture_joined({**n09, "fixture_processes_joined": False}, "N09"))
        for selector in ("None", "N12"):
            completed = {"schema": worker_hits.FIXTURE_SCHEMAS[selector], "n01_exit": 0,
                         "owned_process_groups_joined": True}
            self.assertTrue(worker_hits.fixture_joined(completed, selector))
            self.assertFalse(worker_hits.fixture_joined({**completed, "n01_exit": False}, selector))


if __name__ == "__main__":
    unittest.main()
