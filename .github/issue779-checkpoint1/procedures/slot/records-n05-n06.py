"""Historical detached archive predicates; current source/base are bound by the caller.

These functions establish data consistency only, never a native owner or acceptance.
The fixed root procedure and original numeric terminal are independently required.
"""
import hashlib, json, re, math, os, stat, base64, types, sys
from check_kernel_record import check_kernel_record
from check_n03_result import validate_n03_archive as validate_shared_n03_archive
from inspect_retained_archive import inspect_retention, project_slot_json_members
from check_observation_failure import validate_failure as validate_observation_failure
_slot_os = os
_slot_os = os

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

ARCHIVE_NAMES = {'logs/n02-higher.file-limit', 'logs/n03/worker.stderr', 'negative-setup.json', 'logs/n02.credentials.json', 'logs/n03/worker-live.json', 'logs/n02-higher.stderr', 'logs/n03/result.json', 'worker-live.json', 'logs/n03/broker.stderr', 'logs/n02.stderr', 'logs/n03/worker.stdout', 'fixture-stderr.log', 'negative-kernel-observation.json', 'n05-worker.stderr', 'logs/kill.log', 'final-files.sha256', 'fixture-result.json', 'logs/observer.stdout', 'negative-post-join.json', 'fixture-stdout.log', 'logs/n02-higher.credentials.json', 'logs/n03/broker-live.json.argv', 'logs/n03/worker-peer.trace', 'n02-startup-limit-diagnostic.pending', 'negative-root-terminal.txt', 'logs/n03/broker.events.jsonl', 'logs/n03/failure.json', 'raw-evidence-plan.json', 'logs/n02-higher.io.trace', 'logs/n02.stdout', 'n02-startup-limit-diagnostic.json', 'raw-evidence-manifest.json', 'n05-worker.stdout', 'negative-account-ids.tsv', 'logs/n03/broker-live.json', 'logs/n01.stderr', 'logs/n02.io.trace', 'logs/n02-higher.limits', 'logs/n02.facts.json', 'logs/n03/broker-live-after.json', 'negative-root-failure.json', 'logs/n02-higher.trace', 'raw-evidence-summary.json', 'request-policy.sha256', 'logs/n03/broker-live-after.json.argv', 'logs/n02-higher.facts.json', 'logs/n02.trace', 'logs/observer.stderr', 'logs/n03/worker-live.json.argv', 'logs/n02.file-limit', 'negative-descriptor.json', 'negative-worker-raw.json', 'negative-worker-projection.json', 'logs/n02-higher.stdout', 'n06-worker.stderr', 'logs/stop.log', 'retention-selection.json', 'logs/n01.stdout', 'n06-worker.stdout', 'logs/n02.limits'}

ROOT_TERMINAL = b'ASEVD410: The protected empty Observation execution or final cleanup could not be established. Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n'

WORKER_TERMINAL = b'ASEVD409: Fresh output allocation or activation failed. Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n'

NEGATIVE_CAPS = {
    'negative-setup.json':1024, 'negative-post-join.json':1024,
    'negative-worker-projection.json':1024, 'negative-kernel-observation.json':4097,
    'negative-worker-raw.json':4097, 'negative-root-failure.json':1024,
    'negative-root-terminal.txt':1024, 'negative-descriptor.json':65536,
    'negative-account-ids.tsv':128,
    'n05-worker.stdout':0, 'n05-worker.stderr':2048,
    'n06-worker.stdout':0, 'n06-worker.stderr':2048,
}

def require_data(value):
    if not value: raise ValueError('negative-fixture-data-rejected')

def unique_pairs(items):
    result={}; folded=set()
    for key,value in items:
        require_data(key.casefold() not in folded)
        folded.add(key.casefold()); result[key]=value
    return result

def decode_data(raw):
    return json.loads(raw.decode('utf-8'),object_pairs_hook=unique_pairs,
                      parse_constant=lambda _:require_data(False))

def exact_object(value,keys):
    require_data(type(value) is dict and set(value)==set(keys))

def validate_failure(value):
    return validate_observation_failure(value, require=require_data)

