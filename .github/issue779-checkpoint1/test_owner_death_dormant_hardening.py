"""Deterministic data-only checks for retained owner-death support modules.

The tests run extracted Python and shell helpers with temporary or mocked
inputs. They never start the owner-death procedure or grant native credit.
"""

import builtins
import importlib.util
import io
import os
from pathlib import Path
import select
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace
import unittest
import unittest.mock as mock

from fixture_test_support import ROOT


def load_module(name, relative):
    spec = importlib.util.spec_from_file_location(name, ROOT / relative)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


workspace = load_module("c1_owner_death_workspace_test", "procedures/owner-death/workspace.py")
parser = load_module("c1_owner_death_record_test", "procedures/parsers/check_owner_death_record.py")
n03_parser = load_module("c1_n03_result_test", "procedures/parsers/check_n03_result.py")


def embedded_pidfd_helper():
    common = (ROOT / "procedures/owner-death/checkpoint-owner-death-common.sh").read_text()
    marker = "read -r -d '' OWNER_PIDFD_SIGNAL_CODE <<'OWNER_PIDFD_SIGNAL_PY' || :\n"
    start = common.index(marker) + len(marker)
    end = common.index("\nOWNER_PIDFD_SIGNAL_PY", start)
    return common[start:end]


OWNER_PIDFD_SIGNAL_CODE = embedded_pidfd_helper()


def embedded_launcher_helper():
    common = (ROOT / "procedures/owner-death/checkpoint-owner-death-common.sh").read_text()
    marker = "read -r -d '' LAUNCHER_OWNER_CODE <<'LAUNCHER_OWNER_PY' || :\n"
    start = common.index(marker) + len(marker)
    end = common.index("\nLAUNCHER_OWNER_PY", start)
    return common[start:end]


