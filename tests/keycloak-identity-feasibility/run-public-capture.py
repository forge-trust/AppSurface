#!/usr/bin/env python3
"""Prove the public CaptureAsync boundary using an extracted payload and offline frozen inputs."""
import argparse
import base64
import fcntl
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import uuid
import zipfile

from replay_environment import (STOP_BOUND_SECONDS, commit_active_marker_clear, docker_endpoint,
                                is_full_container_id, is_stopped_container_state, is_stopped_process_census,
                                parse_owned_container_inspect, prepared_file_manifest, publish_active_marker,
                                require_active_marker, stop_deadline_expired, stop_time_remaining,
                                verify_empty_cache, verify_offline_restore_assets, verify_prepared_closure,
                                write_offline_nuget_config)
from replay_environment import FIXTURE_SDK_IMAGE as SDK
from worker_payload import (PURE_LIBRARY, WORKER_DEPS_FILE, WORKER_PREFIX, WORKER_RUNTIME_CONFIG,
                            read_worker_payload_entries, worker_payload_manifest, write_worker_payload)

PURE_ASSEMBLY = Path(PURE_LIBRARY).stem
PROBE = 'Issue888.PublicCaptureConsumer'
PROBE_SOURCE = 'tests/keycloak-identity-feasibility/public-capture/PublicCaptureProbe.cs'
NUGET_MOUNT = '/nuget'


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def stage_worker_payload(package_copy, target, check):
    """Stage the canonical worker closure from the private candidate archive."""
    with zipfile.ZipFile(package_copy) as archive:
        check('safe-package-paths', all(not Path(name).is_absolute() and '..' not in Path(name).parts
                                        for name in archive.namelist()))
        payload = read_worker_payload_entries(archive)
    write_worker_payload(target, payload)
    manifest = worker_payload_manifest(payload)
    verify_prepared_closure(target, manifest)
    return manifest


def stage_frozen_fixtures(source, destination):
    shutil.copytree(source, destination, ignore=shutil.ignore_patterns('blobs-base64'))
    for variant in ('valid', 'invalid-signature', 'invalid-zstd'):
        decoded = destination / variant / 'blobs'
        decoded.mkdir()
        for entry in sorted((source / variant / 'blobs-base64').iterdir()):
            if entry.is_symlink() or not entry.is_file() or entry.suffix != '.b64':
                raise ValueError('Unexpected frozen fixture entry')
            data = base64.b64decode(entry.read_bytes().strip(), validate=True)
            if hashlib.sha256(data).hexdigest() != entry.stem:
                raise ValueError('Frozen fixture digest mismatch')
            with (decoded / entry.stem).open('xb') as output:
                output.write(data)


def verify_successful_capture(outcome, work, fixture, scenario, check):
    """Require the pinned recipe identity, worker closure, and committed capture from a success."""
    check('public-captured', outcome['status'] == 'captured'
          and outcome['platform'] == 'linux/amd64' and outcome['mode'] == 'Security')
    expected_identity = json.loads((fixture / 'expectation.json').read_text())
    check('canonical-identities', outcome['recipeDigest'] == expected_identity['recipeDigest']
          and outcome['policyDigest'] == expected_identity['policyDigest'])
    names = [assembly['name'] for assembly in outcome['assemblies']]
    check('dependencies-loaded', all(name in names for name in (PURE_ASSEMBLY, 'BouncyCastle.Cryptography', 'ZstdSharp')))
    check('snapshot-after-dispose', outcome['snapshotRetainedAfterDispose']
          and (work / 'snapshot' / 'snapshot.json').exists())
    if scenario == 'valid':
        check('independent-copy', outcome['independentCopy'])
    if scenario == 'repeat':
        check('path-independent-repeat', outcome['planDigest'] == outcome['repeatedDigest'])


def verify_rejected_capture(outcome, expected_code, scenario, check):
    """Require the typed rejection and preserve only a pre-existing destination."""
    check('typed-rejection', outcome['status'] == 'rejected' and outcome['code'] == expected_code
          and outcome['phase'] == 'Capture' and outcome['effect'] == 'None')
    check('no-committed-snapshot', not outcome['committedSnapshot']
          and outcome['snapshotExists'] is (scenario == 'existing-destination'))