def validate_fixture_frames(raw,case):
    """Seven exact LF frames, real producer raw bytes; returns detached data only."""
    require_data(case in ('N05','N06') and type(raw) is bytes and 0<len(raw)<=14336)
    require_data(raw.endswith(b'\n') and b'\r' not in raw)
    lines=raw.splitlines(keepends=True)
    require_data(len(lines)==7 and all(x.endswith(b'\n') for x in lines))
    require_data(all(0<len(x)<=n for x,n in zip(lines,(1024,1024,1024,4097,4097,1024,1024))))
    require_data(lines[6]==ROOT_TERMINAL)
    setup,after,projection,kernel,worker,failure=[decode_data(x) for x in lines[:6]]
    schema='issue779-n05-slot-inspection-v1' if case=='N05' else 'issue779-n06-symlink-inspection-v1'
    keys=('schema','phase','parent','slot','sentinel','sha256') if case=='N05' else ('schema','phase','parent','target','link','target_sha256','sentinel','sha256')
    exact_object(setup,keys);exact_object(after,keys)
    require_data(setup['schema']==after['schema']==schema and setup['phase']=='setup' and after['phase']=='post_join')
    require_data({k:v for k,v in setup.items() if k!='phase'}=={k:v for k,v in after.items() if k!='phase'})
    exact_object(projection,('schema','origin','allocation','terminal_diagnostic','stdout_bytes','stderr_bytes','native_authority'))
    require_data(projection['schema']=='issue779-'+case.lower()+'-joined-worker-output-v1'
                 and projection['origin']=='joined-worker-output' and projection['terminal_diagnostic']=='ASEVD409'
                 and type(projection['stdout_bytes']) is int and projection['stdout_bytes']==0
                 and type(projection['stderr_bytes']) is int and 0<projection['stderr_bytes']<=2048
                 and projection['native_authority'] is False)
    alloc=projection['allocation'];exact_object(alloc,('schema','phase','operation','stageOutcome','terminalCode','errorClass','nativeErrno'))
    require_data(alloc['schema']=='evidence-allocation-failure-v1' and alloc['phase']=='Allocation'
                 and alloc['operation']=='CreateSlot' and alloc['stageOutcome']=='Failed'
                 and alloc['terminalCode']=='StageFailed' and alloc['errorClass']=='Io'
                 and (alloc['nativeErrno'] is None or type(alloc['nativeErrno']) is int and 1<=alloc['nativeErrno']<=4095))
    exact_object(worker,('schema','stdout_base64','stderr_base64','stdout_bytes','stderr_bytes','native_authority'))
    require_data(worker['schema']=='issue779-'+case.lower()+'-joined-worker-raw-v1' and worker['native_authority'] is False
                 and worker['stdout_base64']=='' and type(worker['stdout_bytes']) is int and worker['stdout_bytes']==0
                 and type(worker['stderr_bytes']) is int and 0<worker['stderr_bytes']<=2048
                 and type(worker['stderr_base64']) is str)
    stdout=base64.b64decode(worker['stdout_base64'],validate=True)
    stderr=base64.b64decode(worker['stderr_base64'],validate=True)
    require_data(base64.b64encode(stdout).decode('ascii')==worker['stdout_base64']
                 and base64.b64encode(stderr).decode('ascii')==worker['stderr_base64']
                 and stdout==b'' and len(stderr)==worker['stderr_bytes']==projection['stderr_bytes'])
    worker_lines=stderr.splitlines(keepends=True)
    require_data(len(worker_lines)==2 and worker_lines[1]==WORKER_TERMINAL and decode_data(worker_lines[0])==alloc)
    validate_failure(failure)
    return {'lines':lines,'kernel':kernel,'stdout':stdout,'stderr':stderr,'failure':failure}

UINT32_MAX = (1 << 32) - 1

UINT64_MAX = (1 << 64) - 1

def inspect_archive(data):
    """Inspect bounded root-retained canonical bytes; raw data remains private."""
    raw = inspect_retention(data, ARCHIVE_NAMES, NEGATIVE_CAPS)
    values = project_slot_json_members(raw)
    values['_retained_raw'] = raw
    return values

