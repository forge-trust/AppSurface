#!/usr/bin/env python3
"""Remove only exact stopped normal-adapter proof fixtures; preserve every retained active marker."""
import argparse
import fcntl
from itertools import chain
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import time

from replay_environment import (NORMAL_REPLAY_RUN_PREFIX, NORMAL_REPLAY_VOLUME_PREFIX, CleanupProgress,
                                STOP_BOUND_SECONDS,
                                classify_run_bind_source, cleanup_failure_marker_fields, docker_endpoint,
                                is_full_container_id, is_stopped_container_state,
                                parse_owned_container_inspect, parse_single_inspect, publish_bytes_exclusive,
                                qualified_volume_mountpoint, read_json_receipt,
                                stop_deadline_expired, stop_time_remaining, supervised_lease_directory)

FIXTURE_ROOT_PARENT = Path('/private/tmp')
VOLUME_METADATA_FIELDS = ('Name', 'CreatedAt', 'Mountpoint')

def resolve_run_directory(root, owner, value):
    data=Path(value)
    resolved=data.resolve()
    if len(owner)!=32 or data.name!=owner or data.is_symlink() or not resolved.is_relative_to(root.resolve()):
        raise ValueError('owner record changed')
    return resolved


def recorded_volume_identity(receipt, marker):
    """Resolve a consistent identity from the retained marker and stopped case observations."""
    expected = marker.get('Volume') if marker is not None else None
    for case in chain(receipt.get('cases', ()), receipt.get('driverFailureShutdown', ())):
        observation = case.get('preclean')
        if observation is None or observation.get('volumeIdentity') is None:
            continue
        if observation.get('leaseHeld') is not True or observation.get('activeHeld') is not True:
            raise ValueError('unqualified stopped volume observation')
        identity = observation['volumeIdentity']
        if expected is not None and identity != expected:
            raise ValueError('conflicting recorded volume identities')
        expected = identity

    return expected


def verify_live_volume(command, volume, expected, legacy):
    """Check the current volume against the recorded identity before authorizing removal."""
    if volume not in command('volume', 'ls', '--format', '{{.Name}}').splitlines():
        return False
    observed = parse_single_inspect(command('volume', 'inspect', volume))
    if (observed['Name'] != volume or observed['Driver'] != 'local' or observed['Scope'] != 'local'
            or observed.get('Options') not in [None, {}]):
        raise ValueError('volume profile changed')
    if legacy and (observed['CreatedAt'] != legacy['createdAt']
                   or (observed.get('Labels') or {}).get('appsurface.issue888.legacy') != legacy['label']):
        raise ValueError('legacy fixture volume identity changed')
    if expected is None and not legacy:
        raise ValueError('fixture volume identity was not recorded')
    if expected is not None and any(observed.get(field) != expected[field] for field in VOLUME_METADATA_FIELDS):
        raise ValueError('volume metadata changed')
    return True


def inspect_stopped_containers(command, records, volume, volume_mountpoint, require_volume_bind):
    """Return a complete stopped inventory before the caller can remove any containers."""
    observations = []
    for owner, data in records:
        container_ids = command('ps', '-aq', '--no-trunc', '--filter', f'label=appsurface.run={owner}').split()
        for container_id in container_ids:
            if not is_full_container_id(container_id):
                raise ValueError('fixture cleanup requires a full container ID')
            details = parse_owned_container_inspect(command('inspect', container_id),
                                                   container_id=container_id, owner_id=owner)
            name = details.get('Name')
            if not isinstance(name, str) or not name.startswith(f'/appsurface-owned-{owner}-'):
                raise ValueError('container identity changed')
            state = details['State']
            if not is_stopped_container_state(state):
                raise ValueError('container is not definitely stopped')
            profile = details['HostConfig']
            if profile['Privileged'] or profile['RestartPolicy']['Name'] != 'no':
                raise ValueError('container profile changed')
            for mount in details['Mounts']:
                if mount['Type'] == 'volume':
                    if mount['Name'] != volume:
                        raise ValueError('foreign volume')
                elif mount['Type'] == 'bind':
                    bind_source = classify_run_bind_source(mount.get('Source'), data, volume_mountpoint)
                    if bind_source is None:
                        raise ValueError('foreign bind mount')
                    if bind_source == 'volume':
                        require_volume_bind()
                else:
                    raise ValueError('unexpected mount')
            observations.append({'id': container_id, 'owner': owner, 'state': state['Status'], 'pid': 0})
    return observations


