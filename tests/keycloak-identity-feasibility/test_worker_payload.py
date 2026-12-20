from pathlib import Path
import tempfile
import unittest
import warnings
from zipfile import ZipFile

from worker_payload import (PURE_LIBRARY, WORKER_PREFIX, read_worker_payload_entries,
                            verify_staged_worker_payload, worker_payload_target, write_worker_payload)


class WorkerPayloadTargetTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.payload = self.root / "payload"
        self.payload.mkdir()

    def test_accepts_a_nested_payload_file(self):
        target = worker_payload_target(self.payload, "runtimes/worker.dll")
        self.assertEqual(self.payload / "runtimes" / "worker.dll", target)

    def test_writes_nested_payload_files(self):
        write_worker_payload(self.payload, {"runtimes/linux-x64/worker.dll": b"worker"})

        self.assertEqual(b"worker", (self.payload / "runtimes/linux-x64/worker.dll").read_bytes())

    def test_composition_payload_rejects_conflicting_existing_bytes(self):
        candidate = self.payload / PURE_LIBRARY
        candidate.write_bytes(b"composition candidate")

        with self.assertRaisesRegex(ValueError, "worker/pure candidate mismatch"):
            write_worker_payload(
                self.payload,
                {PURE_LIBRARY: b"different worker payload"},
                reject_existing_mismatch=True,
            )

        self.assertEqual(b"composition candidate", candidate.read_bytes())

    def test_rejects_invalid_payload_paths(self):
        for name in ("", str(self.root / "worker.dll"), "../worker.dll"):
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "unsafe package entry"):
                worker_payload_target(self.payload, name)

    def test_rejects_a_destination_outside_the_payload(self):
        link = self.payload / "linked"
        link.symlink_to(self.root, target_is_directory=True)
        with self.assertRaisesRegex(ValueError, "unsafe package entry"):
            worker_payload_target(self.payload, "linked/worker.dll")

    def test_reads_only_nested_worker_files(self):
        archive = self.root / "adapter.nupkg"
        with ZipFile(archive, "w") as package:
            package.writestr("lib/net10.0/unrelated.dll", b"unrelated")
            package.writestr(WORKER_PREFIX + "runtimes/", b"")
            package.writestr(WORKER_PREFIX + "runtimes/worker.dll", b"worker")
        with ZipFile(archive) as package:
            self.assertEqual({"runtimes/worker.dll": b"worker"}, read_worker_payload_entries(package))

    def test_staged_worker_payload_must_match_archive_names_and_bytes(self):
        payload = {"Data.bin": b"same", "data.bin": b"same"}
        staged = self.root / "staged"
        staged.mkdir()
        (staged / "Data.bin").write_bytes(b"same")
        with self.assertRaisesRegex(ValueError, "differs from archive"):
            verify_staged_worker_payload(staged, payload)
        (staged / "data.bin").write_bytes(b"same")
        if (staged / "Data.bin").samefile(staged / "data.bin"):
            with self.assertRaisesRegex(ValueError, "differs from archive"):
                verify_staged_worker_payload(staged, payload)
        else:
            verify_staged_worker_payload(staged, payload)

    def test_staged_worker_payload_requires_a_regular_file_tree(self):
        with self.assertRaisesRegex(ValueError, "must be a directory"):
            verify_staged_worker_payload(self.root / "missing", {})

        staged = self.root / "staged"
        staged.mkdir()
        (staged / "worker.dll").write_bytes(b"wrong")
        with self.assertRaisesRegex(ValueError, "differs from archive"):
            verify_staged_worker_payload(staged, {"worker.dll": b"right"})

    def test_duplicate_archive_entries_fail(self):
        archive = self.root / "adapter.nupkg"
        member = WORKER_PREFIX + "worker.dll"
        with ZipFile(archive, "w") as package, warnings.catch_warnings():
            warnings.simplefilter("ignore", UserWarning)
            package.writestr(member, b"first")
            package.writestr(member, b"second")
        with ZipFile(archive) as package, self.assertRaisesRegex(ValueError, "duplicate worker payload entry"):
            read_worker_payload_entries(package)