def validate_native_result(value):
    """Require the fixed negative result; it grants no positive custody or Trusted status."""
    fields = {'schema', 'generation', 'source_revision', 'base_revision', 'control',
              'root_launch_join_status', 'root_stdout_bytes', 'worker_terminal_from_original_monitor',
              'original_csharp_joins_required', 'account_disposition', 'native_acceptance',
              'observation_only', 'policy_sha256', 'other_controls'}
    require(type(value) is dict and set(value) == fields, 'negative-case-closed-fields')
    require(value['schema'] == 'issue779-negative-slot-fixture-v1'
            and value['source_revision'] == SOURCE and value['control'] == NEGATIVE_CASE
            and value['base_revision'] == PARENT
            and type(value['generation']) is str and re.fullmatch('[0-9a-f]{32}', value['generation'])
            and value['generation'] != '0' * 32
            and type(value['policy_sha256']) is str and re.fullmatch('[0-9a-f]{64}', value['policy_sha256'])
            and type(value['root_launch_join_status']) is int and value['root_launch_join_status'] == 1
            and type(value['root_stdout_bytes']) is int and value['root_stdout_bytes'] == 0
            and value['worker_terminal_from_original_monitor'] is True
            and value['original_csharp_joins_required'] is True
            and value['account_disposition'] == 'preserved-quarantined'
            and value['native_acceptance'] is False and value['observation_only'] is True
            and value['other_controls'] == 'not-qualified-by-this-fixture', 'negative-case-result')

SLOT_SENTINEL_BYTES = b'issue779-owned-slot-sentinel\n'

SLOT_SENTINEL_SHA256 = hashlib.sha256(SLOT_SENTINEL_BYTES).hexdigest()

SLOT_FRAME_MEMBERS = (
    'negative-setup.json',
    'negative-post-join.json',
    'negative-worker-projection.json',
    'negative-kernel-observation.json',
    'negative-worker-raw.json',
    'negative-root-failure.json',
    'negative-root-terminal.txt',
)

SLOT_DESCRIPTOR_KEYS = frozenset((
    'schema', 'run_id', 'worker_pid', 'broker_pid', 'worker_uid', 'worker_gid',
    'subject_uid', 'subject_gid', 'unit', 'cgroup', 'job_deadline_utc',
    'tool_root', 'subject_root', 'output_parent', 'output_slot', 'dotnet_path',
    'test_output_root', 'policy_file', 'mode', 'socket_path', 'descriptor_path',
    'entry_sha256', 'policy_sha256', 'base_revision', 'subject_revision',
    'workflow_identity', 'provider', 'platform', 'proof_digest',
    'output_parent_identity', 'observation_profile_ids', 'observation_producer_ids',
    'paths', 'admission_seconds', 'start_seconds', 'collection_seconds',
    'cleanup_seconds', 'stopping_seconds', 'diff_file', 'diff_sha256', 'solution',
))

SLOT_IDENTITY_KEYS = ('device_major', 'device_minor', 'inode', 'uid', 'gid', 'mode', 'links', 'length')

def _slot_identity(value):
    exact_object(value, SLOT_IDENTITY_KEYS)
    for key in ('device_major', 'device_minor'):
        require_data(type(value[key]) is int and 0 <= value[key] <= UINT32_MAX)
    require_data(type(value['inode']) is int and 0 < value['inode'] <= UINT64_MAX)
    require_data(type(value['uid']) is int and 0 <= value['uid'] < UINT32_MAX)
    require_data(type(value['gid']) is int and 0 <= value['gid'] < UINT32_MAX)
    require_data(type(value['mode']) is int and 0 <= value['mode'] <= UINT32_MAX)
    require_data(type(value['links']) is int and 0 < value['links'] <= UINT32_MAX)
    require_data(type(value['length']) is int and 0 <= value['length'] <= UINT64_MAX)

