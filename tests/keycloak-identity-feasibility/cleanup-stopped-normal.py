#!/usr/bin/env python3
"""Remove only exact stopped normal-adapter proof fixtures; preserve every retained active marker."""
import argparse
import fcntl
from itertools import chain
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import time

from replay_environment import docker_endpoint, is_stopped_container_state, read_json_receipt, supervised_lease_directory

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

    if expected is not None and (not isinstance(expected, dict) or any(
        not isinstance(expected.get(field), str) or not expected[field].strip()
        for field in VOLUME_METADATA_FIELDS
    )):
        raise ValueError('recorded volume identity is incomplete')
    return expected


def inspect_stopped_containers(command, records, volume):
    """Return a complete stopped inventory before the caller can remove any containers."""
    volume_data = Path('/var/lib/docker/volumes') / volume / '_data'
    observations = []
    for owner, data in records:
        container_ids = command('ps', '-aq', '--no-trunc', '--filter', f'label=appsurface.run={owner}').split()
        for container_id in container_ids:
            details = json.loads(command('inspect', container_id))[0]
            state = details['State']
            profile = details['HostConfig']
            if (details['Id'] != container_id
                    or details['Config']['Labels']['appsurface.run'] != owner
                    or not details['Name'].startswith(f'/appsurface-owned-{owner}-')):
                raise ValueError('container identity changed')
            if not is_stopped_container_state(state):
                raise ValueError('container is not definitely stopped')
            if profile['Privileged'] or profile['RestartPolicy']['Name'] != 'no':
                raise ValueError('container profile changed')
            for mount in details['Mounts']:
                if mount['Type'] == 'volume':
                    if mount['Name'] != volume:
                        raise ValueError('foreign volume')
                elif mount['Type'] == 'bind':
                    source = Path(mount['Source'])
                    if not source.is_relative_to(data) and source != volume_data:
                        raise ValueError('foreign bind mount')
                else:
                    raise ValueError('unexpected mount')
            observations.append({'id': container_id, 'owner': owner, 'state': state['Status'], 'pid': 0})
    return observations


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--receipt',type=Path,required=True)
    p.add_argument('--evidence',type=Path,required=True)
    p.add_argument('--docker-endpoint', help='Qualified local Docker Unix endpoint for older receipts')
    a=p.parse_args();os.umask(0o077)
    receipt = read_json_receipt(a.receipt)
    r = receipt.value
    root = Path(r['root'])
    volume = r['volume']
    if root.parent!=FIXTURE_ROOT_PARENT or root.resolve()!=root or root.is_symlink() or not root.name.startswith('i888-normal-run-') or root.stat().st_uid!=os.getuid():
        raise ValueError('unqualified fixture root')
    legacy = r.get('legacyBootstrap')
    if legacy:
        if (not r['passed'] or r.get('fixture') not in ('legacy', 'legacy-uid1000') or legacy['volume'] != volume
                or not all(isinstance(legacy.get(field), str) and legacy[field].strip()
                           for field in ('createdAt', 'label'))
                or not legacy['activeCleared'] or (root/'legacy-bootstrap/active.json').exists()):
            raise ValueError('unqualified generated proof volume')
    elif not volume.startswith('appsurface-issue888-normal-') or len(volume.removeprefix('appsurface-issue888-normal-'))!=32:
        raise ValueError('unqualified fixture volume')
    a.evidence.mkdir(parents=True,exist_ok=False)
    started=time.monotonic();deadline=started+30
    docker=['docker','--host',docker_endpoint(a.docker_endpoint, r.get('dockerEndpoint'))]
    def command(*args):
        remaining=deadline-time.monotonic()
        if remaining<=0:raise TimeoutError('fixture cleanup deadline')
        c=subprocess.run([*docker,*args],capture_output=True,text=True,timeout=min(8,remaining))
        if c.returncode:raise RuntimeError('fixture inventory unavailable')
        return c.stdout.strip()
    if command('info','--format','{{.ID}}')!=r['daemon']:raise ValueError('daemon changed')
    lease_directory = supervised_lease_directory(root / 'leases', r['daemon'], volume)
    lock = lease_directory / 'owner.lock'
    active = lease_directory / 'active.json'

    def read_marker():
        try:
            return active.read_bytes()
        except FileNotFoundError:
            return None

    result = {
        'schema': 1, 'passed': False, 'kind': 'stopped-normal-fixture-cleanup',
        'workloadsStarted': False, 'workloadsStopped': False,
        'containersRemoved': [], 'volumeRemoved': False, 'privateInputsRemoved': [],
        'retainedMarkerUnchanged': None, 'activeMarkerRetained': None,
        'originalReceiptSha256': receipt.sha256,
        'originalReceiptUnchanged': receipt.sha256,  # Schema 1 compatibility alias.
    }
    removal_attempted = False
    step = None
    unconfirmed_removal = None

    def write_receipt():
        result['seconds'] = time.monotonic() - started
        pending = a.evidence / 'receipt.json.pending'
        pending.write_text(json.dumps(result, indent=2) + '\n')
        pending.replace(a.evidence / 'receipt.json')

    # No stop/kill is issued. Failure of any stopped observation leaves the fixture for inspection.
    try:
        held = lock.open('r+b')
    except FileNotFoundError:
        held = None
    try:
        def require_lease():
            if held is None:
                raise ValueError('fixture cleanup requires the owner lock')
            if not os.path.samestat(os.fstat(held.fileno()), lock.lstat()):
                raise ValueError('fixture owner lock changed')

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

        def require_unchanged_owner():
            require_lease()
            if read_marker() != before:
                raise ValueError('retained marker changed')
            if time.monotonic() >= deadline:
                raise TimeoutError('fixture cleanup deadline')

        def remove(operation, target, action, *args, **kwargs):
            nonlocal step, removal_attempted, unconfirmed_removal
            step = {'operation': operation, 'target': target}
            require_unchanged_owner()
            removal_attempted = True
            unconfirmed_removal = step
            action(*args, **kwargs)
            unconfirmed_removal = None

        def remove_private(path, action, **kwargs):
            relative = path.relative_to(root).as_posix()
            remove('remove-private-input', relative, action, path, **kwargs)
            result['privateInputsRemoved'].append(relative)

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

        if legacy and command('ps','-aq','--no-trunc','--filter','label=appsurface.issue888.legacy='+legacy['label']):
            raise ValueError('legacy bootstrap still has a container')
        observations = inspect_stopped_containers(command, records, volume)
        for item in observations:
            remove('remove-container', item['id'], command, 'rm', item['id'])
            result['containersRemoved'].append(item)
        step = {'operation': 'verify-volume', 'target': volume}
        if command('ps','-aq','--no-trunc','--filter','volume='+volume):raise ValueError('volume still attached')
        volumes=command('volume','ls','--format','{{.Name}}').splitlines()
        if volume in volumes:
            v=json.loads(command('volume','inspect',volume))[0]
            if v['Name']!=volume or v['Driver']!='local' or v['Scope']!='local' or v.get('Options') not in [None,{}]:raise ValueError('volume profile changed')
            if legacy and (v['CreatedAt'] != legacy['createdAt']
                    or v['Labels'].get('appsurface.issue888.legacy') != legacy['label']):
                raise ValueError('legacy fixture volume identity changed')
            expected = recorded_volume_identity(r, marker)
            if expected is None and not legacy:
                raise ValueError('fixture volume identity was not recorded')
            if expected is not None and any(v.get(field) != expected[field] for field in VOLUME_METADATA_FIELDS):
                raise ValueError('volume metadata changed')
            remove('remove-volume', volume, command, 'volume', 'rm', volume)
            result['volumeRemoved'] = True
        for owner,data in records:
            if data.exists():
                for private in data.glob('private-*'):
                    step = {'operation': 'verify-private-input', 'target': private.relative_to(root).as_posix()}
                    if private.is_symlink() or not private.is_dir():raise ValueError('private directory changed')
                    remove_private(private, shutil.rmtree)
        for case in cases:
            step = {'operation': 'verify-private-input', 'target': case.relative_to(root).as_posix()}
            if case.is_symlink():
                raise ValueError('fixture case link')
            if not (case / 'input.json').exists():
                continue
            private=case/'private'
            if private.exists():
                step = {'operation': 'verify-private-input', 'target': private.relative_to(root).as_posix()}
                if private.is_symlink():raise ValueError('fixture input link')
                remove_private(private, shutil.rmtree)
            browser_private = case / 'browser-private.json'
            if browser_private.exists() or browser_private.is_symlink():
                remove_private(browser_private, Path.unlink, missing_ok=True)
        step = {'operation': 'verify-cleanup-completion'}
        if held is not None:
            require_unchanged_owner()
        elif active.exists():
            require_lease()
        if time.monotonic()>=deadline:raise TimeoutError('fixture cleanup deadline')
    except Exception as error:
        if removal_attempted:
            result['failure'] = {
                'step': step, 'type': type(error).__name__, 'message': str(error)[:240],
                'unconfirmedRemoval': unconfirmed_removal,
            }
            try:
                require_lease()
                after = read_marker()
            except (OSError, ValueError):
                pass
            else:
                result.update(retainedMarkerUnchanged=after == before, activeMarkerRetained=after is not None)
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
