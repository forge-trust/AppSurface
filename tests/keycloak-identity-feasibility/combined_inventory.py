"""Read-only live inventory for the adopted Harbor rehearsal, with no cleanup or transfer authority.

protects=the actual host, installed candidate, schema 5, owned workloads and two persistent volumes
fails_when=a replaced image, package, marker or attached database can pass either barrier
no_claim=an independent lease, H2 version, operator approval or physical inode observation inside Docker
"""
from __future__ import annotations

from copy import deepcopy
from io import BytesIO
import json
from pathlib import Path
import re
import subprocess
import time
from zipfile import ZipFile

from candidate_replay import ADAPTER, PURE, digest, require
from package_consumer import verify_source
from replay_environment import (FIXTURE_SDK_IMAGE, docker_endpoint, is_full_container_id, is_stopped_container_state,
                                parse_single_inspect, read_json_receipt, supervised_lease_directory)

MIGRATION = ['anchor', 'keycloak', 'worker', 'migration']
MAPPING = MIGRATION + ['identity-seed', 'subject-map']
POSTGRES = 'sha256:a58e0deb74f7f4e9241cabc21dc18b9ba9d1e6d311fe099edbfd52fc8692c811'


def check_packages(archives, candidate):
    """Hash and read nuspecs from the same archive bytes, never a package cache or host assertion."""
    require(set(archives) == {PURE, ADAPTER}, 'missing candidate package')
    hashes = {}
    for name, path in archives.items():
        require(not path.is_symlink() and path.is_file(), 'invalid package path')
        data = path.read_bytes()
        hashes[name] = digest(data)
        require(hashes[name] == candidate['packages'][name], 'package changed')
        with ZipFile(BytesIO(data)) as package:
            verify_source(package, name, candidate['version'], candidate['source']['commit'])
    return hashes


def launch_digest(config, entrypoint):
    """Hash the inspected wrapper and three ordered Harbor settings with the schema 5 byte convention."""
    require(config['Entrypoint'] == [entrypoint], 'unexpected launcher')
    assignments = []
    for suffix in ('PRIVACY_URL', 'TERMS_URL', 'SUPPORT_URL'):
        key = 'HARBOR_' + suffix
        values = [value for value in config['Env'] if value.partition('=')[0] == key]
        require(len(values) == 1 and values[0].startswith(key + '=https://'), 'ambiguous launcher setting')
        assignments.append(values[0])
    return digest(json.dumps([entrypoint, *assignments], separators=(',', ':')).encode())


def require_mount(item, target, name, writable):
    """Require one named volume at its exact destination, including the expected write mode."""
    mounts = [mount for mount in item['Mounts'] if mount['Destination'] == target]
    require(len(mounts) == 1 and mounts[0]['Type'] == 'volume' and mounts[0]['Name'] == name
            and mounts[0]['RW'] is writable, 'wrong volume mount')


def running(item):
    state = item['State']
    return (state['Running'] is True and state['Status'] == 'running' and state['Paused'] is False
            and state['Restarting'] is False and type(state['Pid']) is int and state['Pid'] > 0)


def verify_roles(records, containers, owner):
    """Match the full marker prefix to Docker. Only the current checkpoint workload may still be running."""
    roles = [record['Role'] for record in records]
    require(roles in (MIGRATION, MAPPING) and len(records) == len(containers), 'unexpected workload')
    active = {'anchor', 'keycloak', roles[-1]}
    for record, item in zip(records, containers):
        role = record['Role']
        name = f'appsurface-owned-{owner}-{role}'
        config = item['Config']
        require(item['Id'] == record['Id'] and record['Name'] == name and item['Name'] == '/' + name
                and config['Labels']['appsurface.run'] == owner
                and item['Image'] == record['ImageId'] and config['Image'] == record['Image']
                and (role == 'keycloak' or config['Image'] == FIXTURE_SDK_IMAGE), 'wrong container identity')
        if role in active:
            require(running(item), 'inactive workload')
        else:
            state = item['State']
            require(is_stopped_container_state(state) and state['Status'] == 'exited'
                    and type(state['ExitCode']) is int and state['ExitCode'] == 0, 'failed prerequisite')
        if role in ('migration', 'subject-map'):
            require_mount(item, '/var/run/postgresql', 'mixed-socket-' + owner, False)
            require('PGDATABASE=school_portal' in config['Env'], 'wrong consumer database')
        if role == 'identity-seed':
            require(all(mount['Destination'] != '/var/run/postgresql' for mount in item['Mounts']),
                    'seed received database socket')


