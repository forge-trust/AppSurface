#!/usr/bin/env python3
"""Run the synthetic realm-adoption fixture against one disposable local Keycloak."""

import http.client
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import ssl
import subprocess
import sys
import tempfile
import time
import uuid

# Importing the shared helper must not write bytecode into the checkout.
sys.dont_write_bytecode = True
from replay_environment import (STOP_BOUND_SECONDS, docker_endpoint, is_full_container_id,
                                is_stopped_container_state, is_stopped_process_census,
                                commit_active_marker_clear, keycloak_fixture_image, parse_single_inspect,
                                publish_active_marker, qualified_volume_mountpoint, require_active_marker,
                                stop_time_remaining)


REPO = Path(__file__).resolve().parents[2]
IMAGE = keycloak_fixture_image(tagged=False)
OWNER_LABEL = 'appsurface.realm-adoption'
DATA = '/opt/keycloak/data'
SERVER = '/proof/server'


def prepare_inputs(root):
    """Keep secrets behind a private host directory and expose only the server files to Docker."""
    server = root / 'server'
    server.mkdir(mode=0o700)
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        port = listener.getsockname()[1]
    inputs = dict(port=port, adminPassword=secrets.token_hex(32), clientSecret=secrets.token_hex(32),
                  brokerSecret=secrets.token_hex(32), userPassword=secrets.token_hex(32))
    with (root / 'inputs.json').open('x') as output:
        json.dump(inputs, output)
    subprocess.run(['/usr/bin/openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes',
                    '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost', '-days', '1',
                    '-keyout', str(server / 'server.key'), '-out', str(server / 'server.crt')],
                   check=True, capture_output=True, timeout=15)
    (server / 'bootstrap.conf').write_text('bootstrap-admin-username=proof-admin\n'
                                         f"bootstrap-admin-password={inputs['adminPassword']}\n")
    # The image's UID 1000 must read these files. The host root remains mode 0700.
    for path in server.iterdir():
        path.chmod(0o444)
    server.chmod(0o555)
    return server, port


