"""Closed fixture data checks only. Never authenticate native actors or grant acceptance."""
import hashlib
import json
import re
from check_kernel_record import check_kernel_record
from check_observation_failure import validate_failure as validate_observation_failure

ROOT_TERMINAL = b'ASEVD410: The protected empty Observation execution or final cleanup could not be established. Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n'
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

WORKER_402 = b'ASEVD402: The protected broker identity changed. Fix: use an explicit mode and supported protected worker. See start-here/evidencehost.md.\n'
HELPER_KEYS = ('schema','status','generation','owner_pid','owner_start_ticks','owner_uid4',
    'owner_gid4','owner_groups','worker_pid','worker_start_ticks','worker_uid4','worker_gid4',
    'worker_groups','worker_stop_observed','ready_committed_notification',
    'replacement_peer_tuple_matched','replacement_request_bytes','replacement_received_bytes',
    'peer_live_identity_rechecked','replacement_write_shutdown','native_authority')
LIVE_KEYS = ('schema','pid','starttime_ticks','uid4','gid4','groups','control_group',
    'native_executable_matches','managed_argv_matches','native_authority',
    'no_new_privileges','cap_inheritable','cap_permitted','cap_effective','cap_bounding','cap_ambient')
DESCRIPTOR_KEYS = ('schema', 'run_id', 'worker_pid', 'broker_pid', 'worker_uid', 'worker_gid', 'subject_uid', 'subject_gid', 'unit', 'cgroup', 'job_deadline_utc', 'tool_root', 'subject_root', 'output_parent', 'output_slot', 'dotnet_path', 'test_output_root', 'policy_file', 'mode', 'socket_path', 'descriptor_path', 'entry_sha256', 'policy_sha256', 'base_revision', 'subject_revision', 'workflow_identity', 'provider', 'platform', 'proof_digest', 'output_parent_identity', 'observation_profile_ids', 'observation_producer_ids', 'paths', 'admission_seconds', 'start_seconds', 'collection_seconds', 'cleanup_seconds', 'stopping_seconds', 'diff_file', 'diff_sha256', 'solution')

def closed_uint(value,minimum=1,maximum=(1<<32)-2):
    require_data(type(value) is int and minimum<=value<=maximum)

