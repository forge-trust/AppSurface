"""Read bounded retained archives and verify canonical USTAR where required."""

import hashlib
import io
import json
import tarfile


SMALL_JSON_MEMBERS = (
    'fixture-result.json', 'retention-selection.json', 'logs/n03/result.json',
    'logs/n03/worker-live.json', 'logs/n03/broker-live.json', 'logs/n03/broker-live-after.json',
)
MAX_MEMBER_BYTES = 8 * 1024**2


def _require_data(value):
    if not value:
        raise ValueError('negative-fixture-data-rejected')


def _unique_pairs(items):
    result = {}
    folded = set()
    for key, value in items:
        _require_data(key.casefold() not in folded)
        folded.add(key.casefold())
        result[key] = value
    return result


def _decode_data(raw):
    return json.loads(raw.decode('utf-8'), object_pairs_hook=_unique_pairs,
                      parse_constant=lambda _: _require_data(False))


def _exact_object(value, keys):
    _require_data(type(value) is dict and set(value) == set(keys))


def _read_members(raw, allowed, *, caps, need):
    need(type(raw) is bytes and 0 < len(raw) <= 33619968, "archive-bound")
    values, total = {}, 0
    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:") as archive:
        for member in archive:
            need(member.name in allowed and member.name not in values and member.isfile()
                 and member.mode == 0o600 and member.uid == member.gid == member.mtime == 0
                 and not member.linkname and not member.pax_headers and not member.uname and not member.gname
                 and 0 <= member.size <= caps.get(member.name, MAX_MEMBER_BYTES), "archive-node")
            total += member.size
            need(total <= 33554432 + 4096 and len(values) < len(allowed), "archive-total")
            stream = archive.extractfile(member)
            need(stream is not None, "archive-read")
            with stream:
                content = stream.read(member.size + 1)
            need(len(content) == member.size, "archive-short")
            values[member.name] = content
    need(list(values) == sorted(values) and "retention-selection.json" in values, "archive-order")
    return values, total


def unpack_members(raw, allowed, *, need):
    """Return raw members under the bridge's uniform cap and diagnostic handler."""
    values, _ = _read_members(raw, allowed, caps={}, need=need)
    return values


def _canonical_ustar(values):
    canonical = io.BytesIO()
    with tarfile.open(fileobj=canonical, mode="w:", format=tarfile.USTAR_FORMAT) as rebuilt:
        for name, content in values.items():
            info = tarfile.TarInfo(name)
            info.size = len(content)
            info.mode = 0o600
            info.uid = info.gid = info.mtime = 0
            rebuilt.addfile(info, io.BytesIO(content))
    return canonical.getvalue()


def read_canonical_members(data, allowed, caps, *, need):
    """Read the complete N10/N15 member table before validating its canonical bytes.

    Both callers supply a cap for every allowed member and their diagnostic
    handler. They separately validate the retention selection and case records.
    """
    need(type(data) is bytes and 0 < len(data) <= 33619968, "archive-size")
    values, total = {}, 0
    try:
        with tarfile.open(fileobj=io.BytesIO(data), mode="r:") as archive:
            members = archive.getmembers()
            need(0 < len(members) <= len(allowed), "archive-entry-count")
            for member in members:
                name = member.name
                need(name in allowed and name not in values and member.isfile()
                     and member.mode == 0o600 and member.uid == member.gid == member.mtime == 0
                     and not member.issym() and not member.islnk() and not member.linkname
                     and not member.pax_headers and not member.uname and not member.gname
                     and member.size <= caps[name], "archive-member")
                stream = archive.extractfile(member)
                need(stream is not None, "archive-read")
                with stream:
                    raw = stream.read(caps[name] + 1)
                need(len(raw) == member.size and len(raw) <= caps[name], "archive-member-size")
                total += len(raw)
                need(total <= 32 * 1024**2, "archive-expanded-size")
                values[name] = raw
            need(list(values) == sorted(values), "archive-member-order")
            need(_canonical_ustar(values) == data, "archive-noncanonical")
    except (tarfile.TarError, OSError, EOFError):
        need(False, "archive-invalid")
    return values


def inspect_retention(data, allowed, caps):
    """Return raw members from canonical USTAR bytes under the supplied allowlist and caps."""
    effective_caps = {**dict.fromkeys(SMALL_JSON_MEMBERS, 4096), **caps}
    values, total = _read_members(data, allowed, caps=effective_caps,
                                  need=lambda valid, _: _require_data(valid))
    selection = _decode_data(values['retention-selection.json'])
    _exact_object(selection, ('schema', 'selection_status', 'data_file_count', 'data_bytes', 'missing_fixed_file_count'))
    _require_data(
        selection['schema'] == 'issue779-native-retention-selection-v1'
        and selection['selection_status'] in ('parent-absent', 'parent-empty', 'one-namespace')
        and type(selection['data_file_count']) is int and selection['data_file_count'] == len(values) - 1
        and type(selection['data_bytes']) is int
        and selection['data_bytes'] == total - len(values['retention-selection.json'])
        and type(selection['missing_fixed_file_count']) is int and selection['missing_fixed_file_count'] >= 0
    )
    _require_data(_canonical_ustar(values) == data)
    return values


def project_slot_json_members(raw):
    """Decode the six shared slot members and hash the original N03 result bytes."""
    _require_data(all(len(raw[name]) <= 4096 for name in SMALL_JSON_MEMBERS if name in raw))
    values = {name: _decode_data(raw[name]) for name in SMALL_JSON_MEMBERS if name in raw}
    if "logs/n03/result.json" in raw:
        values["n03-result-sha256"] = hashlib.sha256(raw["logs/n03/result.json"]).hexdigest()
    return values