LAUNCHER_OWNER_CODE = embedded_launcher_helper()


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
    def test_sealed_tree_rejects_unlisted_policy_file(self):
        directory = SimpleNamespace(st_mode=stat.S_IFDIR | 0o555, st_uid=0, st_gid=0)
        leaf = SimpleNamespace(st_mode=stat.S_IFREG | 0o444, st_uid=0, st_gid=0, st_nlink=1)
        with (mock.patch.object(workspace, "check_deadline"),
              mock.patch.object(workspace.os, "walk", return_value=[("/unused", [], ["fixture-policy.json"])]),
              mock.patch.object(Path, "lstat", side_effect=[directory, leaf])):
            with self.assertRaisesRegex(workspace.Reject, "sealed-extra-file"):
                workspace.verify_materialized(Path("/unused"), {"files": {}, "directories": {"."}}, 1)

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
    def test_activation_clock_uses_monotonic_microseconds(self):
        common = (ROOT / "procedures/owner-death/checkpoint-owner-death-common.sh").read_text()
        helper = next(line for line in common.splitlines() if line.startswith("monotonic_usec(){"))
        script = ('set -eu\npython=$1\nbounded_exec(){ "$python" "${@:2}"; }\n'
                  + helper + '\nmonotonic_usec')
        before = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
        result = subprocess.run(["/bin/bash", "-c", script, "_", sys.executable], check=True,
                                capture_output=True, text=True, timeout=5)
        after = time.clock_gettime_ns(time.CLOCK_MONOTONIC)
        measured = int(result.stdout)
        self.assertLessEqual((before + 999) // 1000, measured)
        self.assertLessEqual(measured, (after + 999) // 1000)

    def test_shell_and_parser_share_the_original_systemd_bound(self):
        common = (ROOT / "procedures/owner-death/checkpoint-owner-death-common.sh").read_text()
        start = common.index("owner_stop_deadline_usec=$((active_enter_usec+runtime_usec))")
        end = common.index("while :; do", start)
        bound = common[start:end]
        for case, limit in (("N13", 120_000_000), ("N14", 125_000_000)):
            with self.subTest(case=case):
                script = ('set -eu\nOWNER_DEATH_CASE=$1; active_enter_usec=1000000; '
                          'runtime_usec=120000000; timeout_usec=5000000\n'
                          + bound + 'printf "%s" "$((owner_stop_deadline_usec-active_enter_usec))"')
                result = subprocess.run(["/bin/bash", "-c", script, "_", case], check=True,
                                        capture_output=True, text=True, timeout=5)
                self.assertEqual(limit, int(result.stdout))
                record = valid_record(case)
                record["termination"].update(from_activation_usec=limit, elapsed_seconds=limit // 1_000_000)
                self.assertTrue(parser.validate(record))
                record["termination"]["from_activation_usec"] += 1
                with self.assertRaisesRegex(ValueError, "termination-outside-original-systemd-bound"):
                    parser.validate(record)

    def test_signal_identity_requires_integer_types(self):
        for case in ("N13", "N14"):
            for field in ("target_pid", "pre_signal_owner"):
                with self.subTest(case=case, field=field):
                    record = valid_record(case)
                    if field == "target_pid":
                        record["signal"][field] = float(record["owner"]["pid"])
                    else:
                        record["signal"][field] = {**record["owner"], "pid": float(record["owner"]["pid"])}
                    with self.assertRaisesRegex(ValueError, "pid-starttime|signal-binding"):
                        parser.validate(record)

    def test_nested_receipts_use_normal_rejection(self):
        raw = b"[" * 2000 + b"]" * 2000 + b"\n"
        with self.assertRaisesRegex(ValueError, "n03-closed-data-rejected"):
            n03_parser.require_n03_result(raw, "a" * 40)
        # Some Python decoders can read 2,000 levels. The receipt must still fail its object check.
        with self.assertRaisesRegex(ValueError, "^receipt-(json-depth|shape)$"):
            parser.validate(parser.decode_receipt(raw))

    def test_decoder_recursion_error_uses_closed_depth_rejection(self):
        with mock.patch.object(parser.json, "loads", side_effect=RecursionError), \
             mock.patch.object(parser, "read_receipt", return_value=b"{}"), \
             mock.patch.object(sys, "argv", ["parser", "unused"]), \
             mock.patch("sys.stderr", new_callable=io.StringIO) as stderr:
            with self.assertRaisesRegex(ValueError, "^receipt-json-depth$"):
                parser.decode_receipt(b"{}")
            self.assertEqual(2, parser.main())
            self.assertEqual("OWNER_DEATH_RECORD_REJECTED:receipt-json-depth\n", stderr.getvalue())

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

    def test_guardian_group_scan_reads_binary_process_names_and_rejects_bad_groups(self):
        start = LAUNCHER_OWNER_CODE.index("def group_others():")
        end = LAUNCHER_OWNER_CODE.index("def send(", start)
        records = {
            "/proc/123/stat": b"123 (name\xff) extra) S 1 4242 0",
            "/proc/124/stat": b"124 (other) S 1 999 0",
        }
        def open_stat(path, mode):
            self.assertEqual("rb", mode)
            return io.BytesIO(records[path])

        fake_os = SimpleNamespace(path=SimpleNamespace(isdir=lambda _: True), listdir=lambda _: ["123", "124"])
        scope = {"os": fake_os, "child": 4242, "remaining": lambda: None, "open": open_stat}
        exec(compile(LAUNCHER_OWNER_CODE[start:end], "guardian-group-scan", "exec"), scope)
        self.assertEqual(1, scope["group_others"]())
        records["/proc/123/stat"] = b"123 (name\xff) S 1 999 0"
        self.assertEqual(0, scope["group_others"]())
        records["/proc/123/stat"] = b"123 (name) S 1"
        with self.assertRaisesRegex(ValueError, "proc-stat-shape"):
            scope["group_others"]()
        records["/proc/123/stat"] = b"123 (name) S 1 invalid"
        with self.assertRaises(ValueError):
            scope["group_others"]()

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
                name = b"fixture" + bytes([255]) + b") process"
                return io.BytesIO(self._proc_stat(pid, starttime).encode().replace(b"fixture process", name))
            if path.endswith("/status"):
                uid = 0 if pid == self.owner_pid else 1000
                gid = 0 if pid == self.owner_pid else 1000
                return io.StringIO(f"Uid:\t{uid} {uid} {uid} {uid}\nGid:\t{gid} {gid} {gid} {gid}\n")
            if path.endswith("/cgroup"):
                cgroup = self.owner_cgroup if pid == self.owner_pid else self.worker_cgroup
                return io.StringIO(f"0::{cgroup}\n")
            raise AssertionError(f"unexpected file read: {path}")

        class FakePoll:
            def __init__(self):
                self.calls = 0
                self.fd = None

            def register(self, fd, _events):
                self.fd = fd

            def poll(self, _timeout):
                self.calls += 1
                if exited_on_poll == self.calls:
                    return [(self.fd, select.POLLIN)]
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


class OwnerGuardianHandshakeTests(unittest.TestCase):
    child_pid = 4242

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.pidfile = Path(directory.name) / "guardian.pid"
        self.listener = mock.Mock()
        self.execute = mock.Mock()
        self.guard = compile(LAUNCHER_OWNER_CODE, "owner-launcher", "exec")
        # Use real files for exclusive PID publication. Never fork, signal, bind or run the payload.
        patches = [
            mock.patch.object(sys, "platform", "linux"),
            mock.patch.object(sys, "argv", [
                "owner-launcher", str(self.pidfile), str(self.pidfile.with_suffix(".sock")),
                str(self.pidfile.with_suffix(".ready")), "100000", "fake-systemd-run",
            ]),
            mock.patch.object(time, "CLOCK_BOOTTIME", 7, create=True),
            mock.patch.object(time, "clock_gettime", return_value=1.0),
            mock.patch.object(signal, "signal"),
            mock.patch.object(socket, "socket", return_value=self.listener),
            mock.patch.object(os, "chmod"),
            mock.patch.object(os, "pipe", return_value=(-2, -3)),
            mock.patch.object(os, "kill", side_effect=AssertionError("unexpected signal")),
            mock.patch.object(os, "killpg", side_effect=AssertionError("unexpected group signal")),
            mock.patch.object(os, "execvp", self.execute),
        ]
        for patcher in patches:
            patcher.start()
            self.addCleanup(patcher.stop)

    def _run_guardian(self, *operations):
        commands = iter(operations)
        replies = []
        gate = bytearray()
        gate_closed = False
        close_fd, write_fd = os.close, os.write

        def accept():
            # Publication must finish even when write returns a short count.
            self.assertEqual(b"4242\n", self.pidfile.read_bytes())
            self.assertEqual(0o600, stat.S_IMODE(self.pidfile.stat().st_mode))
            connection = mock.MagicMock()
            connection.recv.side_effect = io.BytesIO(f"{next(commands)} {self.child_pid}\n".encode()).read
            connection.sendall.side_effect = replies.append
            return connection, None

        def write(fd, data):
            if fd == -3:
                gate.extend(data)
                return len(data)
            return write_fd(fd, data[:2])

        def close(fd):
            nonlocal gate_closed
            if fd == -3:
                gate_closed = True
            elif fd != -2:
                close_fd(fd)

        def waitid(_kind, pid, _options):
            self.assertEqual(self.child_pid, pid)
            if gate_closed:
                return SimpleNamespace(si_code=os.CLD_EXITED, si_status=0 if gate else 125)
            return None

        self.listener.accept.side_effect = accept
        with (
            mock.patch.object(os, "fork", return_value=self.child_pid),
            mock.patch.object(os, "write", side_effect=write),
            mock.patch.object(os, "close", side_effect=close),
            mock.patch.object(os, "P_PID", 1, create=True),
            mock.patch.object(os, "WEXITED", 2, create=True),
            mock.patch.object(os, "WNOHANG", 4, create=True),
            mock.patch.object(os, "WNOWAIT", 8, create=True),
            mock.patch.object(os, "CLD_EXITED", 1, create=True),
            mock.patch.object(os, "waitid", side_effect=waitid, create=True),
            mock.patch.object(os, "waitpid", side_effect=lambda pid, _: (pid, (0 if gate else 125) << 8)) as waitpid,
            mock.patch.object(os.path, "isdir", return_value=False),
            mock.patch.object(subprocess, "run", return_value=SimpleNamespace(stdout=b"")),
        ):
            try:
                exec(self.guard, {"__name__": "__main__"})
            finally:
                self.assertTrue(gate_closed)
                waitpid.assert_called_once_with(self.child_pid, 0)
                self.execute.assert_not_called()
        return bytes(gate), replies

    def test_pid_collision_preserves_existing_record(self):
        self.pidfile.write_bytes(b"prior-record")
        with self.assertRaises(FileExistsError):
            self._run_guardian()
        self.assertEqual(b"prior-record", self.pidfile.read_bytes())
        self.listener.accept.assert_not_called()

    def test_cancel_closes_gate_and_joins_without_release_or_exec(self):
        gate, replies = self._run_guardian("cancel", "join")
        self.assertEqual(b"", gate)
        self.assertEqual([b"exited 0 125 cancelled\n", b"joined 0 125 cancelled\n"], replies)

    def test_registered_release_is_explicit_and_joined(self):
        gate, replies = self._run_guardian("state", "release", "join")
        self.assertEqual(b"S", gate)
        self.assertEqual([b"live 0 - pending\n", b"exited 0 0 released\n", b"joined 0 0 released\n"], replies)

    def _check_child_exit(self, gate):
        class ChildExit(BaseException):
            pass

        with (
            mock.patch.object(os, "fork", return_value=0),
            mock.patch.object(os, "close"),
            mock.patch.object(os, "read", return_value=gate),
            mock.patch.object(os, "_exit", side_effect=ChildExit()) as exit_call,
            mock.patch.object(os, "waitpid") as waitpid,
            mock.patch.object(os, "setsid", side_effect=OSError("setsid failed")) as setsid,
        ):
            with self.assertRaises(ChildExit):
                exec(self.guard, {"__name__": "__main__"})
        exit_call.assert_called_once_with(125)
        waitpid.assert_not_called()
        self.execute.assert_not_called()
        self.assertFalse(self.pidfile.with_suffix(".ready").exists())
        return setsid

    def test_child_exits_before_exec_when_gate_is_not_released(self):
        self._check_child_exit(b"").assert_not_called()

    def test_child_error_after_release_exits_without_parent_cleanup(self):
        self._check_child_exit(b"S").assert_called_once_with()


class OwnerGuardianShellTests(unittest.TestCase):
    def run_cleanup(self, scenario):
        common = (ROOT / "procedures/owner-death/checkpoint-owner-death-common.sh").read_text()
        start = common.index("\nlauncher_pid_wait(){") + 1
        helpers = common[start:common.index("\ncleanup(){", start)]
        launch_line = (
            '  /usr/bin/python3.12 -I -S -B -c "$LAUNCHER_OWNER_CODE" '
            '"$pidfile" "$control" "$ready" "$deadline" "$@" &'
        )
        # Use a harmless real child and interrupt this shell between spawning
        # that child and recording $!. Keep the production signal traps intact.
        test_launch_line = '''  : &
  kill -s "${scenario#interrupted-}" "$$"'''
        self.assertEqual(1, helpers.count(launch_line))
        helpers = helpers.replace(launch_line, test_launch_line)
        # Exercise the shell's registration, cancellation, join and retry logic.
        # Stub only the guardian, platform observations, timers and service calls.
        harness = r'''set -euo pipefail
scenario=$1; G=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
owner=appsurface-evidence-owner-$G.service; worker=appsurface-evidence-worker-$G.service
hard_end_ms=9000; CLEANUP_RESERVE=30; cleanup_deadline_ms=0; sleeps=0; killed=0
launch_pid=; launch_pgid=; launch_guard_pid=55; launch_gate=; launch_pid_file=launcher.pid
launch_ready_file=launcher.ready; launch_owner_socket=launcher.sock
launch_status=; launch_guard_unresolved=0; guard=alive; guard_exit=0
launcher_state=live; launcher_others=0; launcher_exit=0; gate=pending
mono_ms(){ printf '%s' "$((1000+sleeps*200))"; }
cleanup_remaining_ms(){ ((killed==0)); }
cleanup_exec(){
 case "$1" in
  sleep)
   sleeps=$((sleeps+1))
   case "$scenario:$sleeps" in
    pending:1) : >"$launch_pid_file" ;;
    pending:2) printf 4242 >>"$launch_pid_file" ;;
    pending:3) printf '\n' >>"$launch_pid_file" ;;
    ready-partial:1) printf '\n' >>"$launch_ready_file" ;;
   esac ;;
  systemctl) echo "$2" ;;
  *) return 1 ;;
 esac
}
stat(){
 [[ $1 == -c && $3 == -- ]] || return 1
 case "$2" in
  '%d:%i:%u:%g:%a:%h') printf '1:2:0:0:600:1' ;;
  '%d:%i:%u:%g:%a:%h:%s') printf '1:2:0:0:600:1:%d' "$(wc -c <"$4")" ;;
  *) return 1 ;;
 esac
}
cleanup_guard_exited(){ [[ $guard == exited ]]; }
wait(){
 echo "wait:$1"
 if [[ $scenario == interrupted-INT || $scenario == interrupted-TERM ]]; then
  builtin wait "$1"
 else
  return "$guard_exit"
 fi
}
launcher_owner_call(){
 echo "$1"
 case "$1" in
  state) launch_gate=$gate ;;
  cancel) gate=cancelled; launch_gate=$gate; launcher_state=exited; launcher_exit=125 ;;
  join) guard=exited; launcher_state=joined ;;
  term) if [[ $scenario != retry-exhausted ]]; then launcher_state=exited; fi ;;
  kill) killed=1 ;;
  *) return 1 ;;
 esac
}
cleanup_targets(){ echo probe; CLEANUP_TARGET_LIST=(); }
cleanup_wait_settled(){
 echo settled
 if [[ $scenario == stop-timeout && $1 != "$cleanup_deadline_ms" ]]; then return 1; fi
}
case "$scenario" in
 pending) ;;
 clean-no-pid) guard=exited ;;
 nonzero-guard) guard=exited; guard_exit=9 ;;
 interrupted-INT|interrupted-TERM)
  launch_guard_pid=
  trap 'exit 1' INT TERM
  original_traps=$(trap -p INT TERM)
  if launcher_owner_start "$launch_pid_file" "$launch_owner_socket" \
     "$launch_ready_file" "$hard_end_ms" /bin/true; then
   echo unexpected-launch-success
   exit 2
  fi
  [[ $launch_start_interrupted == 1 && $launch_guard_pid == "$!" && -z $launch_pid ]] || exit 3
  [[ $(trap -p INT TERM) == "$original_traps" ]] || exit 4
  printf '4242\n' >"$launch_pid_file"
  echo "startup-interrupted:$launch_guard_pid" ;;
 *)
  launch_pid=4242; launch_gate=released; gate=released
  case "$scenario" in
   ready-partial) printf 4242 >"$launch_ready_file" ;;
   ready-extra) printf '4242\n999\n' >"$launch_ready_file" ;;
   ready-mismatch) printf '7777\n' >"$launch_ready_file" ;;
  esac ;;
esac
rc=0; premeasurement_cleanup || rc=$?
echo "result:$rc:$launch_guard_unresolved:$launch_pid:$launch_guard_pid:$launch_status"
'''
        with tempfile.TemporaryDirectory() as temp:
            result = subprocess.run(
                ["/bin/bash", "--noprofile", "--norc", "-c", helpers + "\n" + harness, "test-shell", scenario],
                cwd=temp, capture_output=True, text=True, timeout=10,
            )
        self.assertEqual(0, result.returncode, result.stderr)
        return result.stdout.splitlines()

    def assert_pending_join(self, events, guard_pid):
        self.assertIn("cancel", events)
        self.assertNotIn("release", events)
        self.assertLess(events.index("cancel"), events.index("join"))
        self.assertLess(events.index("join"), events.index(f"wait:{guard_pid}"))
        self.assertLess(events.index(f"wait:{guard_pid}"), events.index("probe"))
        self.assertEqual("result:0:0:::125", events[-1])

    def test_pending_child_waits_for_complete_pid_and_joins_before_first_probe(self):
        self.assert_pending_join(self.run_cleanup("pending"), "55")

    def test_interrupt_during_launcher_start_is_deferred_and_joined_before_probe(self):
        for signal_name in ("INT", "TERM"):
            with self.subTest(signal=signal_name):
                events = self.run_cleanup(f"interrupted-{signal_name}")
                self.assertRegex(events[0], r"^startup-interrupted:[1-9][0-9]*$")
                self.assert_pending_join(events, events[0].split(":")[1])

    def test_exit_before_pid_reaps_guard_once_and_requires_success(self):
        self.assertEqual(["wait:55", "probe", "settled", "probe", "result:0:0:::0"],
                         self.run_cleanup("clean-no-pid"))
        self.assertEqual(["wait:55", "result:1:1:::9"], self.run_cleanup("nonzero-guard"))

    def test_ready_child_joins_before_settlement_even_when_marker_is_written_in_parts(self):
        events = self.run_cleanup("ready-partial")
        self.assertLess(events.index("wait:55"), events.index("settled"))
        self.assertEqual("result:0:0:::0", events[-1])

    def test_invalid_ready_record_is_never_retried(self):
        for scenario in ("ready-extra", "ready-mismatch"):
            with self.subTest(scenario=scenario):
                self.assertEqual(["probe", "result:1:0:4242:55:"], self.run_cleanup(scenario))

    def test_released_child_without_marker_retries_after_settlement_and_joins_before_final_probe(self):
        for scenario, settlement in (("released-retry", ["settled"]), ("stop-timeout", ["settled", "probe", "settled"])):
            with self.subTest(scenario=scenario):
                events = self.run_cleanup(scenario)
                self.assertEqual(["probe", "state", *settlement,
                    "state", "term", "state", "join", "wait:55", "probe", "result:0:0:::0",
                ], events)

    def test_exhausted_retry_fails_without_claiming_a_join(self):
        events = self.run_cleanup("retry-exhausted")
        self.assertIn("kill", events)
        self.assertNotIn("join", events)
        self.assertEqual("result:1:0:4242:55:", events[-1])


if __name__ == "__main__":
    unittest.main()