class DockerFixture:
    """Bind every operation to the local daemon and the exact resources created by this run."""

    def __init__(self, server, port):
        self.server = server
        self.port = port
        self.owner = uuid.uuid4().hex
        self.volume = 'appsurface-realm-adoption-' + self.owner
        self.name = self.volume
        self.volume_attempted = False
        self.volume_identity = None
        self.container_attempted = False
        self.container = None
        self.stop_deadline = None
        self.marker = server.parent / 'active.json'
        self.marker_bytes = None
        self.prefix = ['docker', '--host', docker_endpoint()]
        self.env = {key: value for key, value in os.environ.items() if not key.upper().startswith('DOCKER_')}
        info = json.loads(self.cli('info', '--format', '{{json .}}').stdout)
        self.daemon = info.get('ID')
        if (not isinstance(self.daemon, str) or not self.daemon or info.get('OSType') != 'linux'
                or 'docker desktop' not in info.get('OperatingSystem', '').lower()
                or info.get('Architecture') not in ('arm64', 'aarch64')):
            raise RuntimeError('a local Linux ARM64 Docker Desktop daemon is required')
        image = parse_single_inspect(self.cli('image', 'inspect', IMAGE).stdout)
        if (image.get('Os') != 'linux' or image.get('Architecture') != 'arm64'
                or image.get('Config', {}).get('User') != '1000' or not image.get('Id')):
            raise RuntimeError('the locally pinned stock image must be Linux ARM64 with UID 1000')
        self.image_id = image['Id']

    def record(self):
        return {'daemon': self.daemon, 'owner': self.owner, 'volume': self.volume,
                'volumeIdentity': list(self.volume_identity) if self.volume_identity else None,
                'containerName': self.name, 'containerId': self.container,
                'containerAttempted': self.container_attempted}

    def save(self):
        self.marker_bytes = publish_active_marker(self.marker, self.record(), previous_bytes=self.marker_bytes)

    def require_marker(self):
        if self.marker_bytes is None:
            raise RuntimeError('resource record is unconfirmed; retaining resources')
        require_active_marker(self.marker, self.record(), expected_bytes=self.marker_bytes)

    def cli(self, *args, deadline=None, expected=0, timeout=8):
        if deadline is not None:
            timeout = stop_time_remaining(deadline, maximum=timeout)
        try:
            result = subprocess.run([*self.prefix, *args], env=self.env, capture_output=True,
                                    text=True, timeout=timeout)
        except (OSError, subprocess.TimeoutExpired):
            raise RuntimeError(f'Docker {args[0]} unavailable or timed out') from None
        if result.returncode != expected:
            raise RuntimeError(f'Docker {args[0]} failed (exit {result.returncode})')
        return result

    def require_daemon(self, deadline=None):
        if self.cli('info', '--format', '{{.ID}}', deadline=deadline).stdout.strip() != self.daemon:
            raise RuntimeError('Docker daemon identity changed')

    def inspect_volume(self, deadline=None):
        self.require_daemon(deadline)
        item = parse_single_inspect(self.cli('volume', 'inspect', self.volume, deadline=deadline).stdout)
        qualified_volume_mountpoint(item, self.volume)
        if (item.get('Driver') != 'local' or item.get('Scope') != 'local' or item.get('Options') not in (None, {})
                or (item.get('Labels') or {}).get(OWNER_LABEL) != self.owner):
            raise RuntimeError('volume ownership or profile changed')
        return tuple(item[key] for key in ('Name', 'CreatedAt', 'Mountpoint'))

    def require_volume(self, deadline=None):
        if self.volume_identity is None or self.inspect_volume(deadline) != self.volume_identity:
            raise RuntimeError('volume identity changed')

    def inspect_container(self, deadline=None):
        self.require_volume(deadline)
        if not is_full_container_id(self.container):
            raise RuntimeError('container identity is unconfirmed')
        item = parse_single_inspect(self.cli('inspect', self.container, deadline=deadline).stdout)
        config = item.get('Config') or {}
        host = item.get('HostConfig') or {}
        mounts = item.get('Mounts') or []
        volume = [m for m in mounts if m.get('Type') == 'volume' and m.get('Name') == self.volume
                  and m.get('Destination') == DATA and m.get('Source') == self.volume_identity[2] and m.get('RW') is True]
        source = str(self.server)
        bind = [m for m in mounts if m.get('Type') == 'bind' and m.get('Source') in (source, '/host_mnt' + source)
                and m.get('Destination') == SERVER and m.get('RW') is False]
        if (item.get('Id') != self.container or item.get('Name') != '/' + self.name
                or item.get('Image') != self.image_id or config.get('Image') != IMAGE
                or (config.get('Labels') or {}).get(OWNER_LABEL) != self.owner
                or host.get('Privileged') is not False or host.get('RestartPolicy', {}).get('Name') != 'no'
                or 'ALL' not in (host.get('CapDrop') or [])
                or host.get('PortBindings') != {f'{self.port}/tcp': [{'HostIp': '127.0.0.1', 'HostPort': str(self.port)}]}
                or len(mounts) != 2 or len(volume) != 1 or len(bind) != 1):
            raise RuntimeError('container ownership or profile changed')
        return item['State']

    def create(self):
        self.require_daemon()
        names = self.cli('volume', 'ls', '--format', '{{.Name}}').stdout.splitlines()
        if self.volume in names:
            raise RuntimeError('refusing a preexisting volume')
        self.volume_attempted = True
        self.save()
        result = self.cli('volume', 'create', '--driver', 'local', '--label', f'{OWNER_LABEL}={self.owner}', self.volume)
        if result.stdout.strip() != self.volume:
            raise RuntimeError('volume creation outcome is unconfirmed')
        self.volume_identity = self.inspect_volume()
        self.save()
        self.require_volume()
        self.container_attempted = True
        self.save()
        result = self.cli('create', '--pull=never', '--platform=linux/arm64', '--name', self.name,
                          '--label', f'{OWNER_LABEL}={self.owner}', '--restart=no', '--cap-drop=ALL',
                          '--security-opt=no-new-privileges', '--publish', f'127.0.0.1:{self.port}:{self.port}/tcp',
                          '--tmpfs', '/tmp:rw,mode=1777,size=256m', '--env', 'JAVA_OPTS_KC_HEAP=-Xms128m -Xmx512m',
                          '--mount', f'type=volume,source={self.volume},target={DATA}',
                          '--mount', f'type=bind,source={self.server},target={SERVER},readonly',
                          '--entrypoint', '/opt/keycloak/bin/kc.sh', IMAGE,
                          f'--config-file={SERVER}/bootstrap.conf', 'start-dev', '--http-enabled=false',
                          f'--https-port={self.port}', f'--hostname=https://localhost:{self.port}',
                          f'--https-certificate-file={SERVER}/server.crt',
                          f'--https-certificate-key-file={SERVER}/server.key')
        identifier = result.stdout.strip()
        if not is_full_container_id(identifier):
            raise RuntimeError('container creation outcome is unconfirmed')
        self.container = identifier
        self.save()
        self.inspect_container()

    def start(self):
        if not is_stopped_container_state(self.inspect_container()):
            raise RuntimeError('container is not definitely stopped before start')
        self.stop_deadline = None
        self.cli('start', self.container)
        if self.inspect_container().get('Running') is not True:
            raise RuntimeError('container did not start')
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.load_verify_locations(cafile=str(self.server / 'server.crt'))
        deadline = time.monotonic() + 180
        while time.monotonic() < deadline:
            connection = http.client.HTTPSConnection('localhost', self.port, context=context, timeout=3)
            try:
                connection.request('GET', '/realms/master/.well-known/openid-configuration')
                with connection.getresponse() as response:
                    if response.status == 200:
                        self.require_volume()
                        return
            except (OSError, http.client.HTTPException):
                pass
            finally:
                connection.close()
            time.sleep(0.5)
        raise TimeoutError('Keycloak did not become ready over pinned loopback TLS')

    def stop(self):
        if self.stop_deadline is None:
            self.stop_deadline = time.monotonic() + STOP_BOUND_SECONDS
        deadline = self.stop_deadline
        state = self.inspect_container(deadline)
        if state.get('Running') is True:
            self.cli('stop', '--time', '15', self.container, deadline=deadline, timeout=STOP_BOUND_SECONDS)
        elif not is_stopped_container_state(state):
            raise RuntimeError('container state is uncertain; retaining resources')
        if not is_stopped_container_state(self.inspect_container(deadline)):
            raise RuntimeError('container stop is unconfirmed; retaining resources')
        census = self.cli('top', self.container, deadline=deadline, expected=1)
        if not is_stopped_process_census(census):
            raise RuntimeError('stopped process census is unconfirmed; retaining resources')
        self.require_volume(deadline)

    def cleanup(self):
        if not self.volume_attempted:
            return
        if self.volume_identity is None or self.container_attempted and self.container is None:
            raise RuntimeError('resource creation is unconfirmed; retaining resources')
        self.require_marker()
        if self.container_attempted:
            self.stop()
            self.inspect_container(self.stop_deadline)
            self.require_marker()
            self.cli('rm', self.container, deadline=self.stop_deadline)
            self.container_attempted = False
            self.save()
        self.require_volume(self.stop_deadline)
        attached = self.cli('ps', '-aq', '--no-trunc', '--filter', 'volume=' + self.volume,
                            deadline=self.stop_deadline).stdout.strip()
        if attached:
            raise RuntimeError('volume is still attached; retaining resources')
        self.require_volume(self.stop_deadline)
        self.require_marker()
        self.cli('volume', 'rm', self.volume, deadline=self.stop_deadline)
        commit_active_marker_clear(self.marker, self.record(), self.stop_deadline, expected_bytes=self.marker_bytes)
        self.volume_attempted = False


