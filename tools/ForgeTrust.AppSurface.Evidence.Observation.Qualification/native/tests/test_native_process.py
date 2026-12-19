"""Exercise command settlement and byte accounting without privilege or dispatch."""
from pathlib import Path
import tempfile
import time
import unittest
from unittest.mock import Mock, call, patch

from procedures import native_process as native


class NativeProcessTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.end = time.monotonic() + 60
        self.runner = native.Runner(Path(temporary.name), self.end)

    def test_pending_job_retries_under_same_deadline(self):
        statuses = [b"ROOT_TOOL_JOB_PENDING\n", b"ROOT_TOOL_CGROUP_SETTLED\n"]
        with patch.object(self.runner, "root_metadata", side_effect=statuses) as query, patch.object(native.time, "sleep"):
            self.runner.wait_root_settled("unit", self.end)
        self.assertEqual(query.call_args_list, [call(native.UTILITY_SETTLED, "unit", self.end)] * 2)

    def test_unknown_and_expired_responses_never_retry(self):
        for reply, end in [(b"unknown", self.end), (b"ROOT_TOOL_JOB_PENDING\n", 0)]:
            with self.subTest(reply=reply), patch.object(self.runner, "root_metadata", return_value=reply) as query:
                with self.assertRaises(native.Rejected) as failure:
                    self.runner.wait_root_settled("unit", end)
                self.assertEqual("root-utility-cgroup-unjoined", failure.exception.category)
                query.assert_called_once()

    def test_last_write_after_poll_sample_counts_against_prior_commands(self):
        def launch(*args, stdout, **kwargs):
            process = Mock(pid=1, returncode=0)
            process.wait.return_value = 0

            def complete():
                if process.poll.call_count == 1:
                    stdout.write(b"ab")
                return 0

            process.poll.side_effect = complete
            return process

        self.runner.total_bytes = 2
        with patch.object(native, "TOTAL_LOG_CAP", 3), patch.object(native.subprocess, "Popen", side_effect=launch), \
                patch.object(native, "absent", return_value=True), patch.object(native.os, "killpg") as kill:
            with self.assertRaises(native.Rejected) as failure:
                self.runner.run(["fixture"], self.end)
            self.assertEqual("command-log-bound", failure.exception.category)
            self.assertEqual(4, self.runner.total_bytes)
            kill.assert_not_called()