def marker_snapshot(path):
    """Keep exact bytes and file identity across a census. The supervisor replaces the marker between stages."""
    require(not path.parent.is_symlink() and not path.is_symlink() and path.is_file()
            and path.stat().st_size <= 65536, 'unsafe marker')
    stamp = path.stat()
    return stamp.st_dev, stamp.st_ino, path.read_bytes()


class LaunchInventory:
    """One callable per registered host. Every call rereads the private plan, packages, marker and local engine."""

    def __init__(self, *, run, lease_root, registration, review, candidate, archives, host_pid, endpoint=None):
        self.run = Path(run)
        self.owner = self.run.name
        self.volume = review['identity']['volume']['Name']
        self.daemon = review['identity']['daemon']
        self.active = supervised_lease_directory(lease_root, self.daemon, self.volume) / 'active.json'
        self.registration = registration
        self.plan = read_json_receipt(registration)
        self.candidate = deepcopy(candidate)
        self.archives = dict(archives)
        self.host_pid = host_pid
        self.endpoint = docker_endpoint(endpoint)
        self.previous = None
        require(type(host_pid) is int and host_pid > 1 and re.fullmatch('[a-f0-9]{32}', self.owner) and self.plan.value['owner'] == self.owner
                and re.fullmatch('[A-Za-z0-9][A-Za-z0-9_.-]{1,124}', self.volume), 'invalid owner or volume')

    def docker(self, *args):
        """Keep all inspect output private. Commands share a budget inside each 25-second barrier."""
        remaining = self.deadline - time.monotonic()
        require(remaining > 0, 'inventory timeout')
        result = subprocess.run(['docker', '--host', self.endpoint, *args], text=True, capture_output=True,
                                stdin=subprocess.DEVNULL, timeout=remaining)
        require(result.returncode == 0, 'Docker inventory unavailable')
        return result.stdout.strip()

    def ids(self, selector):
        return self.docker('ps', '-aq', '--no-trunc', '--filter', selector).splitlines()

    def read_containers(self, marker):
        """Check both name and label inventories. A missing label must never hide an early web or seed."""
        require(marker['Schema'] == 5 and marker['OwnerId'] == self.owner and marker['RunRoot'] == str(self.run)
                and marker['DaemonId'] == self.daemon == self.docker('info', '--format', '{{.ID}}')
                and marker['OwnerProcess']['Role'] == 'apphost' and marker['OwnerProcess']['Pid'] == self.host_pid
                and marker['VolumeName'] == self.volume and marker['StagingComplete'] is True
                and marker['OwnerFenceEstablished'] is True and marker['LaunchUncertain'] is False,
                'wrong lease or daemon')
        records = marker['Containers']
        ids = [record['Id'] for record in records]
        require(all(is_full_container_id(value) for value in ids) and len(set(ids)) == len(ids)
                and sorted(ids) == sorted(self.ids('label=appsurface.run=' + self.owner))
                and sorted(ids) == sorted(self.ids('name=^/appsurface-owned-' + self.owner + '-')),
                'unexpected owner census')
        items = json.loads(self.docker('inspect', *ids, 'mixed-pg-' + self.owner))
        database = items.pop()
        verify_roles(records, items, self.owner)
        self.check_database(database, self.volume + '-pg')
        server = items[1]
        require(self.ids('volume=' + self.volume) == [server['Id']], 'unexpected Keycloak attachment')
        require_mount(server, '/opt/keycloak/data', self.volume, True)
        return ids, database['Id'], server

    def read_volumes(self, marker):
        """Compare both local volumes to the supervised observations taken under the lease."""
        pg = self.volume + '-pg'
        kc_volume, pg_volume = json.loads(self.docker('volume', 'inspect', self.volume, pg))
        for observed, expected in ((kc_volume, marker['Volume']), (pg_volume, marker['Postgres'])):
            require(observed['Driver'] == observed['Scope'] == 'local' and observed['Options'] in (None, {})
                    and all(observed[key] == expected[key] for key in ('Name', 'CreatedAt', 'Mountpoint')),
                    'volume replaced')
        require(kc_volume['Name'] == self.volume and pg_volume['Name'] == pg, 'wrong volume pair')
        return pg_volume

    def check_server(self, server, record):
        """Verify the launched manifest, ordered layer identities and exact wrapper parameters."""
        plan = self.plan.value
        launch = launch_digest(server['Config'], plan['entrypoint'])
        image = plan['image']
        require(launch == record['BrandedLaunchDigest']
                and server['Image'] == server['Config']['Image'] == image['ManifestDigest']
                and re.fullmatch(r'sha256:[a-f0-9]{64}', server['Image']), 'wrong server launch')
        local = parse_single_inspect(self.docker('image', 'inspect', server['Image']))
        require(local['Id'] == server['Image'] and local['Os'] == 'linux' and local['Architecture'] == 'arm64'
                and local['RootFS']['Layers'] == image['DiffIds'], 'wrong launched image')
        return launch

    def __call__(self):
        """Return only the fields consumed by CombinedObserver. No raw environment, paths or tokens are logged."""
        self.deadline = time.monotonic() + 9
        packages = check_packages(self.archives, self.candidate)
        require(read_json_receipt(self.registration) == self.plan, 'registration changed')
        snapshot = marker_snapshot(self.active)
        marker = json.loads(snapshot[2])
        ids, database_id, server = self.read_containers(marker)
        pg_volume = self.read_volumes(marker)
        launch = self.check_server(server, marker['Containers'][1])
        require(marker_snapshot(self.active) == snapshot, 'marker changed during census')
        if self.previous:
            prior, original_ids, original_postgres = self.previous
            require(ids[:len(original_ids)] == original_ids and database_id == original_postgres
                    and (len(ids) > len(original_ids) or prior == snapshot), 'replaced owner inventory')
        self.previous = snapshot, ids, database_id
        return dict(self.plan.value, Schema=marker['Schema'], Postgres=marker['Postgres'], postgresInspect=pg_volume,
                    daemon=self.daemon, volume=marker['Volume'], webAbsent=True, seedAbsent=len(ids) == len(MIGRATION),
                    databaseHealthy=True, databaseName='school_portal', sourceCommit=self.candidate['source']['commit'],
                    packages=packages, launchDigest=launch, ImageId=server['Image'], Image=server['Config']['Image'])

    def check_database(self, item, name):
        """The DCP-owned server has no supervised run label. Bind it by exact name, mounts and sole attachment."""
        config = item['Config']
        require(is_full_container_id(item['Id']) and self.ids('volume=' + name) == [item['Id']]
                and item['Name'] == '/mixed-pg-' + self.owner and running(item)
                and item['State']['Health']['Status'] == 'healthy' and not item['HostConfig']['PortBindings']
                and config['Image'].endswith('@' + POSTGRES) and 'POSTGRES_DB=school_portal' in config['Env'],
                'unhealthy or substituted database')
        require_mount(item, '/var/lib/postgresql/data', name, True)
        require_mount(item, '/var/run/postgresql', 'mixed-socket-' + self.owner, True)
