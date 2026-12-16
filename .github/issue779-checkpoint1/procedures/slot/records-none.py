"""Check the N01–N03 receipts in the original members returned by the retained archive reader.

These predicates establish data consistency only. The original protected execution and numeric
terminal result are independently required.
"""

import hashlib
import json
import re

from check_n03_result import require_n03_live_records, require_n03_result


class Rejected(ValueError):
    def __init__(self, category):
        super().__init__('native-test-rejected')
        self.category = category


def require(value, category):
    if not value:
        raise Rejected(category)


def decode(data):
    """Decode a UTF-8 receipt with unique field names at every nesting level."""
    def unique(rows):
        result = {}
        for key, value in rows:
            require(key not in result, 'duplicate-json')
            result[key] = value
        return result

    return json.loads(data.decode('utf-8'), object_pairs_hook=unique)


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
    'logs/n01-observer-terminal.json', 'logs/kill.log', 'logs/stop.log', 'logs/n02.file-limit',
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


def validate_native_result(value, *, source, base):
    """Bind the closed fixture result to this source and its recorded parent revision."""
    require(set(value) == {
        'worker_unit', 'input_generation', 'base_revision', 'file_inspection', 'n03_exit',
        'canonical_verification', 'policy_sha256', 'n01_exit', 'n03_result_sha256', 'trusted_enabled',
        'native_controls_executed', 'source_revision', 'generation', 'owned_process_groups_joined',
        'schema', 'remaining_thirteen_controls', 'n02_exit', 'owner_unit',
    }, 'native-case-closed-fields')
    require(value['schema'] == 'issue779-native-n01-n02-n03-fixture-v1' and value['source_revision'] == source
            and value['base_revision'] == base
            and re.fullmatch('[0-9a-f]{32}', value['generation']) and re.fullmatch('[0-9a-f]{64}', value['policy_sha256'])
            and value['owner_unit'] == 'appsurface-evidence-owner-' + value['generation'] + '.service'
            and value['worker_unit'] == 'appsurface-evidence-worker-' + value['generation'] + '.service'
            and type(value['n01_exit']) is int and value['n01_exit'] == 0
            and type(value['n02_exit']) is int and value['n02_exit'] == 1
            and type(value['n03_exit']) is int and value['n03_exit'] == 0
            and re.fullmatch('[0-9a-f]{64}', value['n03_result_sha256'])
            and value['native_controls_executed'] == ['N02', 'N03', 'N01']
            and value['owned_process_groups_joined'] is True
            and value['trusted_enabled'] is False and value['remaining_thirteen_controls'] == 'pending',
            'native-case-receipt')


def validate_n03_archive(members, *, source, expected_hash):
    """Check the exact N03 bytes, including the terminal newline, before comparing live identities."""
    raw = members.get('logs/n03/result.json')
    require(raw is not None, 'n03-result-missing')
    result = require_n03_result(raw, source)
    require(hashlib.sha256(raw).hexdigest() == expected_hash, 'n03-result-binding')
    live = {name: decode(members[name]) for name in (
        'logs/n03/worker-live.json', 'logs/n03/broker-live.json', 'logs/n03/broker-live-after.json',
    ) if name in members}
    require_n03_live_records(live, result, require=require)


def validate(members, *, source, base, generation):
    """Check one structurally verified member set against this invocation's expected identities."""
    require('fixture-result.json' in members, 'fixture-result-missing')
    fixture = decode(members['fixture-result.json'])
    require(type(fixture) is dict and fixture.get('input_generation') == generation, 'fixture-generation')
    validate_native_result(fixture, source=source, base=base)
    validate_n03_archive(members, source=source, expected_hash=fixture['n03_result_sha256'])
