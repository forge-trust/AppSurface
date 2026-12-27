"""Freeze one local candidate and drive a selected stock replay outside the checkout.

protects=source, installed worker, prepared browser, package and launched image continuity
fails_when=a different pack, payload, driver, run or incomplete evidence gets credit
no_claim=authorization, published acceptance, native qualification or real provider authentication
"""
from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys

from replay_environment import (FIXTURE_SDK_IMAGE, SDK_VERSION, is_successful_preparation, keycloak_fixture_image,
                                prepared_file_manifest, publish_bytes_exclusive, read_json_receipt,
                                verify_prepared_closure)
from worker_payload import (PURE_LIBRARY, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY,
                            contains_worker_payload)

HERE = Path(__file__).resolve().parent
PURE = PURE_LIBRARY.removesuffix('.dll')
ADAPTER = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak'
DRIVERS = ('candidate_replay.py', 'run-normal-supervised.py', 'managed-seed-readback.py', 'prime-legacy-volume.py',
           'cleanup-stopped-normal.py', 'replay_environment.py', 'worker_payload.py', 'package_consumer.py',
           'package_worker.py', 'combined_acceptance.py', 'combined_inventory.py')
GROUPS = ('cold', 'neutral', 'skoolit', 'tunnel', 'legacy-uid1000')
CONTROLS = ('post-seed-clean', 'drift-client', 'drift-mapper', 'drift-broker')
MATRIX = (*GROUPS, 'baseline', *CONTROLS)
# Keep the acceptance inventory independent of the driver selection table.
CASES = {
    'cold': ('neutral-fresh',),
    'neutral': ('neutral-fresh', 'neutral-repeat'),
    'skoolit': ('skoolit-fresh', 'skoolit-repeat', 'skoolit-google', 'skoolit-google-removed',
                'skoolit-seed-failure', 'skoolit-google-id-only', 'skoolit-google-secret-only',
                'skoolit-unapproved-issuer'),
    'tunnel': ('skoolit-tunnel', 'skoolit-unapproved-issuer'),
    # A blocked contender finishes while the incumbent still owns the volume.
    'legacy-uid1000': ('legacy-missing', 'legacy-explicit-contender', 'legacy-repeat', 'legacy-moved',
                       'legacy-repeat-contender', 'legacy-explicit'),
    'baseline': ('contention', 'recover-live', 'success', 'restart', 'public-secret', 'seed-failure',
                 'uncertain-stop', 'blocked-restart', 'recover-wrong', 'recover-correct', 'recover-stale'),
    **{control: (control,) for control in CONTROLS},
}
BROWSER_CASES = {'neutral-fresh', 'neutral-repeat', 'skoolit-fresh', 'skoolit-repeat', 'skoolit-google',
                 'skoolit-google-removed', 'skoolit-tunnel', 'legacy-repeat', 'legacy-explicit', 'success',
                 'restart', 'uncertain-stop', 'post-seed-clean'}


def require(condition, message):
    """Keep errors bounded and independent of paths, process streams and server data."""
    if not condition:
        raise ValueError(message)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def is_hash(value):
    return isinstance(value, str) and re.fullmatch('[a-f0-9]{64}', value) is not None and value != '0' * 64


def write(path, value):
    """Commit one private record, never replacing a previous attempt."""
    publish_bytes_exclusive(path, (json.dumps(value, indent=2, sort_keys=True) + '\n').encode())


def source_identity(commit):
    """Only freeze a clean committed checkout of the revision independently selected by the operator."""
    def git(*args):
        return subprocess.check_output(['git', *args], cwd=HERE.parents[1], stderr=subprocess.DEVNULL,
                                       text=True, timeout=15).strip()

    require(re.fullmatch('[0-9a-f]{40}', commit) and git('rev-parse', 'HEAD') == commit
            and not git('status', '--porcelain', '--untracked-files=all'), 'wrong revision or dirty checkout')
    return dict(commit=commit, tree=git('rev-parse', 'HEAD^{tree}'))