def _slot_descriptor(raw, generation, uid, gid, subject_uid, subject_gid):
    require_data(type(raw) is bytes and 0 < len(raw) <= 65536 and b'\n' not in raw and b'\r' not in raw)
    value = decode_data(raw)
    exact_object(value, SLOT_DESCRIPTOR_KEYS)
    require_data(value['schema'] == 'evidence-worker-linux-v1'
                 and value['run_id'] == 'csharp/' + generation)
    require_data(type(value['worker_pid']) is int and 1 <= value['worker_pid'] < (1 << 31)
                 and type(value['broker_pid']) is int and 1 <= value['broker_pid'] < (1 << 31)
                 and value['worker_pid'] != value['broker_pid'])
    for key in ('worker_uid', 'worker_gid', 'subject_uid', 'subject_gid'):
        require_data(type(value[key]) is int and 0 < value[key] < UINT32_MAX)
    require_data(value['worker_uid'] == uid and value['worker_gid'] == gid
                 and value['subject_uid'] == subject_uid and value['subject_gid'] == subject_gid)
    unit = 'appsurface-evidence-worker-' + generation + '.service'
    require_data(value['unit'] == unit and value['cgroup'] == '/system.slice/' + unit
                 and value['output_slot'] == 'evidence' and value['mode'] == 'observation'
                 and value['provider'] == 'github-actions' and value['platform'] == 'linux-x64'
                 and value['proof_digest'] == '')
    string_fields = SLOT_DESCRIPTOR_KEYS - {
        'worker_pid', 'broker_pid', 'worker_uid', 'worker_gid', 'subject_uid', 'subject_gid',
        'output_parent_identity', 'observation_profile_ids', 'observation_producer_ids', 'paths',
        'admission_seconds', 'start_seconds', 'collection_seconds', 'cleanup_seconds', 'stopping_seconds',
        'diff_file', 'diff_sha256', 'solution',
    }
    require_data(all(type(value[key]) is str for key in string_fields))
    require_data(all(value[key] is None or type(value[key]) is str for key in ('diff_file', 'diff_sha256', 'solution')))
    for key in ('observation_profile_ids', 'observation_producer_ids', 'paths'):
        require_data(type(value[key]) is list and all(type(item) is str for item in value[key]))
    for key in ('admission_seconds', 'start_seconds', 'collection_seconds', 'cleanup_seconds', 'stopping_seconds'):
        require_data(type(value[key]) is int and value[key] >= 0)
    for key in ('entry_sha256', 'policy_sha256'):
        require_data(re.fullmatch('[0-9a-f]{64}', value[key]) is not None)
    require_data(_slot_os.path.isabs(value['output_parent'])
                 and _slot_os.path.isabs(value['test_output_root'])
                 and _slot_os.path.normpath(_slot_os.path.join(value['output_parent'], '../raw-results'))
                 == _slot_os.path.normpath(value['test_output_root']))
    exact_object(value['output_parent_identity'], ('device_major', 'device_minor', 'inode', 'uid', 'gid'))
    parent = value['output_parent_identity']
    require_data(type(parent['device_major']) is int and 0 <= parent['device_major'] <= UINT32_MAX
                 and type(parent['device_minor']) is int and 0 <= parent['device_minor'] <= UINT32_MAX
                 and type(parent['inode']) is int and 0 < parent['inode'] <= UINT64_MAX
                 and type(parent['uid']) is int and 0 < parent['uid'] < UINT32_MAX
                 and type(parent['gid']) is int and 0 < parent['gid'] < UINT32_MAX
                 and parent['uid'] == uid and parent['gid'] == gid)
    return value

def _slot_account_ids(raw, uid, gid, subject_uid, subject_gid):
    """The actual root fixture emits one ordered five-column TSV record."""
    require_data(type(raw) is bytes and 0 < len(raw) <= 128
                 and raw.endswith(b'\n') and raw.count(b'\n') == 1 and b'\r' not in raw)
    fields = raw[:-1].split(b'\t')
    require_data(len(fields) == 5 and all(re.fullmatch(rb'[1-9][0-9]*', field) is not None for field in fields))
    numbers = tuple(int(field) for field in fields)
    require_data(numbers[:4] == (uid, gid, subject_uid, subject_gid)
                 and all(0 < number < UINT32_MAX for number in numbers)
                 and len({gid, subject_gid, numbers[4]}) == 3)
    return numbers[4]

