"""Verified current source, tool, runtime, and helper staging for the fixed baseline.

The slot bridge and peer-helper publisher load this module from the complete
source capture. It copies the same inventories into generation-owned paths and
keeps the original file modes, node records, and control-file layout.
"""
from __future__ import annotations

import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import time
import types

HERE = Path(__file__).resolve().parent
OWNER_DEATH_PREFIX = ".github/issue779-checkpoint1/procedures/owner-death/"
COMMON = "checkpoint-owner-death-common.sh"
PARSER_REL = ".github/issue779-checkpoint1/procedures/parsers/check_owner_death_record.py"
BINDING_REL = ".github/issue779-checkpoint1/binding.py"
MAX_JSON = 8 * 1024 * 1024
MAX_LOG = 8 * 1024 * 1024


def need(value, category):
    if not value:
        raise ValueError("owner-death-" + category)


def digest(raw):
    return hashlib.sha256(raw).hexdigest()


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":")).encode() + b"\n"


def remaining(deadline):
    need(type(deadline) is float and math.isfinite(deadline), "deadline")
    left = deadline - time.monotonic()
    need(left > 0, "original-deadline")
    return left


def identity(metadata):
    return (metadata.st_dev, metadata.st_ino, metadata.st_mode, metadata.st_uid,
            metadata.st_gid, metadata.st_nlink, metadata.st_size,
            metadata.st_mtime_ns, metadata.st_ctime_ns)


def read(path, cap, *, deadline):
    path = Path(path)
    need(path.is_absolute() and path.resolve(strict=True) == path, "file-path")
    fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    try:
        before = os.fstat(fd)
        need(stat.S_ISREG(before.st_mode) and before.st_nlink == 1
             and 0 <= before.st_size <= cap, "file-shape")
        data = bytearray()
        while len(data) <= before.st_size:
            remaining(deadline)
            block = os.read(fd, min(1024 * 1024, before.st_size + 1 - len(data)))
            if not block:
                break
            data.extend(block)
        need(len(data) == before.st_size and identity(before) == identity(os.fstat(fd))
             == identity(path.lstat()), "file-changed")
        return bytes(data)
    finally:
        os.close(fd)


def save(path, raw):
    need(type(raw) is bytes and len(raw) <= MAX_LOG, "retained-bound")
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600)
    try:
        view = memoryview(raw)
        while view:
            written = os.write(fd, view)
            need(written > 0, "retained-short-write")
            view = view[written:]
        os.fchown(fd, 0, 0)
        os.fchmod(fd, 0o600)
        os.fsync(fd)
    finally:
        os.close(fd)


def _load(path, expected, *, deadline):
    raw = read(path, 131072, deadline=deadline)
    need(digest(raw) == expected, "module-binding")
    module = types.ModuleType("c1_staging_" + Path(path).stem)
    module.__file__ = str(path)
    # Execute the exact captured bytes already read, not a second path lookup.
    exec(compile(raw, str(path), "exec", dont_inherit=True), module.__dict__)
    return module