def check_consumer(receipt, commit):
    """Require the clean local E13 run, its negative controls and both exact dependency inventories."""
    require(is_successful_preparation(receipt) and receipt['source'] == 'local-rehearsal'
            and receipt['scope'] == 'synthetic-loopback' and receipt['stage'] == 'complete'
            and receipt['sourceCommit'] == commit and receipt['sdk'] == SDK_VERSION
            and receipt['emptyRuntimeCache'] is True, 'wrong package rehearsal')
    missing = receipt['missingPayload']
    require(missing['code'] == 'ASKEYC022' and type(missing['exit']) is int and missing['exit'] > 0
            and all(type(case['exit']) is int for case in receipt['workerCases'])
            and [(case['code'], case['exit']) for case in receipt['workerCases']]
            == [('Ready', 0), ('ChallengeRejected', 20)], 'missing installed-worker controls')
    for name in ('global.json', 'package_consumer.py', 'package_worker.py', 'worker_payload.py',
                 'replay_environment.py', 'package-consumer/Program.cs', 'integrated-host/IntegratedHost.cs', 'supervised-web/Program.cs',
                 'SupervisedFixtureTransport.cs', 'SeedReceipt.cs'):
        root = HERE.parents[1] if name == 'global.json' else HERE
        require(digest((root / name).read_bytes()) == receipt['sources'][name], 'stale E13 source')
    archives = {}
    for consumer in ('PackageConsumer', 'SupervisedWeb'):
        packages = receipt['packagesSha256'][consumer]
        require(packages and packages.keys() == receipt['packagesSha512'][consumer].keys(),
                'incomplete restore inventory')
        for package in ((PURE, ADAPTER) if consumer == 'PackageConsumer' else (PURE,)):
            require(packages.get(package + '/' + receipt['version']) == receipt['archiveSha256'][package],
                    'wrong installed package')
        for key, sha in packages.items():
            filename = key.replace('/', '.') + '.nupkg'
            require(is_hash(sha) and archives.setdefault(filename.lower(), sha) == sha, 'conflicting restore inventory')
    return archives


def check_preparations(consumer, composition, normal, archives):
    """Join the two preparations to the installed assemblies, full worker tree and fixture sources."""
    prepared = normal.value
    staged = composition.value
    for record in (prepared, staged):
        require(is_successful_preparation(record) and record['emptyPackageCache'] is True
                and record['noPackageFeeds'] is True, 'unqualified preparation')
    require(prepared['compositionPreparationSha256'] == composition.sha256
            and prepared['compositionBrowserManifestVerified'] is True
            and prepared['browserManifest'] == staged['browserManifest']
            and staged['browserScriptSha256'] == staged['browserManifest']['supervised-browser.mjs']
            == digest((HERE / 'supervised-browser.mjs').read_bytes()), 'stale composition or browser')
    for name in ('SeedReceipt.cs', 'SupervisedFixtureTransport.cs', 'supervised-web', 'supervised-seed'):
        source = name if name.endswith('.cs') else name + '/Program.cs'
        require(staged['sourceHashes'][name] == digest((HERE / source).read_bytes()), 'stale workload source')
    require(prepared['fixtureContractSha256'] == staged['sourceHashes']['SeedReceipt.cs']
            and prepared['sourceSha256'] == digest((HERE / 'normal-supervised-apphost/Program.cs').read_bytes())
            and prepared['lifecycleProbe']['sourceSha256'] == digest(
                (HERE / 'lifecycle-probe/Program.cs').read_bytes()),
            'stale AppHost or probe')
    for name, sha in staged['packages'].items():
        require(archives.get(name.lower()) == sha, 'composition package differs from clean consumer')
    host = prepared['hostManifest']
    for package, field in ((PURE, 'purePackageSha256'), (ADAPTER, 'adapterPackageSha256')):
        archive = package + '.' + consumer['version'] + '.nupkg'
        require(staged['packages'][archive] == prepared[field] == consumer['archiveSha256'][package]
                and host[package + '.dll'] == consumer['librarySha256'][package], 'candidate package pair mismatch')
    worker = consumer['workerSha256']
    installed = {name.split('/', 1)[1]: sha for name, sha in host.items()
                 if name.startswith(WORKER_OUTPUT_DIRECTORY + '/')}
    require(set(WORKER_ENTRYPOINT_FILES) <= worker.keys() and worker == staged['workerClosure'] == installed
            and worker[PURE_LIBRARY] == host[PURE_LIBRARY]
            and contains_worker_payload(staged['codeManifest'], worker)
            and contains_worker_payload(prepared['payloadManifest'], staged['codeManifest']), 'mixed worker closure')


def freeze(args):
    """Copy reviewed drivers and the exact preparation into a new private external directory."""
    source = source_identity(args.commit)
    consumer = read_json_receipt(args.consumer)
    composition = read_json_receipt(args.composition)
    normal = read_json_receipt(args.preparation)
    archives = check_consumer(consumer.value, args.commit)
    check_preparations(consumer.value, composition, normal, archives)
    root = args.output.resolve()
    require(not root.is_relative_to(HERE.parents[1]), 'external output required')
    root.mkdir(mode=0o700, parents=True, exist_ok=False)
    drivers = root / 'drivers'
    drivers.mkdir()
    for name in DRIVERS:
        publish_bytes_exclusive(drivers / name, (HERE / name).read_bytes())
    contents = args.preparation.read_bytes()
    require(digest(contents) == normal.sha256 and source_identity(args.commit) == source, 'changed during freeze')
    publish_bytes_exclusive(root / 'preparation.json', contents)
    value = dict(schema=1, source=source, consumerSha256=consumer.sha256, compositionSha256=composition.sha256,
                 preparationSha256=normal.sha256, drivers=prepared_file_manifest(drivers),
                 version=consumer.value['version'], packages=consumer.value['archiveSha256'],
                 images={'keycloak': keycloak_fixture_image(tagged=False), 'worker': FIXTURE_SDK_IMAGE})
    write(root / 'candidate.json', value)
    print(read_json_receipt(root / 'candidate.json').sha256)