def _slot_validate_metadata(setup, after, case, uid, gid, subject_uid, results_gid):
    for value in (setup, after):
        parent = value['parent']
        sentinel = value['sentinel']
        _slot_identity(parent)
        _slot_identity(sentinel)
        require_data(parent['uid'] == uid and parent['gid'] == gid and parent['mode'] == 0x41c0)
        require_data(parent['device_major'] == sentinel['device_major']
                     and parent['device_minor'] == sentinel['device_minor'])
        require_data(sentinel['mode'] == 0x8180 and sentinel['links'] == 1
                     and sentinel['length'] == len(SLOT_SENTINEL_BYTES))
        require_data(value['sha256'] == SLOT_SENTINEL_SHA256)
        if case == 'N05':
            slot = value['slot']
            _slot_identity(slot)
            require_data(slot['uid'] == uid and slot['gid'] == gid and slot['mode'] == 0x41c0
                         and slot['links'] >= 2 and slot['inode'] != parent['inode']
                         and slot['device_major'] == parent['device_major']
                         and slot['device_minor'] == parent['device_minor']
                         and sentinel['inode'] not in (parent['inode'], slot['inode'])
                         and sentinel['uid'] == uid and sentinel['gid'] == gid
                         and sentinel['device_major'] == slot['device_major']
                         and sentinel['device_minor'] == slot['device_minor'])
        else:
            target = value['target']
            link = value['link']
            _slot_identity(target)
            _slot_identity(link)
            require_data(target['uid'] == subject_uid and target['gid'] == results_gid
                         and target['mode'] == 0x41c8 and target['links'] >= 2
                         and target['inode'] != parent['inode']
                         and target['device_major'] == parent['device_major']
                         and target['device_minor'] == parent['device_minor'])
            require_data(link['uid'] == 0 and link['gid'] == 0 and link['mode'] == 0xa1ff
                         and link['links'] == 1 and link['length'] == len(b'../raw-results')
                         and link['inode'] not in (parent['inode'], target['inode'])
                         and link['device_major'] == parent['device_major']
                         and link['device_minor'] == parent['device_minor'])
            require_data(sentinel['inode'] not in (parent['inode'], target['inode'], link['inode'])
                         and sentinel['uid'] == 0 and sentinel['gid'] == 0
                         and sentinel['device_major'] == target['device_major']
                         and sentinel['device_minor'] == target['device_minor']
                         and value['target_sha256'] == SLOT_SENTINEL_SHA256)

def validate_slot_archive(values, case, expected_generation, expected_uid, expected_gid,
                          expected_subject_uid, expected_subject_gid):
    """Validate fixed retained N05/N06 members as detached data; never creates native credit.

    values is the raw-member mapping returned by inspect_retention. The exact seven
    frame members, descriptor, account ID map, and case-specific full stdout/stderr
    bytes are consumed by fixed archive names. This adapter has no caller override map,
    alias lookup, process, filesystem, Git, or network operation. Start time is
    read from the kernel record itself because the retained descriptor has no
    start-time field; this check is only consistency. A caller must independently
    authenticate the root-private archive and original-worker provenance.
    """
    try:
        require_data(type(values) is dict and type(case) is str and case in ('N05', 'N06'))
        require_data(type(expected_generation) is str
                     and re.fullmatch('[0-9a-f]{32}', expected_generation) is not None
                     and expected_generation != '0' * 32)
        for number in (expected_uid, expected_gid, expected_subject_uid, expected_subject_gid):
            require_data(type(number) is int and 0 < number < UINT32_MAX)
        require_data(expected_uid != expected_subject_uid and expected_gid != expected_subject_gid)
        stdout_name = case.lower() + '-worker.stdout'
        stderr_name = case.lower() + '-worker.stderr'
        opposite = 'n06' if case == 'N05' else 'n05'
        required = set(SLOT_FRAME_MEMBERS) | {
            'negative-descriptor.json', 'negative-account-ids.tsv', stdout_name, stderr_name,
        }
        require_data(required <= set(values))
        require_data(opposite + '-worker.stdout' not in values and opposite + '-worker.stderr' not in values)
        require_data(all(type(values[name]) is bytes for name in required))
        caps = {
            'negative-setup.json': 1024, 'negative-post-join.json': 1024,
            'negative-worker-projection.json': 1024, 'negative-kernel-observation.json': 4097,
            'negative-worker-raw.json': 4097, 'negative-root-failure.json': 1024,
        }
        for name, cap in caps.items():
            raw = values[name]
            require_data(0 < len(raw) <= cap and raw.endswith(b'\n')
                         and raw.count(b'\n') == 1 and b'\r' not in raw)
        require_data(values['negative-root-terminal.txt'] == ROOT_TERMINAL)
        frame_bytes = b''.join(values[name] for name in SLOT_FRAME_MEMBERS)
        frames = validate_fixture_frames(frame_bytes, case)
        setup = decode_data(values['negative-setup.json'])
        after = decode_data(values['negative-post-join.json'])
        descriptor = _slot_descriptor(values['negative-descriptor.json'], expected_generation,
                                      expected_uid, expected_gid, expected_subject_uid, expected_subject_gid)
        results_gid = _slot_account_ids(values['negative-account-ids.tsv'], expected_uid, expected_gid,
                                        expected_subject_uid, expected_subject_gid)
        _slot_validate_metadata(setup, after, case, expected_uid, expected_gid, expected_subject_uid, results_gid)
        parent = setup['parent']
        descriptor_parent = descriptor['output_parent_identity']
        require_data(all(parent[key] == descriptor_parent[key]
                         for key in ('device_major', 'device_minor', 'inode', 'uid', 'gid')))
        kernel = frames['kernel']
        process = kernel['process']
        stdout = values[stdout_name]
        stderr = values[stderr_name]
        require_data(stdout == frames['stdout'] and stderr == frames['stderr'])
        require_data(stdout == b'' and len(stderr) > 0)
        require_data(check_kernel_record(
            values['negative-kernel-observation.json'],
            expected_generation=expected_generation,
            expected_uid=expected_uid,
            expected_gid=expected_gid,
            expected_pid=descriptor['worker_pid'],
            expected_starttime_ticks=process['starttime_ticks'],
            expected_descriptor_sha256=hashlib.sha256(values['negative-descriptor.json']).hexdigest(),
            expected_stdout_sha256=hashlib.sha256(stdout).hexdigest(),
            expected_stdout_bytes=len(stdout),
            expected_stderr_sha256=hashlib.sha256(stderr).hexdigest(),
            expected_stderr_bytes=len(stderr),
        ) is True)
        return True
    except (ValueError, TypeError, KeyError, OverflowError, RecursionError, UnicodeError, OSError):
        raise ValueError('slot-archive-data-rejected') from None

