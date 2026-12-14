"""Deterministic data-only checks for retained owner-death support modules.

These tests exercise Python helpers with temporary or mocked inputs. They do
not execute the dormant owner-death shell procedure or grant native credit.
"""

import builtins
import importlib.util
import io
import os
from pathlib import Path
import select
import signal
import stat
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace
import unittest
from unittest import mock

from fixture_test_support import ROOT


def load_module(name, relative):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


workspace = load_module("c1_owner_death_workspace_test", "procedures/owner-death/workspace.py")
parser = load_module("c1_owner_death_record_test", "procedures/parsers/check_owner_death_record.py")


def embedded_pidfd_helper():
    common = (ROOT / "procedures/owner-death/checkpoint-owner-death-common.sh").read_text()
    marker = "read -r -d '' OWNER_PIDFD_SIGNAL_CODE <<'OWNER_PIDFD_SIGNAL_PY' || :\n"
    start = common.index(marker) + len(marker)
    end = common.index("\nOWNER_PIDFD_SIGNAL_PY", start)
    return common[start:end]


OWNER_PIDFD_SIGNAL_CODE = embedded_pidfd_helper()


def valid_record(case):
    generation = "a" * 32
    owner_unit = f"appsurface-evidence-owner-{generation}.service"
    worker_unit = f"appsurface-evidence-worker-{generation}.service"
    phase = f"NATIVE_PRIVATE_PHASE:{case}:ACCEPTED_BLOCKED_WORK"
    owner = {"pid": 101, "starttime": 1001, "uid": 0, "gid": 0,
             "unit": owner_unit, "cgroup": "/system.slice/" + owner_unit}
    worker = {"pid": 102, "starttime": 1002, "uid": 1000, "gid": 1000,
              "unit": worker_unit, "cgroup": "/system.slice/" + worker_unit}
    active_enter = 1_000_000
    signal_usec = 10_000_000
    terminal_usec = 20_000_000 if case == "N13" else 120_000_000
    termination = {
        "owner_exited": True, "worker_exited": True,
        "owner_unit_terminal": True, "worker_unit_terminal": True,
        "owner_active_state": "failed", "worker_active_state": "failed",
        "owner_sub_state": "failed", "worker_sub_state": "failed",
        "owner_terminal_main_pid": 0, "worker_terminal_main_pid": 0,
        "owner_cgroup_empty": True, "worker_cgroup_empty": True,
        "elapsed_seconds": terminal_usec // 1_000_000,
        "from_activation_usec": terminal_usec,
        "owner_exec_main_code": 2, "owner_exec_main_status": 9,
    }
    if case == "N14":
        termination.update(owner_result="timeout", owner_exit_usec=active_enter + 120_000_000)
    return {
        "schema": "issue779-owner-death-native-fixture-v1", "case": case,
        "generation": generation, "phase_line": phase,
        "accepted_reply_committed": True, "original_request_pending": True,
        "owner": owner, "worker": worker,
        "signal": {
            "name": "SIGKILL" if case == "N13" else "SIGSTOP",
            "target_pid": owner["pid"], "pre_signal_owner": owner,
            "syscall_succeeded": True, "elapsed_seconds": 10,
            "from_activation_usec": signal_usec,
        },
        "systemd_bound": {
            "active_enter_usec": active_enter, "runtime_max_usec": 120_000_000,
            "runtime_max_show": "2min", "timeout_stop_usec": 5_000_000,
            "timeout_stop_show": "5s",
            "final_kill_policy": "SendSIGKILL=yes;FinalKillSignal=9;KillMode=control-group",
            "timer_rearmed": False, "new_acceptance": False,
        },
        "termination": termination,
        "pipes": {
            "root_stdout_eof": True, "root_stderr_eof": True,
            "stdout_bytes": len((phase + "\n").encode()), "stderr_bytes": 0,
            "stdout_sha256": "0" * 64, "stderr_sha256": "1" * 64,
            "launch_exit": 0,
        },
        "positive_files_before": 0, "positive_files_after": 0,
        "accounts": {
            "generation_bound": True, "retained": True, "reusable": False,
            "names": ["evw" + generation[:28], "evs" + generation[:28], "evr" + generation[:28]],
            "worker_uid": 1000, "worker_gid": 1000, "subject_uid": 1001,
            "subject_gid": 1001, "results_gid": 1002,
        },
        "workspace": {"generation_bound": True, "quarantined": True, "retained": True},
        "owner_death_outcome_preserved": True, "native_credit": False,
    }


