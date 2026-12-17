"""Bind the clean Git tree and recheck the same bytes and modes after build."""
import hashlib
import json
import os
from pathlib import Path
import stat
import subprocess
import sys

import binding


def git(*args):
    return subprocess.check_output(["git", *args], timeout=15)


def require(condition, category):
    """Source checks must stay active even when Python optimization is enabled."""
    if not condition:
        raise SystemExit(category)


def snapshot(expected):
    head = git("rev-parse", "HEAD").decode().strip()
    require(head == expected, "source-revision")
    require(not git("status", "--porcelain", "--untracked-files=all").strip(), "source-not-clean")
    tree = git("rev-parse", "HEAD^{tree}").strip()
    require(git("write-tree").strip() == tree, "source-index")
    rows = {}
    for raw in filter(None, git("ls-files", "--stage", "-z").split(b"\0")):
        header, name = raw.split(b"\t", 1)
        mode, blob, stage = header.split()
        path = Path(os.fsdecode(name))
        info = path.lstat()
        require(stage == b"0" and mode in (b"100644", b"100755")
                and stat.S_ISREG(info.st_mode) and info.st_nlink == 1, "source-file")
        body = path.read_bytes()
        observed = hashlib.sha1(b"blob " + str(len(body)).encode() + b"\0" + body).hexdigest().encode()
        require(observed == blob, "source-blob")
        expected_mode = 0o755 if mode == b"100755" else 0o644
        require(stat.S_IMODE(info.st_mode) == expected_mode, "source-mode")
        rows[str(path)] = {"sha256": hashlib.sha256(body).hexdigest(),
                           "mode": format(stat.S_IMODE(info.st_mode), "04o"), "git_blob": blob.decode()}
    return {"schema": "issue779-checkpoint2-source-v1", "source": head,
            "tree": tree.decode(), "files": rows, "count": len(rows)}


def main():
    expected, destination = sys.argv[1], Path(sys.argv[2])
    os.umask(0o077)
    observed = snapshot(expected)
    if "--verify" in sys.argv:
        require(binding.decode(destination.read_bytes()) == observed, "source-receipt")
    else:
        with destination.open("x") as stream:
            json.dump(observed, stream, sort_keys=True)


if __name__ == "__main__":
    main()