def validate_negative_archive(values):
    """Bind the fixture result, original root stream, slot metadata and kernel record."""
    raw=values['_retained_raw']; result=values['fixture-result.json']
    validate_native_result(result)
    require(result['source_revision']==SOURCE and result['base_revision']==PARENT
            and result['control']==NEGATIVE_CASE and result['root_launch_join_status']==1
            and result['native_acceptance'] is False and result['observation_only'] is True, 'slot-fixture-result-binding')
    parts=tuple(SLOT_FRAME_MEMBERS)
    needed=set(parts)|{'negative-descriptor.json','negative-account-ids.tsv',
        NEGATIVE_CASE.lower()+'-worker.stdout',NEGATIVE_CASE.lower()+'-worker.stderr','logs/n01.stdout','logs/n01.stderr'}
    require(needed <= set(raw), 'slot-private-record-missing')
    frame=b''.join(raw[name] for name in parts)
    require(raw['logs/n01.stdout']==b'' and raw['logs/n01.stderr']==frame, 'slot-original-root-stream-binding')
    descriptor=decode_data(raw['negative-descriptor.json'])
    require(descriptor.get('policy_sha256')==result['policy_sha256'], 'slot-policy-binding')
    require(validate_slot_archive(raw, NEGATIVE_CASE, result['generation'], descriptor['worker_uid'],
        descriptor['worker_gid'], descriptor['subject_uid'], descriptor['subject_gid']) is True, 'slot-archive')

def validate_n03_archive(values):
    return validate_shared_n03_archive(values, SOURCE, require=require)

def validate(raw, *, source, base, entry_sha, modules, case):
    """Apply original detached predicates to actual retained bytes only.

    The closed case selector binds the retained bytes to N05 or N06. This
    function starts no process or owner.
    """
    global SOURCE, PARENT, NEGATIVE_CASE, CANDIDATE_ENTRY_SHA, cancellation_archive
    require(type(case) is str and case in ('N05', 'N06'), 'slot-case-selector')
    SOURCE, PARENT, NEGATIVE_CASE, CANDIDATE_ENTRY_SHA = source, base, case, entry_sha
    values = inspect_archive(raw)
    require('fixture-result.json' in values, 'fixture-result-missing')
    validate_negative_archive(values)
    validate_n03_archive(values)
    return values
