"""Historical detached archive predicates; current source/base are bound by the caller.

These functions establish data consistency only, never a native owner or acceptance.
The fixed root procedure and original numeric terminal are independently required.
"""
import hashlib, json, re
from check_n03_result import require_n03_live_records, require_n03_result
from inspect_retained_archive import inspect_retention, project_slot_json_members

class Rejected(ValueError):
    def __init__(self, category):
        super().__init__('native-test-rejected')
        self.category = category

def require(value, category):
    if not value:
        raise Rejected(category)

def unique(rows):
    result = {}
    for key, value in rows:
        require(key not in result, 'duplicate-json')
        result[key] = value
    return result

def sha(data):
    return hashlib.sha256(data).hexdigest()

ARCHIVE_NAMES = {'logs/n03/broker-live-after.json', 'n07-ordinary-failure.json', 'logs/n03/broker-live.json.argv', 'n07-worker.stderr', 'logs/n02-higher.credentials.json', 'n07-worker-unit.txt', 'n07-consistency.json', 'n07-account-ids.tsv', 'fixture-stderr.log', 'logs/n03/worker-live.json.argv', 'logs/n02.file-limit', 'n07-helper-result.json', 'logs/n03/worker-peer.trace', 'logs/n02.stderr', 'n07-descriptor.json', 'logs/n03/failure.json', 'logs/n02.limits', 'logs/n03/broker.events.jsonl', 'logs/n02-higher.stderr', 'n02-startup-limit-diagnostic.pending', 'logs/n02-higher.file-limit', 'n07-root-failure.json', 'retention-selection.json', 'worker-live.json', 'logs/n03/result.json', 'logs/n01.stdout', 'logs/n02.credentials.json', 'n07-helper-unit.txt', 'n02-startup-limit-diagnostic.json', 'logs/n03/broker-live-after.json.argv', 'logs/kill.log', 'logs/stop.log', 'raw-evidence-plan.json', 'logs/n02.facts.json', 'logs/n03/broker.stderr', 'logs/n02-higher.trace', 'logs/n02.stdout', 'logs/observer.stderr', 'n07-worker.stdout', 'fixture-stdout.log', 'logs/n02-higher.facts.json', 'n07-helper-live.json', 'logs/n07-helper.stderr', 'logs/n02-higher.io.trace', 'raw-evidence-manifest.json', 'logs/n03/worker-live.json', 'logs/n03/worker.stdout', 'fixture-result.json', 'final-files.sha256', 'raw-evidence-summary.json', 'logs/n02-higher.limits', 'logs/n02.io.trace', 'logs/observer.stdout', 'n07-precleanup-frame.json', 'logs/n03/worker.stderr', 'logs/n02-higher.stdout', 'n07-parent-postjoin.json', 'request-policy.sha256', 'n07-worker-raw.json', 'n07-root-terminal.txt', 'logs/n02.trace', 'logs/n01.stderr', 'logs/n07-helper.stdout', 'logs/n03/broker-live.json'}

N03_REQUIRED_ARCHIVE_NAMES = frozenset((
    'logs/n03/result.json', 'logs/n03/broker.events.jsonl', 'logs/n03/worker-peer.trace',
    'logs/n03/worker-live.json', 'logs/n03/broker-live.json', 'logs/n03/broker-live-after.json',
    'logs/n03/worker.stdout', 'logs/n03/worker.stderr', 'logs/n03/broker.stderr',
))

NEGATIVE_CAPS = {
    'negative-setup.json':1024, 'negative-post-join.json':1024,
    'negative-worker-projection.json':1024, 'negative-kernel-observation.json':4097,
    'negative-worker-raw.json':4097, 'negative-root-failure.json':1024,
    'negative-root-terminal.txt':1024, 'negative-descriptor.json':65536,
    'negative-account-ids.tsv':128,
    'n05-worker.stdout':0, 'n05-worker.stderr':2048,
    'n06-worker.stdout':0, 'n06-worker.stderr':2048,
}

NEGATIVE_CAPS.update({'n07-worker-raw.json': 98304, 'n07-root-failure.json': 6145, 'n07-ordinary-failure.json': 1025, 'n07-root-terminal.txt': 1024, 'n07-descriptor.json': 65536, 'n07-account-ids.tsv': 128, 'n07-worker.stdout': 0, 'n07-worker.stderr': 65536, 'n07-precleanup-frame.json': 1025, 'n07-helper-result.json': 4096, 'n07-helper-live.json': 2048, 'n07-parent-postjoin.json': 4096, 'n07-consistency.json': 4096, 'logs/n07-helper.stdout': 4096, 'logs/n07-helper.stderr': 8388608, 'logs/n01.stderr': 114688, 'logs/n01.stdout': 0, 'n07-worker-unit.txt': 65536, 'n07-helper-unit.txt': 65536,
    'logs/n03/result.json': 4096, 'logs/n03/broker.events.jsonl': 4096,
    'logs/n03/worker-peer.trace': 1048576, 'logs/n03/worker-live.json': 4096,
    'logs/n03/broker-live.json': 4096, 'logs/n03/broker-live-after.json': 4096,
    'logs/n03/worker.stdout': 0, 'logs/n03/worker.stderr': 1024, 'logs/n03/broker.stderr': 0})