def verify_capture_events(outcome, fixture, variant, scenario, *, succeeded, check):
    """Verify the public start and terminal events and the retained failure observations."""
    if scenario == 'signal-cancel':
        check('received-SIGTERM', outcome['signalReceived'] is True)
    stage_events = outcome['events']
    starts = [event for event in stage_events if event['outcome'] == 'Started']
    terminals = [event for event in stage_events if event['outcome'] != 'Started']
    check('public-terminal-events', len(starts) == len(terminals) == (2 if scenario == 'repeat' else 1)
          and all(event['phase'] == 'Capture' for event in stage_events)
          and all(event['outcome'] == ('Succeeded' if succeeded else 'Rejected') for event in terminals))
    check('event-correlations', sorted(event['correlation'] for event in starts)
          == sorted(event['correlation'] for event in terminals))
    if variant in ['invalid-signature', 'invalid-zstd']:
        bindings = json.loads((fixture / 'bindings.json').read_text())
        check('copied-inputs-before-rejection', terminals[0]['materialCount'] == outcome.get('materialCount', len(bindings)))
        names = [assembly['name'] for assembly in outcome['assemblies']]
        check('deep-dependencies-loaded', 'BouncyCastle.Cryptography' in names
              and (variant != 'invalid-zstd' or 'ZstdSharp' in names))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--package', type=Path, required=True)
    parser.add_argument('--evidence-root', type=Path, required=True)
    parser.add_argument('--phase', choices=['pilot', 'all'], default='all')
    parser.add_argument('--docker-endpoint', help='Qualified local Docker Unix endpoint')
    args = parser.parse_args()
    endpoint = docker_endpoint(args.docker_endpoint)
    os.umask(0o077)
    repository = Path(__file__).resolve().parents[2]
    host_caches = {Path.home() / '.nuget'}
    if configured_cache := os.environ.get('NUGET_PACKAGES'):
        host_caches.add(Path(configured_cache).expanduser())
    host_cache_paths = {(str(cache) + '/').encode() for cache in host_caches}
    host_cache_paths.update((str(cache.resolve()) + '/').encode() for cache in host_caches)
    args.evidence_root.mkdir(parents=True, exist_ok=True)
    evidence = Path(tempfile.mkdtemp(prefix='public-capture-', dir=args.evidence_root)).resolve()
    isolated = Path(tempfile.mkdtemp(prefix='issue888-public-capture-', dir='/private/tmp')).resolve()
    owner = (evidence / 'owner.lock').open('x+b')
    fcntl.flock(owner, fcntl.LOCK_EX | fcntl.LOCK_NB)
    active = evidence / 'active.json'
    marker_bytes = None
    docker = ['docker', '--host', endpoint]
    containers, checks, cases = [], [], []
    run_id = uuid.uuid4().hex
    fault, cleaned, shutdown = None, False, None
    daemon, package_hash, manifest = None, None, {}
    sources = ['tests/keycloak-identity-feasibility/run-public-capture.py',
               'tests/keycloak-identity-feasibility/replay_environment.py',
               'tests/keycloak-identity-feasibility/worker_payload.py']
    source_hashes = {path: digest(repository / path) for path in sources}
    probe_source = (repository / PROBE_SOURCE).read_bytes()
    source_hashes[PROBE_SOURCE] = hashlib.sha256(probe_source).hexdigest()
    fixture_source = repository / 'tests/keycloak-identity-feasibility/public-capture/fixtures'
    fixture_hashes, fixture_storage_hashes = {}, {}
    nuget = isolated / 'empty-nuget'
    nuget.mkdir()

    def check(name, value):
        checks.append({'name': name, 'passed': bool(value)})
        if not value:
            raise AssertionError(name)

    def run_command(arguments, timeout):
        return subprocess.run(arguments, capture_output=True, text=True, timeout=timeout, stdin=subprocess.DEVNULL)

    def command(arguments, timeout=15):
        result = run_command(arguments, timeout)
        if result.returncode:
            raise RuntimeError('tool exit ' + str(result.returncode) + ': ' + str(arguments[:3]))
        return result.stdout.strip()

    def inspect_owned(record, identifier, *, timeout=15):
        """Bind the inspected state to the expected full ID, owner label, and name."""
        if not is_full_container_id(identifier):
            raise ValueError(record['role'] + ': fixture inspect requires a full container ID')
        output = command(docker + ['inspect', identifier], timeout)
        item = parse_owned_container_inspect(output, container_id=identifier, owner_id=run_id)
        if item.get('Name') != '/' + record['name']:
            raise ValueError(record['role'] + ': container name changed')
        return item

    def marker_record():
        return {'schema': 1, 'runId': run_id, 'daemon': daemon, 'containers': containers}

    def marker():
        """Publish the run's marker and retain the exact bytes for the next transition."""
        nonlocal marker_bytes
        marker_bytes = publish_active_marker(active, marker_record(), previous_bytes=marker_bytes)

    def create(role, arguments, mounts, env=None):
        record = {'role': role, 'name': 'appsurface-issue888-public-' + run_id + '-' + role, 'id': None}
        containers.append(record)
        marker()
        variables = {'HOME': '/tmp/home', 'DOTNET_CLI_HOME': '/tmp/cli', 'NUGET_PACKAGES': NUGET_MOUNT,
                     'DOTNET_NOLOGO': '1', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE': '1',
                     'DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE': 'true', 'DOTNET_MULTILEVEL_LOOKUP': '0',
                     'DOTNET_SHARED_STORE': '/no-shared-store'}
        variables.update(env or {})
        arguments_create = docker + ['create', '--name', record['name'], '--init', '--read-only',
                                    '--cap-drop', 'ALL', '--security-opt', 'no-new-privileges', '--ulimit', 'core=0',
                                    '--user', str(os.getuid()) + ':' + str(os.getgid()), '--network', 'none',
                                    '--label', 'appsurface.feasibility=issue888-public-capture',
                                    '--label', 'appsurface.run=' + run_id,
                                    '--tmpfs', '/tmp:rw,nosuid,mode=1777,size=256m']
        all_mounts = [(nuget, NUGET_MOUNT, False), *mounts]
        for source, destination, writable in all_mounts:
            source = source.resolve()
            check(role + ':mount-owned-outside-checkout', source.is_relative_to(isolated) and not source.is_relative_to(repository))
            arguments_create += ['--mount', 'type=bind,source=' + str(source) + ',target=' + destination + ('' if writable else ',readonly')]
        for name, value in variables.items():
            arguments_create += ['--env', name + '=' + value]
        launch = ['-c', 'mkdir -p "$HOME" "$DOTNET_CLI_HOME"; exec dotnet "$@"', 'public-capture', *arguments]
        record['id'] = command(arguments_create + ['--entrypoint', '/bin/sh', SDK, *launch])
        marker()
        inspected = inspect_owned(record, record['id'])
        check(role + ':exact-owner', True)
        check(role + ':no-volumes', not inspected['Config'].get('Volumes') and not any(m['Type'] == 'volume' for m in inspected['Mounts']))
        check(role + ':isolation', inspected['HostConfig']['ReadonlyRootfs'] and inspected['HostConfig']['Init']
              and inspected['HostConfig']['NetworkMode'] == 'none' and inspected['HostConfig']['RestartPolicy']['Name'] == 'no')
        check(role + ':mount-inventory', all(Path(m['Source']).is_relative_to(isolated) for m in inspected['Mounts'] if m['Type'] == 'bind'))
        (evidence / (role + '-container.json')).write_text(json.dumps({
            'id': record['id'], 'name': record['name'], 'mounts': inspected['Mounts'],
            'network': inspected['HostConfig']['NetworkMode'], 'init': inspected['HostConfig']['Init'],
            'readOnlyRoot': inspected['HostConfig']['ReadonlyRootfs'], 'environment': inspected['Config']['Env']}, indent=2) + '\n')
        started = time.monotonic()
        command(docker + ['start', record['id']])
        return {**record, 'started': started}

    def wait(record, expected, limit=25):
        started, code = record['started'], None
        while time.monotonic() - started < limit:
            remaining = limit - (time.monotonic() - started)
            state = inspect_owned(record, record['id'], timeout=max(.01, remaining))['State']
            if not state['Running']:
                code = state['ExitCode']
                break
            time.sleep(.08)
        logged = subprocess.run(docker + ['logs', record['id']], capture_output=True, text=True, timeout=3)
        check(record['role'] + ':logs', logged.returncode == 0)
        logs = logged.stdout + logged.stderr
        (evidence / (record['role'] + '.log')).write_text(logs)
        check(record['role'] + ':terminal-under-bound',
              code is not None and not stop_deadline_expired(started + STOP_BOUND_SECONDS))
        check(record['role'] + ':exit', code == expected if expected is not None else code != 0)
        cases.append({'case': record['role'], 'exit': code, 'elapsedSeconds': round(time.monotonic() - started, 6)})
        print(json.dumps(cases[-1]), flush=True)
        return logs

    def capture(role, scenario, variant='valid', removed=None, expected=20, code=None):
        work = isolated / ('case-' + role)
        work.mkdir()
        payload = isolated / ('payload-' + role)
        shutil.copytree(tool, payload)
        probe = build / 'out' / (PROBE + '.dll')
        check(role + ':probe-path-unoccupied', not (payload / probe.name).exists())
        shutil.copyfile(probe, payload / probe.name)
        expected_manifest = dict(manifest)
        expected_manifest[probe.name] = digest(probe)
        if removed:
            removed_file = removed + '.dll'
            (payload / removed_file).unlink()
            del expected_manifest[removed_file]
        check(role + ':only-expected-payload-change', prepared_file_manifest(payload) == expected_manifest)
        check(role + ':fresh-output', not (work / 'result.json').exists())
        entry = ['exec', '--runtimeconfig', '/proof/payload/' + WORKER_RUNTIME_CONFIG,
                 '--depsfile', '/proof/payload/' + WORKER_DEPS_FILE, '/proof/payload/' + PROBE + '.dll',
                 '/proof/fixture', '/proof/work', scenario]
        record = create(role, entry, [(payload, '/proof/payload', False),
                                     (fixtures / variant, '/proof/fixture', False), (work, '/proof/work', True)],
                        {'DOTNET_HOST_TRACE': '1', 'DOTNET_HOST_TRACEFILE': '/proof/work/host.trace', 'DOTNET_HOST_TRACE_VERBOSITY': '4'})
        if scenario == 'signal-cancel':
            deadline = time.monotonic() + 10
            while not (work / 'capture-started').exists():
                if time.monotonic() > deadline:
                    raise TimeoutError('capture observer barrier')
                time.sleep(.08)
            check(role + ':marker-before-signal', active.exists())
            command(docker + ['kill', '--signal', 'TERM', record['id']])
        logs = wait(record, expected)
        if removed == PURE_ASSEMBLY:
            if (work / 'result.json').exists():
                missing = json.loads((work / 'result.json').read_text())
                check(role + ':missing-pure-cause', missing['status'] == 'probe-error'
                      and missing['type'] == 'FileNotFoundException' and missing['missingDependency'] == PURE_ASSEMBLY)
                shutil.copyfile(work / 'result.json', evidence / (role + '-result.json'))
            else:
                check(role + ':missing-pure-cause', 'FileNotFoundException' in logs and PURE_ASSEMBLY + ', Version=' in logs)
            return
        trace = (work / 'host.trace').read_bytes()
        check(role + ':trace-no-checkout', str(repository).encode() not in trace
              and not any(cache in trace for cache in host_cache_paths))
        shutil.copyfile(work / 'host.trace', evidence / (role + '.trace'))
        outcome = json.loads((work / 'result.json').read_text())
        (evidence / (role + '-result.json')).write_text(json.dumps(outcome, indent=2) + '\n')
        references = outcome['directReferences']
        check(role + ':ordinary-reference-boundary', PURE_ASSEMBLY in references and not any(name in references for name in ['BouncyCastle.Cryptography', 'ZstdSharp'])
              and not any('Aspire' in name for name in references))
        for assembly in outcome['assemblies']:
            check(role + ':assembly-origin:' + assembly['name'], assembly['location'].startswith(('/proof/payload/', '/usr/share/dotnet/shared/')))

        def check_result(name, passed):
            check(role + ':' + name, passed)

        fixture = fixtures / variant
        if expected == 0:
            verify_successful_capture(outcome, work, fixture, scenario, check_result)
        else:
            verify_rejected_capture(outcome, code, scenario, check_result)
        verify_capture_events(outcome, fixture, variant, scenario, succeeded=expected == 0, check=check_result)
        check(role + ':staging-removed', not list(work.glob('.capture-*')) and not list(work.glob('.capture-inputs-*')))


    try:
        daemon = command(docker + ['info', '--format', '{{.ID}}'])
        marker()
        check('isolated-root', not isolated.is_relative_to(repository))
        check('empty-cache-before', not list(nuget.iterdir()))
        package_copy = isolated / 'input.nupkg'
        shutil.copyfile(args.package.resolve(), package_copy)
        package_hash = digest(package_copy)
        tool = isolated / 'package' / WORKER_PREFIX
        manifest = stage_worker_payload(package_copy, tool, check)
        required_payload = (PURE_LIBRARY, 'BouncyCastle.Cryptography.dll', 'ZstdSharp.dll',
                            WORKER_DEPS_FILE, WORKER_RUNTIME_CONFIG)
        check('required-payload', all(name in manifest for name in required_payload))
        (evidence / 'payload-manifest.json').write_text(json.dumps(manifest, indent=2) + '\n')
        fixtures = isolated / 'fixtures'
        frozen_files = list(fixture_source.rglob('*'))
        check('frozen-fixtures-present', bool(frozen_files) and not any(path.is_symlink() for path in frozen_files))
        fixture_storage_hashes = {path.relative_to(fixture_source).as_posix(): digest(path)
                                  for path in frozen_files if path.is_file()}
        stage_frozen_fixtures(fixture_source, fixtures)
        fixture_hashes = {path.relative_to(fixtures).as_posix(): digest(path)
                          for path in fixtures.rglob('*') if path.is_file()}
        for variant in ['valid', 'invalid-signature', 'invalid-zstd']:
            fixture = fixtures / variant
            recipe = json.loads((fixture / 'recipe.json').read_text())
            policy = json.loads((fixture / 'policy.json').read_text())
            expectation = json.loads((fixture / 'expectation.json').read_text())
            bindings = json.loads((fixture / 'bindings.json').read_text())
            check(variant + ':frozen-canonical-identities', digest(fixture / 'recipe.json') == expectation['recipeDigest'] and digest(fixture / 'policy.json') == expectation['policyDigest'])
            materials = {item['id']: item for item in recipe['materialReferences']}
            for binding in bindings:
                bound = fixture / binding['file']
                material = materials[binding['id']]
                check(variant + ':coherent-material:' + binding['id'], bound.resolve().is_relative_to(fixture.resolve())
                      and digest(bound) == binding['sha256'] == material['sha256'] == policy['materialSha256ByIdentity'][binding['id']]
                      and bound.stat().st_size == binding['maxBytes'] == material['maxBytes'])
            check(variant + ':expected-fixture-size', len(bindings) == expectation['materialCount'] == 12 and len(set(item['file'] for item in bindings)) == 8)
        source = isolated / 'probe-source'
        source.mkdir()
        (source / 'Program.cs').write_bytes(probe_source)
        nuget_config = write_offline_nuget_config(source)
        (source / 'Probe.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
            f'<OutputType>Exe</OutputType><AssemblyName>{PROBE}</AssemblyName>'
            '<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>'
            '<EnableDefaultCompileItems>false</EnableDefaultCompileItems><OutputPath>/proof/build/out/</OutputPath>'
            '<AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath></PropertyGroup>'
            '<ItemGroup><Compile Include="/proof/source/Program.cs"/>'
            f'<Reference Include="{PURE_ASSEMBLY}"><HintPath>/proof/payload/{PURE_LIBRARY}</HintPath>'
            '<Private>false</Private></Reference></ItemGroup></Project>'
        )
        build = isolated / 'build'
        build.mkdir()
        mounts = [(source, '/proof/source', False), (tool, '/proof/payload', False), (build, '/proof/build', True)]
        props = ['-p:BaseIntermediateOutputPath=/proof/build/obj/', '-p:MSBuildProjectExtensionsPath=/proof/build/obj/']
        facts = wait(create('runtime-facts', ['--info'], []), 0)
        (evidence / 'runtime-facts.txt').write_text(facts)
        wait(create('restore', ['restore', '/proof/source/Probe.csproj',
                                '--configfile', f'/proof/source/{nuget_config.name}', *props], mounts), 0)
        verify_offline_restore_assets(build / 'obj/project.assets.json', package_folder=NUGET_MOUNT)
        verify_empty_cache(nuget)
        check('offline-restore-assets-verified', True)
        wait(create('build', ['build', '/proof/source/Probe.csproj', '--no-restore', '-c', 'Release', '-warnaserror', *props], mounts), 0)
        capture('valid', 'valid', expected=0)
        capture('repeat', 'repeat', expected=0)
        if args.phase == 'all':
            for name in ['invalid-signature', 'invalid-zstd']:
                capture(name, 'fixture-rejection', variant=name, code='DigestMismatch' if name == 'invalid-signature' else 'Unexpected')
            for name in ['outer-tamper', 'wrong-review', 'policy-denied', 'existing-destination']:
                capture(name, name, code='DigestMismatch')
            capture('pre-cancel', 'pre-cancel', code='Cancelled')
            capture('signal-cancel', 'signal-cancel', code='Cancelled')
            for name in ['BouncyCastle.Cryptography', 'ZstdSharp']:
                capture('missing-' + name.split('.')[0], 'fixture-rejection', removed=name, code='CaptureInvalid')
            capture('missing-pure', 'fixture-rejection', removed=PURE_ASSEMBLY, expected=None)
        check('empty-cache-after', not list(nuget.iterdir()))
        check('package-unchanged', digest(package_copy) == package_hash)
        check('fixtures-unchanged', all(digest(fixtures / path) == value for path, value in fixture_hashes.items()))
        check('fixture-storage-unchanged', all(digest(fixture_source / path) == value
                                               for path, value in fixture_storage_hashes.items()))
    except Exception as error:
        fault = type(error).__name__ + ': ' + str(error)[:180]
        print(json.dumps({'failure': fault}), flush=True)
    finally:
        started = time.monotonic()
        deadline = started + STOP_BOUND_SECONDS
        try:
            def remaining():
                return stop_time_remaining(deadline, message='30-second stop deadline')
            if daemon is not None:
                check('cleanup-daemon', command(docker + ['info', '--format', '{{.ID}}'], remaining()) == daemon)
                for record in reversed(containers):
                    identifier = record['id'] or command(docker + ['ps', '-aq', '--no-trunc', '--filter', 'name=^/' + record['name'] + '$'], remaining())
                    if not identifier:
                        continue
                    inspected = inspect_owned(record, identifier, timeout=remaining())
                    check(record['role'] + ':cleanup-owner', True)
                    if record['id'] is None:
                        record['id'] = identifier
                        marker()
                    if inspected['State']['Running']:
                        command(docker + ['stop', '--time', '3', identifier], remaining())
                    state = inspect_owned(record, identifier, timeout=remaining())['State']
                    check(record['role'] + ':stopped-before-clean', is_stopped_container_state(state))
                    census = run_command(docker + ['top', identifier], remaining())
                    check(record['role'] + ':stopped-process-census', is_stopped_process_census(census))
                observer = """
import fcntl
from pathlib import Path
import sys

if not Path(sys.argv[2]).is_file():
    sys.exit(98)
with open(sys.argv[1], "r+b") as lock:
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
    except BlockingIOError:
        print("held-and-active")
    else:
        sys.exit(99)
"""
                check('independent-preclean-lease-and-marker', command(['python3', '-c', observer, str(evidence / 'owner.lock'), str(active)], remaining()) == 'held-and-active')
                observed = time.monotonic()
                shutdown = round(observed - started, 6)
                check('stop-under-30-seconds', not stop_deadline_expired(deadline, now=observed))
                if marker_bytes is None:
                    raise RuntimeError('active record was not published')
                expected_marker = marker_record()
                for record in reversed(containers):
                    if record['id']:
                        require_active_marker(active, expected_marker, expected_bytes=marker_bytes)
                        command(docker + ['rm', record['id']])
                require_active_marker(active, expected_marker, expected_bytes=marker_bytes)
            else:
                check('no-workloads-before-daemon', not containers and not active.exists())
            shutil.rmtree(isolated)
            if daemon is not None:
                # The deadline above bounds the stopped observation before cleanup.
                commit_active_marker_clear(active, expected_marker, deadline=None, expected_bytes=marker_bytes)
            cleaned = True
        except Exception as error:
            fault = (fault or '') + ' cleanup:' + type(error).__name__ + ': ' + str(error)[:120]
        owner.close()
    receipt = {'schema': 1, 'status': 'subset-passed' if fault is None and cleaned else 'failed', 'phase': args.phase,
               'packageSha256': package_hash, 'sdkImage': SDK, 'sourceHashes': source_hashes, 'fixtureHashes': fixture_hashes, 'fixtureStorageHashes': fixture_storage_hashes,
               'payloadFiles': len(manifest), 'daemon': daemon, 'dockerEndpoint': endpoint,
               'cases': cases, 'assertions': checks, 'failure': fault,
               'shutdownSeconds': shutdown, 'cleaned': cleaned, 'privateRootRemoved': not isolated.exists(),
               'retainedLockFile': (evidence / 'owner.lock').exists(), 'isolatedRoot': str(isolated),
               'noClaim': ['Approach B generic realm reconciliation', 'materialization/image build or inspection',
                           'published packages/downstream adoption', 'other platforms/runtime hosts',
                           'full ownership/custody/recovery or worker timeout/retry gates']}
    (evidence / 'receipt.json').write_text(json.dumps(receipt, indent=2) + '\n')
    print(json.dumps({'receipt': str(evidence / 'receipt.json'), 'status': receipt['status'], 'assertions': len(checks)}), flush=True)
    if receipt['status'] != 'subset-passed':
        raise SystemExit(1)


if __name__ == '__main__':
    main()
