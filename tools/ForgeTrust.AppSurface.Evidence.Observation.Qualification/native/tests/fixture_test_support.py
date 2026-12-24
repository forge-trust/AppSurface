"""Shared input, rendering and receipt helpers for the portable native fixture tests."""

import hashlib
import io
import json
from pathlib import Path
import subprocess
import tarfile
import unittest

from procedures import fixture_source
from procedures.slot import bridge

from . import REPOSITORY, ROOT


SOURCE_PREFIX = ROOT.relative_to(REPOSITORY).as_posix() + "/"
MATERIALIZER = "procedures/fixture_source.py"
COMMAND_RECEIPTS = "procedures/command_receipts.py"

SCRIPTS = {ROOT / f"procedures/slot/checkpoint-{case.lower()}.sh": case for case in fixture_source.SELECTORS}


def fixture_inputs(case):
    """Record the renderer's source reads for a detached capture."""
    inputs = [MATERIALIZER]

    def read_source(rel):
        inputs.append(rel)
        return (ROOT / rel).read_bytes()

    fixture_source.materialize(case, read_source)
    return tuple(inputs)


def command_receipt_capture():
    """Capture the real command-receipt module for detached bridge tests."""
    path = ROOT / COMMAND_RECEIPTS
    relative = path.relative_to(REPOSITORY).as_posix()
    return {"files": {relative: {"sha256": hashlib.sha256(path.read_bytes()).hexdigest()}}}


def read_fixture_text(path):
    """Read a logical checkpoint through the same renderer as native dispatch."""
    path = Path(path).resolve()
    case = SCRIPTS.get(path)
    if case is None:
        return path.read_text()
    return fixture_source.materialize(case, lambda rel: (ROOT / rel).read_bytes()).decode("utf-8")


def retained_archive(entries):
    """Build a small USTAR in the supplied order, preserving duplicate names for rejection tests."""
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode="w:", format=tarfile.USTAR_FORMAT) as archive:
        for name, raw in entries:
            member = tarfile.TarInfo(name)
            member.mode, member.size = 0o600, len(raw)
            archive.addfile(member, io.BytesIO(raw))
    return output.getvalue()


def peer_members(script, source):
    """Format the genuine N03 records with detached identities for both slot procedures."""
    writer = script[script.index("  try_bounded jq -cS -n --arg source"):]
    writer = writer.split(' >"$n03log/result.pending"', 1)[0]
    setup = 'source_revision=' + source + '\nsampled_pid=12 broker_actual_pid=13\ntry_bounded() { "$@"; }\n'
    raw = subprocess.check_output(["bash", "-c", setup + writer], timeout=5)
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
    return members, sample


class CapturedProcedures(unittest.TestCase):
    def setUp(self):
        inventory = json.loads((ROOT / "procedures/inventory.json").read_bytes())
        self.ports = inventory["ports"]
        self.capture = {"files": {
            SOURCE_PREFIX + row["ported_path"]: {"sha256": row["ported_sha256"]}
            for row in inventory["files"] if row.get("ported_path")
        }}

        record = ROOT / "procedures/slot/records-none.py"
        self.capture["files"][record.relative_to(REPOSITORY).as_posix()] = {
            "sha256": hashlib.sha256(record.read_bytes()).hexdigest()}


def write_command_receipts(root):
    """Retain both exact command log pairs for detached packet tests."""
    (root / "commands").mkdir(mode=0o700)
    rows = []
    for ordinal in range(2):
        logs = []
        for stream, raw in (("stdout", b""), ("stderr", b"retained data\n")):
            name = f"{ordinal:02d}-{stream}.log"
            (root / "commands" / name).write_bytes(raw)
            logs.append({"name": name, "bytes": len(raw), "sha256": bridge.sha(raw)})
        row = {"ordinal": ordinal, "exit": 0, "waited": True, "group_absent": True,
               "forced_cleanup": False, "timed_out": False, "failure": None,
               "root_utility_cgroup_empty": True, "logs": logs}
        rows.append(row)
        (root / "commands" / f"command-{ordinal:02d}.json").write_bytes(bridge.canonical(row))
    return rows
