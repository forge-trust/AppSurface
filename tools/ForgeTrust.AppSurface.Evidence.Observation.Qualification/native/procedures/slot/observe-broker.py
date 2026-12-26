"""Observe the first post-READY connection in the isolated N04 job."""

import json
import os
import re
import socket
import stat
import struct
import sys

CONTROL_SOCKET = "control.sock"
TEST_SOCKET = "n04.sock"
PEER_CREDENTIALS = struct.Struct("iII")


def require(condition):
    if not condition:
        raise ValueError("n04-observation")


def enter_broker_directory(control, gid):
    """Use only the generated worker workspace already identified by the live observer."""
    match = re.fullmatch(r"/run/appsurface-evidence-([0-9a-f]{32})/worker/broker/control[.]sock", control)
    require(match and os.getuid() == os.geteuid() == 0)
    for name, mode in (("/run", None), ("appsurface-evidence-" + match[1], 0o750),
                       ("worker", 0o710), ("broker", 0o710)):
        fd = os.open(name, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        try:
            info = os.fstat(fd)
            require(info.st_uid == 0 and not info.st_mode & 0o022)
            if mode is not None:
                require(info.st_gid == gid and stat.S_IMODE(info.st_mode) == mode)
            os.fchdir(fd)
        finally:
            os.close(fd)
    return match[1]


def socket_inode(name, gid):
    info = os.lstat(name)
    require(info.st_mode == stat.S_IFSOCK | 0o660 and info.st_uid == 0 and info.st_gid == gid
            and info.st_nlink == 1 and info.st_ino > 0)
    return info.st_ino


def observe_connection(connection, expected):
    """Match the worker sampled by the parent and require immediate EOF without a reply."""
    credentials = connection.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, PEER_CREDENTIALS.size)
    peer = PEER_CREDENTIALS.unpack(credentials)
    require(peer == expected and connection.recv(1) == b"")
    return peer


def observe(control, pid, uid, gid):
    require(min(pid, uid, gid) > 0)
    generation = enter_broker_directory(control, gid)
    original = socket_inode(CONTROL_SOCKET, gid)
    # Create a new name exclusively. The original listener and its permissions stay intact.
    # Only the final chmod makes the listening endpoint available to this worker.
    os.umask(0o077)
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as listener:
        listener.bind(TEST_SOCKET)
        os.chown(TEST_SOCKET, 0, gid, follow_symlinks=False)
        listener.listen(1)
        os.chmod(TEST_SOCKET, 0o660)
        replacement = socket_inode(TEST_SOCKET, gid)
        require(original != replacement)
        connection, _ = listener.accept()
        with connection:
            peer_pid, peer_uid, peer_gid = observe_connection(connection, (pid, uid, gid))
    require(socket_inode(CONTROL_SOCKET, gid) == original and socket_inode(TEST_SOCKET, gid) == replacement)
    return dict(schema="issue779-n04-peer-v1", generation=generation, broker_pid=os.getpid(),
                broker_uid=os.geteuid(), peer_pid=peer_pid, peer_uid=peer_uid, peer_gid=peer_gid,
                original_inode=original, replacement_inode=replacement, request_bytes=0, sent_bytes=0, eof=True)


if __name__ == "__main__":
    print(json.dumps(observe(sys.argv[1], *map(int, sys.argv[2:])), separators=(",", ":")))
