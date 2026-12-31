"""Check owner observations against simulated systemd replies without touching any host unit."""

from contextlib import nullcontext
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import call, patch

from . import load_script
from .slot_test_support import ACCOUNT_IDS, GENERATION, OWNERS, owner_members, slot_identity


class SimulatedShutdown:
    """Advance only when the observer waits. A property query never changes a unit's state."""

    CLOCK_BOOTTIME = object()
    WORK_DEADLINE = 500

    def __init__(self, worker_drain_us):
        self.now_us = 14_000_000
        self.owner_exit_us = None
        self.worker_drain_us = worker_drain_us

    def intervene(self, fd, action):
        # A suspended owner stays alive until the original runtime expires.
        self.owner_exit_us = 130_000_000 if action == 19 else self.now_us + 1_000_000

    def sleep(self, seconds):
        self.now_us += round(seconds * 1_000_000)
        if self.now_us > self.WORK_DEADLINE * 1_000_000:
            raise AssertionError("Observer kept polling past the simulated work deadline")

    def clock_gettime(self, clock):
        if clock is not self.CLOCK_BOOTTIME:
            raise AssertionError("Unexpected work deadline clock")
        return self.now_us / 1_000_000

    def monotonic_ns(self):
        return self.now_us * 1000

    def terminal(self, *, worker):
        """Return the process exit timestamp once the unit has finished draining."""
        if self.owner_exit_us is None:
            return None
        drained = self.owner_exit_us + (self.worker_drain_us if worker else 0)
        if self.now_us < drained:
            return None
        return self.owner_exit_us + (50_000 if worker else 0)