class WorkspaceHardeningTests(unittest.TestCase):
    def test_copy_role_closes_source_when_target_open_fails(self):
        source_stat = mock.Mock(st_mode=stat.S_IFREG | 0o600, st_nlink=1,
                                st_uid=0, st_gid=0)
        nodes = {"directories": {"." : {}},
                 "files": {"copy.bin": {"mode": "0600", "bytes": 0, "sha256": "0" * 64}}}
        with tempfile.TemporaryDirectory() as temp:
            src, dst = Path(temp) / "source", Path(temp) / "target"
            with (mock.patch.object(workspace.Path, "lstat", return_value=source_stat),
                  mock.patch.object(workspace, "check_deadline"),
                  mock.patch.object(workspace.os, "open", side_effect=[73, OSError("target denied")]),
                  mock.patch.object(workspace.os, "close") as close):
                with self.assertRaisesRegex(OSError, "target denied"):
                    workspace.copy_role(src, dst, nodes, 1)
            close.assert_called_once_with(73)

    def test_sealed_walk_aborts_on_traversal_error(self):
        def broken_walk(_root, *, topdown, followlinks, onerror):
            self.assertTrue(topdown)
            self.assertFalse(followlinks)
            onerror(PermissionError("cannot inspect child"))
            return iter(())

        with mock.patch.object(workspace, "check_deadline"), \
             mock.patch.object(workspace.os, "walk", side_effect=broken_walk):
            with self.assertRaisesRegex(workspace.Reject, "sealed-tree-traversal"):
                workspace.verify_materialized(Path("/unused"), {"files": {}, "directories": {"."}}, 1)


class ReceiptHardeningTests(unittest.TestCase):
    def test_valid_n13_and_n14_receipts_still_validate(self):
        for case in ("N13", "N14"):
            with self.subTest(case=case):
                self.assertTrue(parser.validate(valid_record(case)))

    def test_termination_cannot_precede_signal_in_either_case(self):
        for case in ("N13", "N14"):
            with self.subTest(case=case):
                record = valid_record(case)
                record["termination"]["from_activation_usec"] = 9_999_999
                record["termination"]["elapsed_seconds"] = 9
                with self.assertRaisesRegex(ValueError, "termination-before-signal"):
                    parser.validate(record)

    def test_duplicate_json_keys_reject_at_every_object_depth(self):
        for raw in (b'{"x":1,"x":2}', b'{"outer":{"x":1,"x":2}}'):
            with self.subTest(raw=raw):
                with self.assertRaisesRegex(ValueError, "duplicate-json-key"):
                    parser.decode_receipt(raw)

    def test_receipt_read_requests_only_the_limit_plus_one_bytes(self):
        class Reader:
            requested = None

            def __enter__(self):
                return self

            def __exit__(self, *_args):
                return False

            def read(self, size):
                self.requested = size
                return b"x" * size

        reader = Reader()
        with mock.patch.object(parser.Path, "open", return_value=reader):
            with self.assertRaisesRegex(ValueError, "receipt-size"):
                parser.read_receipt("unused.json")
        self.assertEqual(parser.MAX_RECEIPT_BYTES + 1, reader.requested)