def arguments(group):
    """Only predeclared groups can reach the copied replay. Baseline has no mode flag."""
    require(group in MATRIX, 'unknown group')
    if group == 'baseline':
        return []
    return ['--acceptance' if group in GROUPS else '--post-seed', group]


def verify_bundle(root, pin):
    """Revalidate the independently retained manifest pin before launch and after exit."""
    candidate = read_json_receipt(root / 'candidate.json')
    require(candidate.sha256 == pin, 'wrong candidate')
    verify_prepared_closure(root / 'drivers', candidate.value['drivers'])
    require(read_json_receipt(root / 'preparation.json').sha256 == candidate.value['preparationSha256'],
            'wrong preparation')
    return candidate.value


def inspect_images(endpoint, images):
    """Observe preloaded stock images on the same Docker socket as the replay. Never pull."""
    from replay_environment import parse_single_inspect

    observed = {}
    for role, reference in images.items():
        raw = subprocess.check_output(['docker', '--host', endpoint, 'image', 'inspect', reference],
                                      stderr=subprocess.DEVNULL, timeout=8)
        item = parse_single_inspect(raw)
        require(item['Os'] == 'linux' and item['Architecture'] == 'arm64'
                and re.fullmatch('sha256:[0-9a-f]{64}', item['Id']), 'unsupported local image')
        observed[role] = item['Id']
    return observed


def collect_case(group, folder, case, images, evidence):
    """Match the launched image IDs and the exact browser and observer files seen by the driver."""
    name = case['scenario']
    scenario = name.rsplit('-', 1)[0]
    browser_expected = scenario in BROWSER_CASES
    require(re.fullmatch('[a-z0-9-]+-[0-9]+', name) and ('browserHarness' in case) == browser_expected,
            'wrong browser inventory')
    if browser_expected or group in CONTROLS:
        require(is_hash(case['seedReceiptSha256']) and (case['preclean'] or scenario == 'uncertain-stop'),
                'missing seed or stop evidence')
    if case['preclean'] is not None:
        preclean = case['preclean']
        require(preclean['leaseHeld'] is True and preclean['activeHeld'] is True, 'missing ownership proof')
        stopped = preclean['stopped']
        for role, expected in images.items():
            ids = [entry.get('imageId') for entry in stopped if entry['role'] == role]
            # The guard rejects the exposed input during staging, before the server and worker are created.
            require(ids == ([] if scenario == 'public-secret' else [expected]), 'unexpected stopped image')
    if 'browserHarness' in case:
        path = name + '-browser/receipt.json'
        browser = read_json_receipt(folder / path)
        required = {'authorize-client-callback-code-pkce-s256', 'real-code-exchange-authenticates-expected-subject',
                    'exact-code-callback-observed-with-state', 'exact-signed-out-callback-observed',
                    'logout-clears-authenticated-state', 'post-logout-keycloak-form-requires-login'}
        assertions = browser.value['assertions']
        require(case['browserHarness']['receiptSha256'] == browser.sha256
                and browser.value['status'] == 'passed' and browser.value['resourcesClosed'] is True
                and browser.value['engine'] == 'Chromium' and required <= {item['name'] for item in assertions}
                and all(item['passed'] is True for item in assertions),
                'missing browser proof')
        evidence[path] = browser.sha256
    if 'seedReceiptSha256' in case and group != 'baseline':
        path = (scenario + '-' if group in GROUPS else '') + 'managed-readback.json'
        managed = read_json_receipt(folder / path)
        require(managed.sha256 == case['managedSha256']
                and managed.value['seedReceiptSha256'] == case['seedReceiptSha256'], 'wrong seed receipt')
        evidence[path] = managed.sha256


