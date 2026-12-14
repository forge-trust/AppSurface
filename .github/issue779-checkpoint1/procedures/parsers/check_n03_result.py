"""Validate the closed N03 result and its retained worker and broker records."""

import hashlib
import json
import re


KEYS = {
    "asevd402_observed", "broker_exit", "broker_pid", "control", "descriptor_supplied",
    "kernel_peer_bound_to_owned_worker", "native_acceptance", "owned_process_groups_joined",
    "ready_request_observed", "request_bytes", "schema", "sent_bytes", "source_commit",
    "status", "stream_custody", "systemd_worker_authority", "worker_exit", "worker_pid",
    "worker_stdout_bytes",
}


def require_n03_result(raw, source):
    """Return the checked N03 record or raise ValueError for invalid data."""
    def reject():
        raise ValueError("n03-closed-data-rejected")

    def unique(rows):
        result = {}
        for key, value in rows:
            if key in result:
                reject()
            result[key] = value
        return result

    def invalid_constant(value):
        reject()

    if not isinstance(raw, bytes) or not 0 < len(raw) <= 4096 or raw[-1:] != b"\n":
        reject()
    value = json.loads(raw, object_pairs_hook=unique, parse_constant=invalid_constant)
    if not isinstance(value, dict) or set(value) != KEYS:
        reject()
    expected = {
        "schema": "issue779-n03-peer-observation-v1",
        "control": "N03",
        "status": "observed",
        "source_commit": source,
        "worker_exit": 1,
        "broker_exit": 0,
        "worker_stdout_bytes": 0,
        "asevd402_observed": True,
        "kernel_peer_bound_to_owned_worker": True,
        "request_bytes": 0,
        "sent_bytes": 0,
        "ready_request_observed": False,
        "descriptor_supplied": False,
        "owned_process_groups_joined": True,
        "native_acceptance": False,
        "systemd_worker_authority": False,
        "stream_custody": "private-files-after-original-process-reap",
    }
    if any(type(value[k]) is not type(v) or value[k] != v for k,v in expected.items()):
        reject()
    if any(type(value[k]) is not int or not 0 < value[k] <= 2147483647 for k in ("worker_pid", "broker_pid")):
        reject()
    if value["worker_pid"] == value["broker_pid"]:
        reject()
    # Caller must independently require fixture numeric0, exact three case receipt,
    # authenticated archive/custody, raw peer trace and live identity bindings.
    return value


def require_n03_live_records(values, result, *, require):
    """Require the live records for the checked result and return worker and broker rows."""
    fields = {
        'schema', 'pid', 'start_ticks', 'uid4', 'gid4', 'cgroup', 'exact_managed_argv',
        'image_pinned', 'empty_groups', 'no_new_privs', 'effective_capabilities_zero',
    }
    for name, pid in [('worker-live.json', result['worker_pid']),
                      ('broker-live.json', result['broker_pid']),
                      ('broker-live-after.json', result['broker_pid'])]:
        row = values.get('logs/n03/' + name)
        require(
            type(row) is dict and set(row) == fields and row['schema'] == 'issue779-n03-owned-image-sample-v1'
            and type(row['pid']) is int and row['pid'] == pid
            and type(row['start_ticks']) is str and re.fullmatch('[1-9][0-9]*', row['start_ticks'])
            and row['exact_managed_argv'] is True and row['image_pinned'] is True and row['empty_groups'] is True
            and type(row['no_new_privs']) is int and row['no_new_privs'] == 1
            and row['effective_capabilities_zero'] is True,
            'n03-live-binding',
        )
        for field in ('uid4', 'gid4'):
            require(type(row[field]) is str, 'n03-credentials')
            parts = row[field].split(':')
            require(len(parts) == 4 and all(re.fullmatch('[1-9][0-9]*', x) for x in parts)
                    and len(set(parts)) == 1, 'n03-credentials')
        require(type(row['cgroup']) is str and re.fullmatch(r'0::/system[.]slice/issue779-native-tool-[0-9a-f]{32}-[0-9]+\.service', row['cgroup']),
                'n03-cgroup')
    require(values['logs/n03/broker-live.json'] == values['logs/n03/broker-live-after.json'],
            'n03-broker-continuity')
    worker = values['logs/n03/worker-live.json']
    broker = values['logs/n03/broker-live.json']
    require(worker['uid4'] != broker['uid4'] and worker['gid4'] == broker['gid4'] == '65534:65534:65534:65534'
            and worker['cgroup'] == broker['cgroup'], 'n03-selection-continuity')
    return worker, broker


def validate_n03_archive(values, source, *, require):
    """Bind the retained N03 result and live records in a negative archive."""
    raw = values.get('_retained_raw')
    require(type(raw) is dict and 'logs/n03/result.json' in raw, 'n03-result-missing')
    result_raw = raw['logs/n03/result.json']
    result = require_n03_result(result_raw, source)
    require(values.get('logs/n03/result.json') == result
            and values.get('n03-result-sha256') == hashlib.sha256(result_raw).hexdigest(),
            'n03-result-binding')
    require_n03_live_records(values, result, require=require)