class OwnerObserverTests(TestCase):
    def setUp(self):
        self.observer = load_script("procedures/slot/observe-owner.py")
        self.owner = f"appsurface-evidence-owner-{GENERATION}.service"
        self.worker = f"appsurface-evidence-worker-{GENERATION}.service"
        self.control = f"/run/appsurface-evidence-{GENERATION}/worker/broker/control.sock"
        self.os = self.enterContext(patch.object(self.observer, "os"))
        self.os.getuid.return_value = self.os.geteuid.return_value = 0
        self.os.pidfd_open.return_value = 55
        self.signal = self.enterContext(patch.object(self.observer, "signal", SIGSTOP=19, SIGKILL=9))
        self.enterContext(patch.object(self.observer, "retain_units", return_value=nullcontext()))
        self.enterContext(patch.object(self.observer, "consumed", return_value=(1, 1234)))
        self.enterContext(patch.object(self.observer, "process",
                                       side_effect=lambda pid, *_: {124: 987123, 123: 987654}[pid]))
        root = Path(self.enterContext(TemporaryDirectory()))
        roots = {"/proc": root / "proc", "/run/appsurface-evidence-fixture": root / "fixture"}
        self.enterContext(patch.object(self.observer, "Path", side_effect=roots.__getitem__))
        stat = roots["/proc"] / "124/stat"
        stat.parent.mkdir(parents=True)
        stat.write_bytes(b"124 (owner) T ")
        self.phase = roots["/run/appsurface-evidence-fixture"] / GENERATION / "logs/n01.stderr"
        self.phase.parent.mkdir(parents=True)
        self.empty = self.enterContext(patch.object(self.observer, "check_empty"))
        self.enterContext(patch.object(self.observer, "command", side_effect=self.systemctl))
        self.owner_changes = {}
        self.worker_retry = {}

    def systemctl(self, end, verb, *args):
        if verb == "start":
            self.assertEqual(("N15", self.owner, False), (self.case, args[0], self.retried))
            self.retried = True
            return ""
        self.assertEqual("show", verb)
        flag, selection, unit = args
        self.assertEqual("--all", flag)
        keys = selection.removeprefix("--property=").split(",")
        pid = {self.owner: "124", self.worker: "123"}[unit]
        exit_us = self.clock.terminal(worker=unit == self.worker)
        stopped = exit_us is not None
        data = dict(Id=unit, LoadState="loaded", ActiveState="inactive" if stopped else "active",
                    SubState="dead" if stopped else "running", MainPID="0" if stopped else pid, ExecMainPID=pid,
                    ExecMainStartTimestampMonotonic="9000001", NRestarts="0", ControlGroup="/system.slice/" + unit)
        if unit == self.owner:
            data.update(ActiveEnterTimestampMonotonic="10000000", RuntimeMaxUSec="2min", TimeoutStopUSec="5s",
                        ConditionTimestampMonotonic="16000000" if self.retried else "9000000",
                        ConditionResult="no" if self.retried else "yes", Restart="no", RemainAfterExit="no",
                        KillMode="control-group", SendSIGKILL="yes", FinalKillSignal="9")
            data.update(self.owner_changes)
        else:
            data.update(BindsTo=self.owner, After="other.target " + self.owner)
            if self.retried:
                data.update(self.worker_retry)
        data.update(ExecMainExitTimestampMonotonic="0", Result="success", ExecMainCode="0", ExecMainStatus="0")
        if stopped:
            timeout = unit == self.owner and self.case == "N14"
            data.update(ExecMainExitTimestampMonotonic=str(exit_us), Result="timeout" if timeout else "signal",
                        ExecMainCode="2", ExecMainStatus="15" if timeout else "9")
        return "".join(f"{key}={data[key]}\n" for key in keys)

    def observe(self, case, *, worker_drain_us=500_000):
        self.case, self.retried = case, False
        self.clock = SimulatedShutdown(worker_drain_us)
        self.signal.pidfd_send_signal.side_effect = self.clock.intervene
        members = {"negative-descriptor.json": slot_identity()["descriptor_raw"]}
        owner_members(case, members, json.loads(members["negative-descriptor.json"]))
        self.phase.write_bytes(members["logs/n01.stderr"])
        with patch.object(self.observer, "time", self.clock):
            observed = self.observer.observe(case, self.clock.WORK_DEADLINE, self.control, "/host", "/entry",
                                             123, *ACCOUNT_IDS[:2])
        return observed, json.loads(members["logs/observer.stdout"])

    def test_incomplete_phase_stops_at_the_original_work_deadline(self):
        self.phase.write_bytes(b'{"schema":')
        clock = SimulatedShutdown(worker_drain_us=0)
        deadline = clock.clock_gettime(clock.CLOCK_BOOTTIME) + 0.01
        with patch.object(self.observer, "time", clock), self.assertRaisesRegex(ValueError, "owner-work-deadline"):
            self.observer.observe("N15", deadline, self.control, "/host", "/entry", 123, *ACCOUNT_IDS[:2])
        self.assertGreaterEqual(clock.clock_gettime(clock.CLOCK_BOOTTIME), deadline)
        self.signal.pidfd_send_signal.assert_not_called()

    def test_only_pending_start_retries_and_each_observation_matches_readback(self):
        for case in OWNERS:
            with self.subTest(case=case):
                observed, expected = self.observe(case)
                # Unit exit timestamps are fixed. The observer samples on the next poll.
                joined = observed.pop("joined_us")
                self.assertGreaterEqual(joined, expected.pop("joined_us"))
                self.assertLessEqual(joined, 135_000_000)
                if case == "N14":
                    suspended = observed.pop("suspended_us")
                    self.assertGreaterEqual(suspended, expected.pop("suspended_us"))
                    self.assertLess(suspended, expected["owner_exit_us"])
                if case == "N15":
                    self.assertLessEqual(joined, expected["retry"]["after_us"])
                self.assertEqual(expected, observed)
                self.assertEqual(case == "N15", self.retried)
                self.signal.pidfd_send_signal.assert_called_once_with(55, 19 if case == "N14" else 9)
                self.os.close.assert_called_once_with(55)
                self.assertEqual([call(self.owner, 124), call(self.worker, 123)] * (2 if self.retried else 1),
                                 self.empty.call_args_list)
                self.signal.reset_mock()
                self.os.reset_mock()
                self.empty.reset_mock()

    def test_waits_for_worker_group_after_both_processes_exit(self):
        # The unit finishes between polls, after both processes have already exited.
        observed, _ = self.observe("N14", worker_drain_us=4_501_000)
        self.assertEqual(130_050_000, observed["worker_exit_us"])
        self.assertGreaterEqual(observed["joined_us"], 134_501_000)
        self.assertLessEqual(observed["joined_us"], 135_000_000)

    def test_worker_still_draining_at_stop_deadline_fails(self):
        with self.assertRaisesRegex(ValueError, "owner-terminal-late"):
            self.observe("N14", worker_drain_us=5_100_000)
        self.assertGreaterEqual(self.clock.now_us, 135_000_000)
        self.empty.assert_called_once_with(self.owner, 124)

    def test_changed_owner_policy_stops_before_intervention(self):
        for key, value in (("RuntimeMaxUSec", "4min"), ("TimeoutStopUSec", "6s"), ("NRestarts", "1")):
            self.owner_changes = {key: value}
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "owner-policy|owner-properties"):
                self.observe("N14")
            self.signal.pidfd_send_signal.assert_not_called()

    def test_retry_rejects_a_second_worker_even_if_already_gone(self):
        for key, value in (("MainPID", "123"), ("ExecMainPID", "222"), ("ExecMainStartTimestampMonotonic", "17000000")):
            self.worker_retry = {key: value}
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "owner-restarted"):
                self.observe("N15")