def inspect_archive(data):
    """Inspect bounded root-retained canonical bytes; raw data remains private."""
    raw = inspect_retention(data, ARCHIVE_NAMES, NEGATIVE_CAPS)
    values = project_slot_json_members(raw)
    values['_retained_raw'] = raw
    return values

def validate_n03_archive(values):
    raw = values.get('_retained_raw')
    require(type(raw) is dict and N03_REQUIRED_ARCHIVE_NAMES <= set(raw), 'n03-required-archive-members')
    result_raw = raw['logs/n03/result.json']
    result = require_n03_result(result_raw, SOURCE)
    require(type(values.get('logs/n03/result.json')) is dict
            and values['logs/n03/result.json'] == result
            and values.get('n03-result-sha256') == sha(result_raw), 'n03-result-binding')
    require(type(values.get('fixture-result.json')) is dict
            and values['fixture-result.json'].get('n03_result_sha256') == sha(result_raw),
            'n03-fixture-result-binding')
    worker, broker = require_n03_live_records(values, result, require=require)
    def uint(value):
        require(type(value) is int and 0 < value <= 2147483647, 'n03-event-integer')
        return value
    def unique(rows):
        obj={}
        for key,value in rows:
            require(key not in obj, 'n03-event-duplicate-key')
            obj[key]=value
        return obj
    def invalid_constant(value):
        raise ValueError('n03-event-invalid-constant')
    event_raw=raw['logs/n03/broker.events.jsonl']
    require(type(event_raw) is bytes and 0 < len(event_raw) <= 4096 and event_raw.endswith(b'\n'), 'n03-events-bounds')
    lines=event_raw.splitlines(keepends=True)
    require(len(lines)==4 and all(line.endswith(b'\n') and b'\r' not in line for line in lines), 'n03-events-lines')
    events=[]
    for line in lines:
        event=json.loads(line[:-1].decode('ascii'), object_pairs_hook=unique, parse_constant=invalid_constant)
        require(type(event) is dict, 'n03-event-object')
        events.append(event)
    expected_keys=(
        {'broker_gid','broker_pid','broker_start_ticks','broker_uid','schema','stage'},
        {'identity_kind','peer_gid','peer_pid','peer_uid','schema','stage'},
        {'peer_pid','request_bytes','schema','sent_bytes','stage'},
        {'native_acceptance','peer_pid','request_bytes','schema','sent_bytes','status'},
    )
    require(tuple(set(event) for event in events)==expected_keys, 'n03-event-closed-fields')
    worker_pid=uint(result['worker_pid']); broker_pid=uint(result['broker_pid'])
    worker_uid=int(worker['uid4'].split(':')[0]); worker_gid=int(worker['gid4'].split(':')[0])
    broker_uid=int(broker['uid4'].split(':')[0]); broker_gid=int(broker['gid4'].split(':')[0])
    ready,peer,eof,terminal=events
    def event_is(actual, expected):
        return set(actual)==set(expected) and all(type(actual[k]) is type(v) and actual[k]==v
                                                  for k,v in expected.items())
    require(event_is(ready, {'schema':'issue779-n03-managed-broker-event-v1','stage':'ready',
                             'broker_pid':broker_pid,'broker_uid':broker_uid,'broker_gid':broker_gid,
                             'broker_start_ticks':int(broker['start_ticks'])}), 'n03-ready-event-binding')
    require(event_is(peer, {'schema':'issue779-n03-managed-broker-event-v1','stage':'peer',
                            'identity_kind':'kernel-so-peercred-sample','peer_pid':worker_pid,
                            'peer_uid':worker_uid,'peer_gid':worker_gid}), 'n03-peer-event-binding')
    require(event_is(eof, {'schema':'issue779-n03-managed-broker-event-v1','stage':'eof',
                           'peer_pid':worker_pid,'request_bytes':0,'sent_bytes':0})
            and event_is(terminal, {'schema':'issue779-n03-managed-broker-result-v1','status':'observed',
                                    'peer_pid':worker_pid,'request_bytes':0,'sent_bytes':0,
                                    'native_acceptance':False}), 'n03-zero-operation-events')
    trace=raw['logs/n03/worker-peer.trace']
    require(type(trace) is bytes and 0 < len(trace) <= 1048576, 'n03-peer-trace-bounds')
    peer_pattern=(rb'getsockopt\([0-9]+, SOL_SOCKET, SO_PEERCRED, \{pid=%d, uid=%d, gid=%d\}, \[12\]\)\s+= 0'
                  % (broker_pid,broker_uid,broker_gid))
    require(re.search(peer_pattern, trace) is not None, 'n03-peer-trace-binding')
    require(raw['logs/n03/worker.stdout']==b'' and raw['logs/n03/broker.stderr']==b''
            and 0 < len(raw['logs/n03/worker.stderr']) <= 1024
            and b'ASEVD402:' in raw['logs/n03/worker.stderr'], 'n03-stream-evidence')

def validate(raw, *, source, base, entry_sha, modules):
    """Apply original detached predicates to actual retained bytes only.

    The fixed adapter loads a fresh module per call; current expected values
    cannot leak between selectors. This function starts no process or owner.
    """
    global SOURCE
    SOURCE = source
    values = inspect_archive(raw)
    require('fixture-result.json' in values, 'fixture-result-missing')
    modules["n07-archive-data"].validate_n07_archive(values, records=modules["n07-record-data"], expected_source=source, expected_base=base)
    validate_n03_archive(values)
    return values
