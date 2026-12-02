"""Historical detached archive predicates; current source/base are bound by the caller.

These functions establish data consistency only, never a native owner or acceptance.
The fixed root procedure and original numeric terminal are independently required.
"""
import json
from check_n03_result import validate_n03_archive as validate_shared_n03_archive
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

ARCHIVE_NAMES = {'final-files.sha256', 'fixture-result.json', 'fixture-stderr.log', 'fixture-stdout.log', 'logs/kill.log', 'logs/n01.stderr', 'logs/n01.stdout', 'logs/n02-higher.credentials.json', 'logs/n02-higher.facts.json', 'logs/n02-higher.file-limit', 'logs/n02-higher.io.trace', 'logs/n02-higher.limits', 'logs/n02-higher.stderr', 'logs/n02-higher.stdout', 'logs/n02-higher.trace', 'logs/n02.credentials.json', 'logs/n02.facts.json', 'logs/n02.file-limit', 'logs/n02.io.trace', 'logs/n02.limits', 'logs/n02.stderr', 'logs/n02.stdout', 'logs/n02.trace', 'logs/n03/broker-live-after.json', 'logs/n03/broker-live-after.json.argv', 'logs/n03/broker-live.json', 'logs/n03/broker-live.json.argv', 'logs/n03/broker.events.jsonl', 'logs/n03/broker.stderr', 'logs/n03/failure.json', 'logs/n03/result.json', 'logs/n03/worker-live.json', 'logs/n03/worker-live.json.argv', 'logs/n03/worker-peer.trace', 'logs/n03/worker.stderr', 'logs/n03/worker.stdout', 'logs/n04-helper.stderr', 'logs/n04-helper.stdout', 'logs/observer.stderr', 'logs/observer.stdout', 'logs/stop.log', 'n02-startup-limit-diagnostic.json', 'n02-startup-limit-diagnostic.pending', 'n04-account-ids.tsv', 'n04-consistency.json', 'n04-descriptor.json', 'n04-helper-live.json', 'n04-helper-result.json', 'n04-kernel-observation.json', 'n04-root-failure.json', 'n04-root-terminal.txt', 'n05-worker.stderr', 'n05-worker.stdout', 'n06-worker.stderr', 'n06-worker.stdout', 'negative-account-ids.tsv', 'negative-descriptor.json', 'negative-kernel-observation.json', 'negative-post-join.json', 'negative-root-failure.json', 'negative-root-terminal.txt', 'negative-setup.json', 'negative-worker-projection.json', 'negative-worker-raw.json', 'raw-evidence-manifest.json', 'raw-evidence-plan.json', 'raw-evidence-summary.json', 'request-policy.sha256', 'retention-selection.json', 'worker-live.json'}

NEGATIVE_CAPS = {
    'negative-setup.json':1024, 'negative-post-join.json':1024,
    'negative-worker-projection.json':1024, 'negative-kernel-observation.json':4097,
    'negative-worker-raw.json':4097, 'negative-root-failure.json':1024,
    'negative-root-terminal.txt':1024, 'negative-descriptor.json':65536,
    'negative-account-ids.tsv':128,
    'n05-worker.stdout':0, 'n05-worker.stderr':2048,
    'n06-worker.stdout':0, 'n06-worker.stderr':2048,
}

ARCHIVE_NAMES = ARCHIVE_NAMES | {'n04-descriptor.json', 'n04-helper-result.json', 'logs/n04-helper.stdout', 'n04-root-terminal.txt', 'n04-root-failure.json', 'n04-kernel-observation.json', 'n04-account-ids.tsv', 'n04-consistency.json', 'logs/n04-helper.stderr', 'n04-helper-live.json'}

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

def inspect_archive(data):
    """Inspect bounded root-retained canonical bytes; raw data remains private."""
    raw = inspect_retention(data, ARCHIVE_NAMES, NEGATIVE_CAPS)
    values = project_slot_json_members(raw)
    n04_caps = {'n04-account-ids.tsv':128, 'n04-consistency.json':2048,
                'n04-descriptor.json':65536, 'n04-helper-live.json':2048,
                'n04-helper-result.json':4096, 'n04-kernel-observation.json':4097,
                'n04-root-failure.json':1024, 'n04-root-terminal.txt':1024,
                'logs/n04-helper.stdout':4096, 'logs/n04-helper.stderr':0,
                'logs/n01.stdout':0, 'logs/n01.stderr':6144}
    require_data(all(len(raw[name]) <= cap for name,cap in n04_caps.items() if name in raw))
    for name in ('n04-consistency.json','n04-descriptor.json','n04-helper-live.json',
                 'n04-helper-result.json','n04-kernel-observation.json','n04-root-failure.json'):
        if name in raw:
            values[name] = decode_data(raw[name])
    values['_retained_raw'] = raw
    return values

def validate_n03_archive(values):
    return validate_shared_n03_archive(values, SOURCE, require=require)

def validate(raw, *, source, base, entry_sha, modules):
    """Apply original detached predicates to actual retained bytes only.

    The fixed adapter loads a fresh module per call; current expected values
    cannot leak between selectors. This function starts no process or owner.
    """
    global SOURCE
    SOURCE = source
    values = inspect_archive(raw)
    require('fixture-result.json' in values, 'fixture-result-missing')
    modules["n04-archive-data"].validate_n04_archive(
        values, records=modules["n04-record-data"], expected_source=source, expected_base=base)
    validate_n03_archive(values)
    return values