def check_n04_records(root_stderr,helper_stdout,helper_stderr,helper_live_raw,descriptor_raw,*,
                      generation,request_sha256,expected_helper_unit):
    """Detached consistency only: all paths/images/units/bytes need external source-bound custody.

    Full worker output is compared through the original C# full-pump hash/count guard
    against the fixed expected 402 bytes. This is NOT an independent raw-worker capture.
    Actual helper PROC samples and pidfd/peer provenance cannot be established by JSON.
    """
    require_data(type(generation) is str and re.fullmatch('[0-9a-f]{32}',generation) is not None
                 and generation!='0'*32)
    require_data(type(request_sha256) is str and re.fullmatch('[0-9a-f]{64}',request_sha256) is not None)
    require_data(expected_helper_unit=='appsurface-evidence-n04-coordinator-'+generation+'.service')
    require_data(type(root_stderr) is bytes and 0<len(root_stderr)<=6144 and root_stderr.endswith(b'\n')
                 and b'\r' not in root_stderr)
    lines=root_stderr.splitlines(keepends=True)
    require_data(len(lines)==3 and all(x.endswith(b'\n') for x in lines)
                 and len(lines[0])<=4097 and len(lines[1])<=1024 and lines[2]==ROOT_TERMINAL)
    failure=validate_failure(decode_data(lines[1]))
    require_data(failure['phase'] in ('ServerRun','ServerCompletion') and failure['error_kind']=='Admission'
                 and failure['diagnostic_code']=='ASEVD410' and failure['account_failure'] is None
                 and failure['custody_failure'] is None)
    require_data(type(helper_stdout) is bytes and 0<len(helper_stdout)<=4096
                 and helper_stdout.endswith(b'\n') and helper_stdout.count(b'\n')==1
                 and helper_stderr==b'')
    helper=decode_data(helper_stdout);exact_object(helper,HELPER_KEYS)
    require_data(helper['schema']=='issue779-n04-root-coordinator-result-v2'
                 and helper['status']=='observed' and helper['generation']==generation
                 and helper['native_authority'] is False)
    for key in ('owner_pid','worker_pid'): closed_uint(helper[key],1,(1<<31)-1)
    for key in ('owner_start_ticks','worker_start_ticks'): closed_uint(helper[key],1,(1<<64)-1)
    for key in ('worker_stop_observed','ready_committed_notification','replacement_peer_tuple_matched',
                'peer_live_identity_rechecked','replacement_write_shutdown'):
        require_data(helper[key] is True)
    for key in ('replacement_request_bytes','replacement_received_bytes'):
        require_data(type(helper[key]) is int and helper[key]==0)
    live=decode_data(helper_live_raw);exact_object(live,LIVE_KEYS)
    for name,expected in (('no_new_privileges',1),('cap_inheritable',0),('cap_permitted',524333),
                          ('cap_effective',524333),('cap_bounding',524333),('cap_ambient',0)):
        require_data(type(live[name]) is int and live[name]==expected)
    require_data(live['schema']=='issue779-n04-helper-live-v2' and live['native_authority'] is False
                 and live['native_executable_matches'] is True and live['managed_argv_matches'] is True)
    closed_uint(live['pid'],1,(1<<31)-1);closed_uint(live['starttime_ticks'],1,(1<<64)-1)
    require_data(live['control_group']=='/system.slice/'+expected_helper_unit
                 and len({live['pid'],helper['owner_pid'],helper['worker_pid']})==3)
    require_data(type(descriptor_raw) is bytes and 0<len(descriptor_raw)<=65536)
    descriptor=decode_data(descriptor_raw);exact_object(descriptor,DESCRIPTOR_KEYS)
    require_data(descriptor['schema']=='evidence-worker-linux-v1' and descriptor['run_id']=='csharp/'+generation
                 and descriptor['broker_pid']==helper['owner_pid'] and descriptor['worker_pid']==helper['worker_pid'])
    for key in ('worker_uid','worker_gid','subject_uid','subject_gid'): closed_uint(descriptor[key])
    for obj,uid,gid in ((helper,0,0),(live,0,0)):
        names=('owner_uid4','owner_gid4','owner_groups') if obj is helper else ('uid4','gid4','groups')
        require_data(obj[names[0]]==[uid]*4 and obj[names[1]]==[gid]*4
                     and type(obj[names[2]]) is list and obj[names[2]] in ([],[0]))
        require_data(all(type(x) is int for name in names for x in obj[name]))
    uid,gid=descriptor['worker_uid'],descriptor['worker_gid']
    require_data(helper['worker_uid4']==[uid]*4 and helper['worker_gid4']==[gid]*4
                 and type(helper['worker_groups']) is list and helper['worker_groups'] in ([],[gid]))
    require_data(all(type(x) is int for name in ('worker_uid4','worker_gid4','worker_groups') for x in helper[name]))
    workspace='/run/appsurface-evidence-'+generation
    unit='appsurface-evidence-worker-'+generation+'.service'
    require_data(descriptor['unit']==unit and descriptor['cgroup']=='/system.slice/'+unit
                 and descriptor['descriptor_path']==workspace+'/worker/worker-control.json'
                 and descriptor['socket_path']==workspace+'/worker/broker/control.sock'
                 and descriptor['output_parent']==workspace+'/output'
                 and descriptor['output_slot']=='evidence' and descriptor['test_output_root']==workspace+'/raw-results'
                 and descriptor['provider']=='github-actions' and descriptor['platform']=='linux-x64'
                 and descriptor['proof_digest']=='')
    check_kernel_record(lines[0],expected_generation=generation,expected_uid=uid,expected_gid=gid,
        expected_pid=descriptor['worker_pid'],expected_starttime_ticks=helper['worker_start_ticks'],
        expected_descriptor_sha256=hashlib.sha256(descriptor_raw).hexdigest(),
        expected_stdout_sha256=hashlib.sha256(b'').hexdigest(),expected_stdout_bytes=0,
        expected_stderr_sha256=hashlib.sha256(WORKER_402).hexdigest(),expected_stderr_bytes=len(WORKER_402))
    return {'schema':'issue779-n04-detached-consistency-v1','control':'N04','generation':generation,
        'worker_pid':helper['worker_pid'],'worker_starttime_ticks':helper['worker_start_ticks'],
        'replacement_pid':live['pid'],'original_broker_pid':helper['owner_pid'],
        'descriptor_sha256':hashlib.sha256(descriptor_raw).hexdigest(),'request_sha256':request_sha256,
        'worker_full_output_matches_fixed402_via_original_holder':True,
        'independent_raw_worker_capture':False,'observation_only':True,
        'native_authority':False,'native_acceptance':False}