def _copy_file(source, target, row, *, binding, deadline, seal=True):
    """Copy and verify a single source, closing both descriptors through the captured binding."""
    need(source.resolve(strict=True) == source, "copy-alias")
    infd = os.open(source, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    owned = [infd]
    with binding.closing_descriptors(owned):
        before = os.fstat(infd)
        need(stat.S_ISREG(before.st_mode) and before.st_nlink == 1
             and before.st_size == row["bytes"] and 0 <= before.st_size <= 2 * 1024**3
             and format(stat.S_IMODE(before.st_mode), "04o") == row["mode"], "current-copy-source")
        outfd = os.open(target, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600)
        owned.insert(0, outfd)
        sha, total = hashlib.sha256(), 0
        while True:
            remaining(deadline)
            block = os.read(infd, 1024 * 1024)
            if not block:
                break
            total += len(block)
            need(total <= row["bytes"], "current-copy-growth")
            sha.update(block)
            view = memoryview(block)
            while view:
                written = os.write(outfd, view)
                need(written > 0, "current-copy-short-write")
                view = view[written:]
        need(total == row["bytes"] and sha.hexdigest() == row["sha256"]
             and identity(before) == identity(os.fstat(infd)) == identity(source.lstat()), "current-copy-changed")
        os.fchown(outfd, 0, 0)
        os.fchmod(outfd, (0o555 if int(row["mode"], 8) & 0o111 else 0o444) if seal else int(row["mode"], 8))
        os.fsync(outfd)


def copy_tree(source, target, rows, directories, workspace, *, binding, deadline, seal=True):
    """Copy the full inventory using the caller's captured modules and original deadline."""
    need(len(rows) + len(directories) <= 65536
         and sum(row["bytes"] for row in rows.values()) <= 4 * 1024**3, "current-tree-envelope")
    target.mkdir(mode=0o700)
    for name in sorted(directories, key=lambda value: (value.count("/"), value)):
        remaining(deadline)
        workspace.need(workspace.valid_rel(name), "current-directory-name")
        (target / name).mkdir(mode=0o700)
    for name, row in sorted(rows.items()):
        workspace.need(workspace.valid_rel(name), "current-file-name")
        _copy_file(source / name, target / name, row, binding=binding, deadline=deadline, seal=seal)
    directory_mode = "0555" if seal else "0700"
    nodes = {"files": {name: {**row, "mode": ("0555" if int(row["mode"], 8) & 0o111 else "0444") if seal else row["mode"]}
                       for name, row in rows.items()},
             "directories": {".": {"mode": directory_mode}, **{name: {"mode": directory_mode} for name in directories}}}
    for name in sorted(directories, key=lambda value: (-value.count("/"), value)):
        os.chmod(target / name, int(directory_mode, 8), follow_symlinks=False)
    os.chmod(target, int(directory_mode, 8))
    boot_end = workspace.boottime_ms() + int(remaining(deadline) * 1000)
    if seal:
        workspace.verify_materialized(target, nodes, boot_end)
    else:
        # Retained source keeps its captured modes; check the actual files and
        # membership before the later source seal.
        def reject_walk_error(error):
            raise error

        seen_files, seen_dirs = set(), set()
        for base, dirs, files in os.walk(target, followlinks=False, onerror=reject_walk_error):
            remaining(deadline)
            base_path = Path(base)
            relative = base_path.relative_to(target).as_posix()
            metadata = base_path.lstat()
            need(stat.S_ISDIR(metadata.st_mode) and metadata.st_uid == metadata.st_gid == 0
                 and stat.S_IMODE(metadata.st_mode) == 0o700, "retained-source-directory")
            seen_dirs.add(relative)
            for name in dirs:
                need(not (base_path / name).is_symlink(), "retained-source-link")
            for name in files:
                leaf = base_path / name
                relative_file = leaf.relative_to(target).as_posix()
                row = nodes["files"][relative_file]
                metadata = workspace.digest_file(leaf, row["sha256"], 2 * 1024**3, boot_end)
                need(metadata.st_size == row["bytes"] and stat.S_IMODE(metadata.st_mode) == int(row["mode"], 8),
                     "retained-source-mode")
                seen_files.add(relative_file)
        need(seen_files == set(nodes["files"]) and seen_dirs == set(nodes["directories"]),
             "retained-source-membership")
    return nodes


def prepare_verified_inputs(context, binding, capture, build, cap_raw, build_raw, *, deadline):
    """Stage complete verified current images without creating native authority.

    The caller owns the original source and receipt boundary. This repeats the
    receipt verification, copies the complete actual inventories and writes
    truthful maps from the retained bytes. The fixed control files and output
    paths preserve the existing staged layout, including dormant owner-death
    parser and shell inputs retained for compatibility.
    """
    need(os.geteuid() == 0, "retained-root-required")
    need(re.fullmatch("[0-9a-f]{32}", context["generation"]), "retained-generation")
    need(digest(cap_raw) == context["capture_sha256"]
         and digest(build_raw) == context["build_receipt_sha256"], "retained-input-hashes")
    binding.verify_build(build, cap_raw, context["source"], context["selector"], deadline=deadline)
    need(capture == binding.decode(cap_raw) and build == binding.decode(build_raw)
         and build["tool"]["root"] == context["tool_root"]
         and build["runtime"]["root"] == context["runtime_root"], "retained-input-data")
    workspace_path = HERE / "owner-death/workspace.py"
    workspace = _load(workspace_path, capture["files"][OWNER_DEATH_PREFIX + "workspace.py"]["sha256"],
                      deadline=deadline)
    retained = Path("/var/lib/appsurface-evidence-input-" + context["generation"])
    workspace.safe_ancestors(retained.parent)
    need(not os.path.lexists(retained), "retained-generation-exists")
    retained.mkdir(mode=0o700)
    roots, nodes = {}, {}
    for role in ("source", "tool", "runtime"):
        if role == "source":
            root = Path(build["source_root"])
            rows = {name: {"sha256": row["sha256"], "mode": row["mode"], "bytes": (root / name).lstat().st_size}
                    for name, row in capture["files"].items()}
            directories = set()
            for name in rows:
                parts = name.split("/")
                directories.update("/".join(parts[:index]) for index in range(1, len(parts)))
        else:
            root = Path(build[role]["root"])
            rows, directories = build[role]["files"], set(build[role]["directories"])
            need(len(rows) + len(directories) + 1 <= 8192
                 and sum(row["bytes"] for row in rows.values()) <= 1024**3
                 and all(row["bytes"] <= 256 * 1024**2 for row in rows.values()), "historical-core-envelope")
        roots[role] = retained / role
        nodes[role] = copy_tree(root, roots[role], rows, directories, workspace, binding=binding, deadline=deadline,
                                seal=(role != "source"))
    control = retained / "control"
    control.mkdir(mode=0o700)
    save(control / "source.json", cap_raw)
    save(control / "build-receipt.json", build_raw)
    copies = {"binding.py": Path(context["binding_validator"]),
              "check_owner_death_record.py": Path(build["source_root"]) / PARSER_REL,
              COMMON: HERE / "owner-death" / COMMON}
    for name, source in copies.items():
        raw = read(source, 131072, deadline=deadline)
        relative = BINDING_REL if name == "binding.py" else PARSER_REL if name == "check_owner_death_record.py" else OWNER_DEATH_PREFIX + name
        need(digest(raw) == capture["files"][relative]["sha256"], "control-copy-binding")
        save(control / name, raw)
        os.chmod(control / name, 0o444)
    for role in ("source", "tool", "runtime"):
        node = {"schema": "issue779-build-node-inventory-v1", "root_name": role, **nodes[role]}
        tsv = "".join(f"{row['mode']}\t{row['sha256']}\t{name}\n" for name, row in sorted(nodes[role]["files"].items())).encode()
        save(control / (role + ".tsv"), tsv)
        save(control / (role + "-nodes.json"), canonical(node))
    binding.verify_build(build, cap_raw, context["source"], context["selector"], deadline=deadline)
    os.chmod(retained, 0o555)
    return {"retained": retained, "control": control, "roots": roots, "nodes": nodes,
            "capture": capture, "build": build, "capture_raw": cap_raw, "build_raw": build_raw}
