"""Shared path, deadline and sealed-tree checks for the staged N01–N03 inputs.

The caller supplies the remaining boot-time budget. Staging owns copying and
the original source and build receipts are verified by the captured binding.
"""

import hashlib
import os
from pathlib import Path
import stat
import time

FILE_CAP = 2 * 1024 * 1024 * 1024


class Reject(Exception):
    def __init__(self, code):
        super().__init__(code)
        self.code = code


def need(ok, code):
    if not ok:
        raise Reject(code)


def boottime_ms():
    clock = getattr(time, "CLOCK_BOOTTIME", None)
    need(clock is not None, "boottime-unavailable")
    return int(time.clock_gettime(clock) * 1000)


def check_deadline(deadline_ms):
    need(boottime_ms() < deadline_ms, "original-job-deadline")


def digest_file(path, expected, cap, deadline_ms):
    p = Path(path)
    safe_path(p)
    st = p.lstat()
    need(stat.S_ISREG(st.st_mode) and st.st_nlink == 1 and st.st_size <= cap,
         "input-file-shape")
    need(st.st_uid == 0 and st.st_gid == 0, "input-file-owner")
    h = hashlib.sha256()
    fd = os.open(p, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK | os.O_CLOEXEC)
    try:
        opened = os.fstat(fd)
        need(identity(st) == identity(opened), "input-file-substitution")
        total = 0
        while True:
            check_deadline(deadline_ms)
            block = os.read(fd, 1024 * 1024)
            if not block:
                break
            total += len(block)
            need(total <= cap, "input-file-growth")
            h.update(block)
        after = os.fstat(fd)
        need(identity(opened) == identity(after) and total == st.st_size,
             "input-file-changed")
    finally:
        os.close(fd)
    need(h.hexdigest() == expected, "input-file-digest")
    return st


def identity(st):
    return (st.st_dev, st.st_ino, st.st_mode, st.st_uid, st.st_gid,
            st.st_nlink, st.st_size, st.st_mtime_ns, st.st_ctime_ns)


def safe_path(path):
    s = str(path)
    need(path.is_absolute() and "//" not in s and not s.endswith("/") and
         not any(x in ("", ".", "..") for x in s.split("/")[1:]) and
         not any(ord(c) < 32 or ord(c) == 127 for c in s), "path-shape")
    cur = Path("/")
    for part in path.parts[1:]:
        cur /= part
        need(not cur.is_symlink(), "path-symlink")


def safe_ancestors(path):
    safe_path(path)
    cur = path
    while True:
        st = cur.lstat()
        need(stat.S_ISDIR(st.st_mode) and st.st_uid == 0 and st.st_gid == 0 and
             (stat.S_IMODE(st.st_mode) & 0o022) == 0, "unsafe-ancestor")
        if cur == Path("/"):
            break
        cur = cur.parent


def valid_rel(s):
    return (isinstance(s, str) and 0 < len(s.encode("utf-8")) <= 4096 and not s.startswith("/") and
            "\\" not in s and not any(ord(c) < 32 or ord(c) == 127 for c in s) and
            all(p not in ("", ".", "..") and len(p) <= 255 for p in s.split("/")))


def verify_materialized(root, nodes, deadline_ms):
    expected = set(nodes["files"])
    dirs_expected = set(nodes["directories"])
    seen_f, seen_d = set(), set()
    def reject_walk_error(error):
        raise Reject("sealed-tree-traversal") from error
    for base, dirs, files in os.walk(root, topdown=True, followlinks=False,
                                     onerror=reject_walk_error):
        check_deadline(deadline_ms)
        bp = Path(base); relbase = bp.relative_to(root).as_posix()
        if relbase == ".": relbase = "."
        st = bp.lstat(); need(stat.S_ISDIR(st.st_mode) and st.st_uid == 0 and st.st_gid == 0 and
            stat.S_IMODE(st.st_mode) == 0o555, "sealed-directory-shape")
        if relbase != ".": need(relbase in dirs_expected, "sealed-extra-directory")
        seen_d.add(relbase)
        for d in dirs: need(not (bp/d).is_symlink(), "sealed-symlink")
        for name in files:
            p = bp/name; rel = p.relative_to(root).as_posix(); stf=p.lstat()
            need(stat.S_ISREG(stf.st_mode) and stf.st_nlink==1 and stf.st_uid==0 and stf.st_gid==0,
                 "sealed-file-shape")
            need(rel in nodes["files"], "sealed-extra-file")
            rec=nodes["files"][rel]
            need(stf.st_size==rec["bytes"] and stat.S_IMODE(stf.st_mode)==
                 (0o555 if int(rec["mode"],8)&0o111 else 0o444), "sealed-file-map")
            digest_file(p, rec["sha256"], FILE_CAP, deadline_ms); seen_f.add(rel)
    need(seen_f==expected and seen_d==dirs_expected, "sealed-tree-membership")
