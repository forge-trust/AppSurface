"""Historical detached archive predicates; current source/base are bound by the caller.

These functions establish data consistency only, never a native owner or acceptance.
The fixed root procedure and original numeric terminal are independently required.
"""
import hashlib, json, re, io, tarfile, math, os, stat, base64, types, sys
from check_n03_result import require_n03_live_records, require_n03_result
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

def decode(data):
    return json.loads(data.decode('utf-8'), object_pairs_hook=unique)

def sha(data):
    return hashlib.sha256(data).hexdigest()

ARCHIVE_NAMES = {
    'logs/n03/broker.events.jsonl',
    'logs/n03/broker.stderr',
    'logs/n03/worker.stdout',
    'logs/n03/worker.stderr',
    'logs/n03/worker-peer.trace',
    'logs/n03/broker-live.json',
    'logs/n03/broker-live.json.argv',
    'logs/n03/broker-live-after.json',
    'logs/n03/broker-live-after.json.argv',
    'logs/n03/worker-live.json',
    'logs/n03/worker-live.json.argv',
    'logs/n03/result.json',
    'logs/n03/failure.json',

    'retention-selection.json', 'fixture-stdout.log', 'fixture-stderr.log', 'fixture-result.json',
    'raw-evidence-plan.json', 'raw-evidence-manifest.json', 'raw-evidence-summary.json', 'worker-live.json',
    'request-policy.sha256', 'final-files.sha256', 'logs/n01.stdout', 'logs/n01.stderr', 'logs/n02.stdout',
    'logs/n02.stderr', 'logs/n02.trace', 'logs/observer.stdout', 'logs/observer.stderr',
    'logs/n01-observer-terminal.json', 'logs/kill.log', 'logs/stop.log',    'logs/n02.file-limit',
    'logs/n02.limits',
    'logs/n02.facts.json',
    'logs/n02.io.trace',
    'logs/n02.credentials.json',
    'logs/n02-higher.stdout',
    'logs/n02-higher.stderr',
    'logs/n02-higher.trace',
    'logs/n02-higher.file-limit',
    'logs/n02-higher.limits',
    'logs/n02-higher.facts.json',
    'logs/n02-higher.io.trace',
    'logs/n02-higher.credentials.json',
    'n02-startup-limit-diagnostic.pending',
    'n02-startup-limit-diagnostic.json',
}

def inspect_archive(data):
    require(0 < len(data) <= 33619968, 'archive-size')
    values, total, names = {}, 0, []
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:') as archive:
        for member in archive:
            require(member.name in ARCHIVE_NAMES and member.name not in names and member.isfile()
                    and member.mode == 0o600 and member.uid == 0 and member.gid == 0 and member.mtime == 0
                    and not member.pax_headers and not member.linkname and 0 <= member.size <= 8388608,
                    'archive-member')
            if member.name == 'logs/n01-observer-terminal.json':
                require(member.size <= 4096, 'observer-terminal-bound')
            names.append(member.name)
            require(len(names) <= len(ARCHIVE_NAMES), 'archive-count')
            total += member.size
            require(total <= 33554432 + 4096, 'archive-expanded-bound')
            stream = archive.extractfile(member)
            require(stream is not None, 'archive-file')
            with stream:
                content = stream.read(member.size + 1)
            require(len(content) == member.size, 'archive-short-read')
            if member.name in ('fixture-result.json', 'retention-selection.json', 'logs/n03/result.json', 'logs/n03/worker-live.json', 'logs/n03/broker-live.json', 'logs/n03/broker-live-after.json'):
                require(len(content) <= 4096, 'archive-json-size')
                values[member.name] = decode(content)
                if member.name == 'logs/n03/result.json':
                    values['n03-result-sha256'] = sha(content)
                    values['n03-result-raw'] = content
    require(names == sorted(names) and 'retention-selection.json' in values, 'archive-order-or-selection')
    selection = values['retention-selection.json']
    require(set(selection) == {'schema', 'selection_status', 'data_file_count', 'data_bytes', 'missing_fixed_file_count'}
            and selection['schema'] == 'issue779-native-retention-selection-v1'
            and selection['selection_status'] in ('parent-absent', 'parent-empty', 'one-namespace')
            and type(selection['data_file_count']) is int and selection['data_file_count'] == len(names) - 1
            and type(selection['data_bytes']) is int and 0 <= selection['data_bytes'] <= 33554432,
            'selection-schema')
    return values

def validate_native_result(value):
    require(set(value) == {'worker_unit', 'input_generation', 'base_revision', 'file_inspection', 'n03_exit', 'canonical_verification', 'policy_sha256', 'n01_exit', 'n03_result_sha256', 'trusted_enabled', 'native_controls_executed', 'source_revision', 'generation', 'owned_process_groups_joined', 'schema', 'remaining_thirteen_controls', 'n02_exit', 'owner_unit'}, 'native-case-closed-fields')
    require(value['schema'] == 'issue779-native-n01-n02-n03-fixture-v1' and value['source_revision'] == SOURCE
            and value['base_revision'] == PARENT
            and re.fullmatch('[0-9a-f]{32}', value['generation']) and re.fullmatch('[0-9a-f]{64}', value['policy_sha256'])
            and value['owner_unit'] == 'appsurface-evidence-owner-' + value['generation'] + '.service'
            and value['worker_unit'] == 'appsurface-evidence-worker-' + value['generation'] + '.service'
            and type(value['n01_exit']) is int and value['n01_exit'] == 0
            and type(value['n02_exit']) is int and value['n02_exit'] == 1
            and type(value['n03_exit']) is int and value['n03_exit'] == 0 and re.fullmatch('[0-9a-f]{64}', value['n03_result_sha256']) and value['native_controls_executed'] == ['N02', 'N03', 'N01'] and value['owned_process_groups_joined'] is True
            and value['trusted_enabled'] is False and value['remaining_thirteen_controls'] == 'pending', 'native-case-receipt')

def validate_n03_archive(values):
    require('logs/n03/result.json' in values, 'n03-result-missing')
    result = values['logs/n03/result.json']
    require_n03_result(values['n03-result-raw'], SOURCE)
    require(values['fixture-result.json']['n03_result_sha256']==values['n03-result-sha256'], 'n03-result-binding')
    require_n03_live_records(values, result, require=require)


def validate(raw, *, source, base, generation, entry_sha, modules):
    """Apply original detached predicates to actual retained bytes only.

    The fixed adapter loads a fresh module per call; current expected values
    cannot leak between selectors. This function starts no process or owner.
    """
    global SOURCE, PARENT, NEGATIVE_CASE, CANDIDATE_ENTRY_SHA, cancellation_archive
    SOURCE, PARENT, NEGATIVE_CASE, CANDIDATE_ENTRY_SHA = source, base, 'None', entry_sha
    values = inspect_archive(raw)
    require('fixture-result.json' in values, 'fixture-result-missing')
    require(type(values["fixture-result.json"]) is dict
            and values["fixture-result.json"].get("input_generation") == generation, "fixture-generation")
    validate_native_result(values["fixture-result.json"])
    validate_n03_archive(values)
    return values