class OwnerPidfdSignalTests(unittest.TestCase):
    generation = "a" * 32
    owner_pid = 4242
    worker_pid = 4243
    owner_start = 101
    worker_start = 202
    active_enter = 2_000_000
    owner_unit = f"appsurface-evidence-owner-{generation}.service"
    worker_unit = f"appsurface-evidence-worker-{generation}.service"
    owner_cgroup = "/system.slice/" + owner_unit
    worker_cgroup = "/system.slice/" + worker_unit

    def _arguments(self, case):
        return [
            str(self.owner_pid), str(self.owner_start), "0", "0", self.owner_cgroup,
            str(self.worker_pid), str(self.worker_start), "1000", "1000", self.worker_cgroup,
            self.generation, str(self.active_enter), case, "100000",
        ]

    @staticmethod
    def _proc_stat(pid, starttime):
        fields = ["S"] + ["0"] * 18 + [str(starttime)]
        return f"{pid} (fixture process) " + " ".join(fields)

    def _run_helper(self, case, *, exited_on_poll=None, pidfd_open=None):
        props = {
            "MainPID": "{pid}", "ActiveState": "active", "SubState": "running",
            "Type": "exec", "Restart": "no", "RemainAfterExit": "no",
            "RuntimeMaxUSec": "120000000", "TimeoutStopUSec": "5000000",
            "KillMode": "control-group", "SendSIGKILL": "yes", "FinalKillSignal": "9",
            "ActiveEnterTimestampMonotonic": str(self.active_enter),
        }

        def systemctl_run(args, **_kwargs):
            unit = args[2]
            pid = self.owner_pid if unit == self.owner_unit else self.worker_pid
            stdout = "".join(f"{key}={value.format(pid=pid)}\n" for key, value in props.items())
            return SimpleNamespace(returncode=0, stdout=stdout)

        def proc_open(path, *_args, **_kwargs):
            pid = int(path.split("/")[2])
            if path.endswith("/stat"):
                starttime = self.owner_start if pid == self.owner_pid else self.worker_start
                return io.StringIO(self._proc_stat(pid, starttime))
            if path.endswith("/status"):
                uid = 0 if pid == self.owner_pid else 1000
                gid = 0 if pid == self.owner_pid else 1000
                return io.StringIO(f"Uid:\t{uid} {uid} {uid} {uid}\nGid:\t{gid} {gid} {gid} {gid}\n")
            if path.endswith("/cgroup"):
                cgroup = self.owner_cgroup if pid == self.owner_pid else self.worker_cgroup
                return io.StringIO(f"0::{cgroup}\n")
            raise AssertionError(f"unexpected file read: {path}")

        class FakePoll:
            def __init__(inner_self):
                inner_self.calls = 0
                inner_self.fd = None

            def register(inner_self, fd, _events):
                inner_self.fd = fd

            def poll(inner_self, _timeout):
                inner_self.calls += 1
                if exited_on_poll == inner_self.calls:
                    return [(inner_self.fd, select.POLLIN)]
                return []

        namespace = {"__name__": "__main__"}
        opener = pidfd_open or mock.Mock(return_value=44)
        sent = mock.Mock()
        with (
            mock.patch.object(os, "pidfd_open", opener, create=True),
            mock.patch.object(os, "close") as close,
            mock.patch.object(os, "kill", side_effect=AssertionError("numeric signal fallback")),
            mock.patch.object(os, "killpg", side_effect=AssertionError("numeric signal fallback")),
            mock.patch.object(select, "poll", FakePoll, create=True),
            mock.patch.object(signal, "pidfd_send_signal", sent, create=True),
            mock.patch.object(subprocess, "run", side_effect=systemctl_run),
            mock.patch.object(builtins, "open", side_effect=proc_open),
            mock.patch.object(sys, "platform", "linux"),
            mock.patch.object(sys, "argv", ["owner-pidfd-helper", *self._arguments(case)]),
            mock.patch.object(time, "CLOCK_BOOTTIME", 7, create=True),
            mock.patch.object(time, "clock_gettime", return_value=1.0),
        ):
            exec(compile(OWNER_PIDFD_SIGNAL_CODE, "owner-pidfd-helper", "exec"), namespace)
        return opener, sent, close

    def test_n13_and_n14_signal_only_through_verified_pidfd(self):
        for case, expected_signal in (("N13", signal.SIGKILL), ("N14", signal.SIGSTOP)):
            with self.subTest(case=case):
                opener, sent, close = self._run_helper(case)
                opener.assert_called_once_with(self.owner_pid, 0)
                sent.assert_called_once_with(44, expected_signal, None, 0)
                close.assert_called_once_with(44)

    def test_pidfd_open_failure_has_no_numeric_fallback(self):
        opener = mock.Mock(side_effect=ProcessLookupError("owner exited"))
        with self.assertRaisesRegex(ProcessLookupError, "owner exited"):
            self._run_helper("N13", pidfd_open=opener)
        opener.assert_called_once_with(self.owner_pid, 0)

    def test_pidfd_exit_readiness_after_revalidation_prevents_signal(self):
        with self.assertRaisesRegex(ValueError, "owner-exited-before-signal"):
            self._run_helper("N14", exited_on_poll=2)

    def test_helper_has_no_numeric_signal_path(self):
        self.assertNotIn("os.kill(", OWNER_PIDFD_SIGNAL_CODE)
        self.assertNotIn("os.killpg(", OWNER_PIDFD_SIGNAL_CODE)

    def test_receipt_at_limit_is_read_and_accepted_as_bytes(self):
        class Reader:
            def __enter__(self):
                return self

            def __exit__(self, *_args):
                return False

            def read(self, size):
                self.requested = size
                return b"x" * (size - 1)

        reader = Reader()
        with mock.patch.object(parser.Path, "open", return_value=reader):
            self.assertEqual(parser.MAX_RECEIPT_BYTES, len(parser.read_receipt("unused.json")))
        self.assertEqual(parser.MAX_RECEIPT_BYTES + 1, reader.requested)


if __name__ == "__main__":
    unittest.main()