def run_phase(root, phase):
    marker = root / (phase + '.passed')
    if marker.exists():
        raise RuntimeError(f'{phase} marker already exists')
    env = dict(os.environ, APPSURFACE_ADOPTION_ROOT=str(root), APPSURFACE_ADOPTION_PHASE=phase,
               DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
               DOTNET_GENERATE_ASPNET_CERTIFICATE='false')
    result = subprocess.run(['dotnet', 'test', 'Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests', '--no-build',
                             '--filter', 'FullyQualifiedName~RealmAdoptionLiveTests'], cwd=REPO, env=env,
                            capture_output=True, text=True, timeout=300)
    # Test output may contain credentials or tokens on failure. Keep it out of the console.
    if phase == 'fresh-google' and (root / 'google-shape.txt').is_file():
        fields = (root / 'google-shape.txt').read_text().splitlines()
        shape = r'(?:absent|null|canonical|override)(?:,(?:absent|null|canonical|override)){4}'
        if (len(fields) == 4 and fields[0] in ('Ready', 'ReadbackMismatch')
                and fields[1] in ('ready', 'effective-readback')
                and all(re.fullmatch(shape, field) for field in fields[2:])):
            code, stage, listed, direct = fields
            print(f'ordinary Google {code} at {stage}. list={listed} direct={direct}', flush=True)
    if result.returncode or not marker.is_file() or marker.is_symlink() or marker.read_text() != 'passed':
        locations = re.findall(r'\bRealmAdoption(?:LiveTests|Login)\.cs:line [0-9]+', result.stdout + result.stderr)
        locations.extend(re.findall(r'Adoption failure [A-Za-z]+ at [a-z-]+ after [0-9]+ writes', result.stdout))
        raise RuntimeError(f'{phase} failed or did not publish its marker (exit {result.returncode}); '
                           f'locations {locations[:5]}; output suppressed')
    print(f'{phase} passed', flush=True)


def main():
    os.umask(0o077)
    results = REPO / 'TestResults'
    results.mkdir(exist_ok=True)
    if results.is_symlink():
        raise RuntimeError('TestResults must be a worktree directory')
    root = Path(tempfile.mkdtemp(prefix='realm-adoption-', dir=results)).resolve()
    removable = True
    try:
        server, port = prepare_inputs(root)
        fixture = DockerFixture(server, port)
        removable = False
        try:
            fixture.create()
            fixture.start()
            if os.environ.get('APPSURFACE_FRESH_GOOGLE_ONLY') == '1':
                run_phase(root, 'fresh-google')
                return
            run_phase(root, 'prime')
            fixture.stop()
            fixture.start()
            run_phase(root, 'collisions')
            if os.environ.get('APPSURFACE_COLLISION_ONLY') != '1':
                run_phase(root, 'adopt')
                fixture.stop()
                fixture.start()
                run_phase(root, 'restart')
        finally:
            fixture.cleanup()
            removable = True
    finally:
        if removable:
            server = root / 'server'
            if server.is_dir():
                server.chmod(0o700)
            shutil.rmtree(root)
        else:
            print(f'Resources and private inputs retained for inspection at {root}', file=sys.stderr)


if __name__ == '__main__':
    try:
        main()
    except (RuntimeError, OSError, ValueError, subprocess.SubprocessError) as error:
        print(f'Realm adoption proof failed: {error}', file=sys.stderr)
        sys.exit(1)