def collect(group, folder, candidate, images):
    """Hash sidecar evidence and match observed containers to the same immutable local images."""
    snapshot = read_json_receipt(folder / 'receipt.json')
    result = snapshot.value
    require(is_successful_preparation(result) and result['preparationSha256'] == candidate['preparationSha256']
            and result.get('fixture') == (group if group in GROUPS else None)
            and result['assertions'] and all(item['passed'] is True for item in result['assertions']),
            'unsuccessful or unrelated replay')
    evidence = {'receipt.json': snapshot.sha256}
    require(tuple(case['scenario'].rsplit('-', 1)[0] for case in result['cases']) == CASES[group],
            'incomplete replay matrix')
    for case in result['cases']:
        collect_case(group, folder, case, images, evidence)
    if group == 'legacy-uid1000':
        evidence['legacy-bootstrap.json'] = read_json_receipt(folder / 'legacy-bootstrap.json').sha256
    if group == 'tunnel':
        evidence['theme-container.json'] = read_json_receipt(folder / 'theme-container.json').sha256
    return evidence


def run_group(args):
    """Execute exactly one group. Keep failed attempts and never infer cleanup authorization."""
    from replay_environment import docker_endpoint

    root = HERE.parent
    candidate = verify_bundle(root, args.pin)
    endpoint = docker_endpoint(args.docker_endpoint)
    folder = root / args.group
    folder.mkdir(mode=0o700, exist_ok=False)
    command = [sys.executable, '-B', 'run-normal-supervised.py', '--preparation', str(root / 'preparation.json'),
               '--docker-endpoint', endpoint, '--evidence', str(folder / 'run'), *arguments(args.group)]
    record = dict(schema=1, passed=False, group=args.group, candidateSha256=args.pin, command=command,
                  startedUtc=datetime.now(timezone.utc).isoformat())
    try:
        record['images'] = inspect_images(endpoint, candidate['images'])
        record['exit'] = subprocess.run(command, cwd=HERE, stdin=subprocess.DEVNULL).returncode
        require(record['exit'] == 0, 'group failed')
        verify_bundle(root, args.pin)
        record['receipts'] = collect(args.group, folder / 'run', candidate, record['images'])
        record['passed'] = True
    finally:
        record['endedUtc'] = datetime.now(timezone.utc).isoformat()
        write(folder / 'attempt.json', record)


def inventory(args):
    """Require every group and control on one candidate, image pair and Docker daemon."""
    root = HERE.parent
    candidate = verify_bundle(root, args.pin)
    attempts = {}
    cleanups = {}
    environments = set()
    for group in MATRIX:
        folder = root / group
        snapshot = read_json_receipt(folder / 'attempt.json')
        attempt = snapshot.value
        require(is_successful_preparation(attempt) and attempt['group'] == group
                and attempt['candidateSha256'] == args.pin and type(attempt['exit']) is int and attempt['exit'] == 0
                and attempt['images'].keys() == candidate['images'].keys()
                and collect(group, folder / 'run', candidate, attempt['images']) == attempt['receipts'],
                'missing or stale group')
        daemon = read_json_receipt(folder / 'run/receipt.json').value['daemon']
        require(isinstance(daemon, str) and daemon.strip(), 'missing runtime identity')
        cleanup = read_json_receipt(folder / 'cleanup/receipt.json')
        proof = cleanup.value
        require(is_successful_preparation(proof) and proof['kind'] == 'stopped-normal-fixture-cleanup'
                and proof['originalReceiptSha256'] == attempt['receipts']['receipt.json']
                and proof['activeMarkerRetained'] is False and proof['retainedMarkerUnchanged'] is True
                and proof['workloadsStarted'] is False and proof['workloadsStopped'] is False,
                'missing stopped cleanup proof')
        cleanups[group] = cleanup.sha256
        environments.add((daemon, *sorted(attempt['images'].items())))
        attempts[group] = snapshot.sha256
    require(len(environments) == 1, 'mixed runtime identities')
    write(root / 'inventory.json', dict(schema=1, scope='stock-only', candidateSha256=args.pin,
                                        attempts=attempts, cleanups=cleanups))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(required=True)
    prepare = commands.add_parser('freeze')
    prepare.add_argument('--commit', required=True)
    for name in ('consumer', 'composition', 'preparation', 'output'):
        prepare.add_argument('--' + name, type=Path, required=True)
    prepare.set_defaults(action=freeze)
    for name, action in (('run', run_group), ('inventory', inventory)):
        command = commands.add_parser(name)
        command.add_argument('--pin', required=True)
        command.set_defaults(action=action)
    run = commands.choices['run']
    run.add_argument('--group', required=True, choices=MATRIX)
    run.add_argument('--docker-endpoint')
    args = parser.parse_args()
    os.umask(0o077)
    try:
        args.action(args)
    except Exception as error:
        print(f'Candidate check failed ({type(error).__name__}). Inspect private inputs and retained receipts.',
              file=sys.stderr)
        return 1
    return 0


if __name__ == '__main__':
    sys.exit(main())