def cleanup_receipt_fields(progress):
    """Project acknowledged operations into the schema-1 removal fields."""
    return {
        'containersRemoved': progress.acknowledged.get('remove-container', []),
        'volumeRemoved': bool(progress.acknowledged.get('remove-volume')),
        'privateInputsRemoved': progress.acknowledged.get('remove-private-input', []),
    }


def cleanup_locked_fixture(receipt, marker, command, require_lease, progress):
    """Verify the fixture inventory and remove stopped containers, the volume, and private inputs in order."""
    root = Path(receipt['root'])
    volume = receipt['volume']
    legacy = receipt.get('legacyBootstrap')
    expected = recorded_volume_identity(receipt, marker)
    volume_mountpoint = qualified_volume_mountpoint(expected, volume) if expected is not None else None
    if legacy and expected is None:
        # Older bootstrap receipts recorded only the label and creation time.
        volume_mountpoint = f'/var/lib/docker/volumes/{volume}/_data'
    volume_bind_verified = False

    def require_volume_bind():
        nonlocal volume_bind_verified
        if not volume_bind_verified:
            if not verify_live_volume(command, volume, expected, legacy):
                raise ValueError('volume-backed bind has no live volume')
            volume_bind_verified = True

    def remove_private(path, action, **kwargs):
        progress.remove('remove-private-input', path.relative_to(root).as_posix(), action, path, **kwargs)

    records = []
    cases = []
    for case in root.iterdir():
        if case.is_symlink():
            raise ValueError('fixture case link')
        if not case.is_dir():
            continue
        if (case / 'input.json').exists():
            cases.append(case)
        registration_path = case / 'registration.json'
        if registration_path.exists():
            require_lease()
            registration = json.loads(registration_path.read_text())
            owner = registration['OwnerId']
            data = resolve_run_directory(root, owner, registration['RunDirectory'])
            records.append((owner, data))

    if legacy and command('ps', '-aq', '--no-trunc', '--filter', 'label=appsurface.issue888.legacy=' + legacy['label']):
        raise ValueError('legacy bootstrap still has a container')
    observations = inspect_stopped_containers(command, records, volume, volume_mountpoint, require_volume_bind)
    for item in observations:
        progress.remove('remove-container', item['id'], command, 'rm', item['id'], receipt_entry=item)

    progress.step = {'operation': 'verify-volume', 'target': volume}
    if command('ps', '-aq', '--no-trunc', '--filter', 'volume=' + volume):
        raise ValueError('volume still attached')
    if verify_live_volume(command, volume, expected, legacy):
        progress.remove('remove-volume', volume, command, 'volume', 'rm', volume)

    for _, data in records:
        if data.exists():
            for private in data.glob('private-*'):
                progress.step = {'operation': 'verify-private-input', 'target': private.relative_to(root).as_posix()}
                if private.is_symlink() or not private.is_dir():
                    raise ValueError('private directory changed')
                remove_private(private, shutil.rmtree)
    for case in cases:
        progress.step = {'operation': 'verify-private-input', 'target': case.relative_to(root).as_posix()}
        if case.is_symlink():
            raise ValueError('fixture case link')
        if not (case / 'input.json').exists():
            continue
        private = case / 'private'
        if private.exists():
            progress.step = {'operation': 'verify-private-input', 'target': private.relative_to(root).as_posix()}
            if private.is_symlink():
                raise ValueError('fixture input link')
            remove_private(private, shutil.rmtree)
        browser_private = case / 'browser-private.json'
        if browser_private.exists() or browser_private.is_symlink():
            remove_private(browser_private, Path.unlink, missing_ok=True)


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--receipt',type=Path,required=True)
    p.add_argument('--evidence',type=Path,required=True)
    p.add_argument('--docker-endpoint', help='Qualified local Docker Unix endpoint for older receipts')
    a=p.parse_args();os.umask(0o077)
    receipt = read_json_receipt(a.receipt)
    r = receipt.value
    daemon = r.get('daemon')
    if not isinstance(daemon, str) or not daemon.strip():
        raise ValueError('fixture receipt has no confirmed Docker daemon identity')
    root = Path(r['root'])
    volume = r['volume']
    if (root.parent != FIXTURE_ROOT_PARENT or root.resolve() != root or root.is_symlink()
            or not root.name.startswith(NORMAL_REPLAY_RUN_PREFIX) or root.stat().st_uid != os.getuid()):
        raise ValueError('unqualified fixture root')
    legacy = r.get('legacyBootstrap')
    if legacy:
        if (not isinstance(volume, str) or not re.fullmatch(r'[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}', volume)
                or not r['passed'] or r.get('fixture') not in ('legacy', 'legacy-uid1000') or legacy['volume'] != volume
                or not all(isinstance(legacy.get(field), str) and legacy[field].strip()
                           for field in ('createdAt', 'label'))
                or not legacy['activeCleared'] or (root/'legacy-bootstrap/active.json').exists()):
            raise ValueError('unqualified generated proof volume')
    elif (not volume.startswith(NORMAL_REPLAY_VOLUME_PREFIX)
          or len(volume.removeprefix(NORMAL_REPLAY_VOLUME_PREFIX)) != 32):
        raise ValueError('unqualified fixture volume')
    a.evidence.mkdir(parents=True,exist_ok=False)
    started=time.monotonic();deadline=started+STOP_BOUND_SECONDS
    docker=['docker','--host',docker_endpoint(a.docker_endpoint, r.get('dockerEndpoint'))]
    def command(*args):
        remaining = stop_time_remaining(deadline, maximum=8, message='fixture cleanup deadline')
        c=subprocess.run([*docker,*args],capture_output=True,text=True,timeout=remaining)
        if c.returncode:raise RuntimeError('fixture inventory unavailable')
        return c.stdout.strip()
    if command('info', '--format', '{{.ID}}') != daemon:
        raise ValueError('daemon changed')
    lease_directory = supervised_lease_directory(root / 'leases', daemon, volume)
    lock = lease_directory / 'owner.lock'
    active = lease_directory / 'active.json'

    def read_marker():
        try:
            return active.read_bytes()
        except FileNotFoundError:
            return None

    # No stop/kill is issued. Failure of any stopped observation leaves the fixture for inspection.
    try:
        held = lock.open('r+b')
    except FileNotFoundError:
        held = None

    def require_lease():
        if held is None:
            raise ValueError('fixture cleanup requires the owner lock')
        if not os.path.samestat(os.fstat(held.fileno()), lock.lstat()):
            raise ValueError('fixture owner lock changed')

    def require_unchanged_owner():
        require_lease()
        if read_marker() != before:
            raise ValueError('retained marker changed')
        if stop_deadline_expired(deadline):
            raise TimeoutError('fixture cleanup deadline')

    progress = CleanupProgress(require_unchanged_owner)
    result = {
        'schema': 1, 'passed': False, 'kind': 'stopped-normal-fixture-cleanup',
        'workloadsStarted': False, 'workloadsStopped': False,
        **cleanup_receipt_fields(progress),
        'retainedMarkerUnchanged': None, 'activeMarkerRetained': None,
        'originalReceiptSha256': receipt.sha256,
        'originalReceiptUnchanged': receipt.sha256,  # Schema 1 compatibility alias.
    }

    def write_receipt():
        result.update(cleanup_receipt_fields(progress))
        result['seconds'] = time.monotonic() - started
        contents = (json.dumps(result, indent=2) + '\n').encode('utf-8')
        publish_bytes_exclusive(a.evidence / 'receipt.json', contents)

    try:
        if held is not None:
            fcntl.flock(held, fcntl.LOCK_EX | fcntl.LOCK_NB)
            require_lease()
        elif active.exists():
            require_lease()

        before = read_marker() if held is not None else None
        marker = None
        if before is not None:
            marker = json.loads(before)
            try:
                os.kill(marker['OwnerProcess']['Pid'], 0)
            except ProcessLookupError:
                pass
            else:
                raise ValueError('owner PID live or reused')

        cleanup_locked_fixture(r, marker, command, require_lease, progress)
        progress.step = {'operation': 'verify-cleanup-completion'}
        if held is not None:
            require_unchanged_owner()
        elif active.exists():
            require_lease()
        if stop_deadline_expired(deadline):raise TimeoutError('fixture cleanup deadline')
    except Exception as error:
        if progress.removal_attempted:
            result['failure'] = progress.failure_record(error)
            try:
                require_lease()
                after = read_marker()
            except (OSError, ValueError):
                pass
            else:
                result.update(cleanup_failure_marker_fields(before, after))
            try:
                write_receipt()
            except OSError as evidence_error:
                print(f'fixture cleanup could not write the failure receipt: {evidence_error}', file=sys.stderr)
        raise
    else:
        result.update(passed=True, retainedMarkerUnchanged=True, activeMarkerRetained=before is not None)
        write_receipt()
        print(json.dumps({'passed': True, 'removed': len(result['containersRemoved']),
                          'volumeRemoved': result['volumeRemoved'], 'activeRetained': result['activeMarkerRetained']}))
    finally:
        if held:held.close()

if __name__=='__main__':main()
