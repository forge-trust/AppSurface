"""Read the bounded qualification archive and reconcile its selection with the original member bytes."""

import io
import json
import tarfile


SELECTION = "retention-selection.json"
SMALL_MEMBERS = {
    SELECTION, "fixture-result.json", "logs/n01-observer-terminal.json", "logs/n03/result.json",
    "logs/n03/worker-live.json", "logs/n03/broker-live.json", "logs/n03/broker-live-after.json",
}
MAX_MEMBER_BYTES = 8 * 1024**2
MAX_DATA_BYTES = 32 * 1024**2
MAX_RECORD_BYTES = 4096


def _validate_selection(members, allowed, data_bytes, need):
    """Match the retainer's counts. Its own selection record is outside the fixed data inventory."""
    def unique(pairs):
        result = {}
        for key, value in pairs:
            need(key not in result, "duplicate-json")
            result[key] = value
        return result

    selection = json.loads(members[SELECTION].decode("utf-8"), object_pairs_hook=unique)
    counts = {
        "data_file_count": len(members) - 1,
        "data_bytes": data_bytes,
        "missing_fixed_file_count": len(allowed) - len(members),
    }
    need(type(selection) is dict and set(selection) == {"schema", "selection_status", *counts}
         and selection["schema"] == "issue779-native-retention-selection-v1"
         and selection["selection_status"] in ("parent-absent", "parent-empty", "one-namespace"),
         "selection-schema")
    for key, expected in counts.items():
        need(type(selection[key]) is int and selection[key] == expected, "selection-schema")


def unpack_members(raw, allowed, *, need):
    """Check one original archive against the fixed inventory and return its exact bytes by name.

    The caller supplies the source-bound allowlist and rejection handler. Both execution and
    readback use this reader independently. The slot validator owns the case-specific checks.
    """
    need(type(raw) is bytes and 0 < len(raw) <= 33619968, "archive-bound")
    members, data_bytes = {}, 0
    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:") as archive:
        for member in archive:
            name = member.name
            cap = MAX_RECORD_BYTES if name in SMALL_MEMBERS else MAX_MEMBER_BYTES
            need(name in allowed and name not in members and member.isfile()
                 and member.mode == 0o600 and member.uid == member.gid == member.mtime == 0
                 and not member.linkname and not member.pax_headers and not member.uname and not member.gname
                 and 0 <= member.size <= cap, "archive-node")
            if name != SELECTION:
                data_bytes += member.size
            need(data_bytes <= MAX_DATA_BYTES and len(members) < len(allowed), "archive-total")
            stream = archive.extractfile(member)
            need(stream is not None, "archive-read")
            with stream:
                content = stream.read(member.size + 1)
            need(len(content) == member.size, "archive-short")
            members[name] = content
        # tarfile stops at the first zero header. Require the complete end marker
        # and permit only whole zero blocks through the original archive's end.
        end = archive.offset
        need(len(raw) % tarfile.BLOCKSIZE == 0 and len(raw) - end >= 2 * tarfile.BLOCKSIZE
             and not any(memoryview(raw)[end:]), "archive-end")
    need(list(members) == sorted(members) and SELECTION in members, "archive-order")
    _validate_selection(members, allowed, data_bytes, need)
    return members
