#!/usr/bin/env python3
"""Checks private fixture markers and observes build outputs without changing them."""

import hashlib
import os
import pathlib
import stat
import sys
import time


def phase(state, arguments):
    """Count actual project commands independently of the MSBuild observer."""
    command = arguments[arguments.index("--") + 1:]
    if command[0] != "dotnet" or command[1] == "msbuild":
        return
    verb = command[1]
    if verb == "test":
        if not {"--no-restore", "--no-build"}.issubset(command):
            raise ValueError("Unexpected test switches")
        verb = "discover" if "--list-tests" in command else "run"
    elif verb == "build" and "--no-restore" not in command:
        raise ValueError("Unexpected implicit restore")
    with (state / "commands").open("a") as stream:
        stream.write(verb + "\n")


def collect(state):
    """Read only bounded synthetic marker lines from the completed phase."""
    scratch = pathlib.Path.cwd()
    if scratch.parent != state or not scratch.name.startswith("phase-"):
        return
    try:
        fd = os.open(scratch / "appsurface-markers", os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    except FileNotFoundError:
        return
    with os.fdopen(fd, "rb") as stream:
        meta = os.fstat(fd)
        if not stat.S_ISREG(meta.st_mode) or meta.st_nlink != 1 or meta.st_size > 1024:
            raise ValueError("Unexpected marker file")
        rows = stream.read(1025).splitlines()
    if sorted(rows) != [b"hidden", b"pass-one", b"row-1", b"row-2"]:
        raise ValueError("Unexpected fixture markers")
    with (state / "markers").open("xb") as stream:
        stream.write(b"\n".join(rows) + b"\n")


def markers(state):
    root = state / "markers"
    if root.is_file():
        return root.read_text().splitlines()
    if root.is_dir():
        return [line for path in root.rglob("*") if path.is_file() for line in path.read_text().splitlines()]
    return []


def native_rejection(state):
    """Require the unsafe build to reach validation and stop before discovery."""
    if (state / "commands").read_text().splitlines() != ["restore", "build"]:
        raise ValueError("Expected only restore and build for the unsafe native control")
    if markers(state):
        raise ValueError("Unexpected case markers")


def inventory(source):
    project = source / "tests" / "Pilot.Tests"
    digest = hashlib.sha256()
    for role in ("bin", "obj"):
        root = project / role
        if not root.is_dir():
            raise ValueError(f"Missing {role} directory")
        for path in sorted(root.rglob("*")):
            if path.is_symlink():
                raise ValueError("Unexpected linked output")
            if path.is_file():
                stat = path.stat()
                digest.update(str(path.relative_to(project)).encode() + b"\0")
                digest.update(f"{stat.st_size}:{stat.st_mtime_ns}:".encode())
                digest.update(hashlib.sha256(path.read_bytes()).digest())
    return digest.hexdigest()


def substitution(source, pristine, expected):
    """Attribute the inventory failure privately without exposing controller paths."""
    def files(root):
        result = {}
        for path in root.rglob("*"):
            if path.is_symlink():
                raise ValueError("Unexpected linked entry")
            if path.is_file():
                result[path.relative_to(root).as_posix()] = hashlib.sha256(path.read_bytes()).digest()
        return result

    original, clone = files(pristine), files(source)
    if original.keys() != clone.keys() or {name for name in original if original[name] != clone[name]} != {expected}:
        raise ValueError("Expected only the selected native dependency to differ")
    print("Single substitution verified for libpilot_native.so")


def handoff(state):
    """Block the next cancellable Docker call after discovery until the owner stops it."""
    commands = state / "commands"
    ready = state / "discovered"
    if not commands.exists() or commands.read_text().splitlines()[-1:] != ["discover"] or ready.exists():
        return
    ready.touch(exist_ok=False)
    deadline = time.monotonic() + 20
    while True:
        if time.monotonic() >= deadline:
            (state / "barrier-expired").touch()
            raise TimeoutError("Cancellation did not reach the handoff")
        time.sleep(0.05)


def main():
    action, root = sys.argv[1], pathlib.Path(sys.argv[2])
    if action == "phase":
        phase(root, sys.argv[3:])
    elif action == "handoff":
        handoff(root)
    elif action == "collect":
        collect(root)
    elif action == "inventory":
        print(inventory(root))
    elif action == "substitution":
        substitution(root / "source", pathlib.Path(sys.argv[3]), sys.argv[4])
    elif action == "markers":
        if (root / "commands").read_text().splitlines() != ["restore", "build", "discover", "run"]:
            raise SystemExit("Expected one restore, one build and two fresh test commands")
        actual = sorted(markers(root))
        if actual != ["hidden", "pass-one", "row-1", "row-2"]:
            raise SystemExit("Expected exactly four distinct selected case markers")
        print("Four selected case markers verified")
    elif action == "native-rejection":
        native_rejection(root)
    else:
        raise SystemExit("Unknown check")


if __name__ == "__main__":
    main()
