"""Validate detached command receipts and reread their two retained streams."""

import hashlib
import re


MAX_RECORD_BYTES = 8 * 1024 * 1024


def validate(commands, *, need):
    """Check the terminal result and both stream descriptions for each command."""
    need(type(commands) is list and len(commands) == 2, "packet-command-count")
    for ordinal, row in enumerate(commands):
        need(type(row) is dict and type(row.get("ordinal")) is int and row["ordinal"] == ordinal
             and type(row.get("exit")) is int and row["exit"] == 0 and row.get("waited") is True
             and row.get("group_absent") is True and row.get("forced_cleanup") is False
             and row.get("timed_out") is False and "failure" in row and row["failure"] is None
             and row.get("root_utility_cgroup_empty") is True, "packet-command-terminal")
        logs = row.get("logs")
        need(type(logs) is list and len(logs) == 2, "packet-command-stream-count")
        names = set()
        for log in logs:
            need(type(log) is dict and set(log) == {"name", "bytes", "sha256"}
                 and type(log["name"]) is str and type(log["bytes"]) is int
                 and 0 <= log["bytes"] <= MAX_RECORD_BYTES and type(log["sha256"]) is str
                 and re.fullmatch("[0-9a-f]{64}", log["sha256"]) is not None, "packet-command-stream")
            names.add(log["name"])
        need(names == {f"{ordinal:02d}-stdout.log", f"{ordinal:02d}-stderr.log"},
             "packet-command-stream-names")


def verify(output, commands, *, need, read, decode, deadline):
    """Read back both declared streams and their command record through the caller's bounded reader."""
    validate(commands, need=need)
    directory = output / "commands"
    for row in commands:
        ordinal = row["ordinal"]
        saved = decode(read(directory / f"command-{ordinal:02d}.json", MAX_RECORD_BYTES, deadline=deadline))
        need(saved == row, "aggregate-command-record")
        for log in row["logs"]:
            raw = read(directory / log["name"], MAX_RECORD_BYTES, deadline=deadline)
            need(log["sha256"] == hashlib.sha256(raw).hexdigest() and log["bytes"] == len(raw),
                 "aggregate-command-log")
