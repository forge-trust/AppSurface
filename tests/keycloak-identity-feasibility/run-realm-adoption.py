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
TMPFS = 'rw,mode=0700,uid=1000,size=256m'
# The shell reads three NUL-terminated fields. No generated value enters Docker's configuration.
START = """umask 077
IFS= read -r -d '' password
IFS= read -r -d '' key
IFS= read -r -d '' cert
[[ -n "$key" && -n "$cert" ]]
printf '%s' "$key" > /tmp/server.key
printf '%s' "$cert" > /tmp/server.crt
if [[ -n "$password" ]]; then
    export KC_BOOTSTRAP_ADMIN_USERNAME=proof-admin
    export KC_BOOTSTRAP_ADMIN_PASSWORD="$password"
fi
exec /opt/keycloak/bin/kc.sh "$@" </dev/null
"""


def prepare_inputs(root):
    """Keep credentials and the private key in memory. Only the public TLS pin goes to the host directory."""
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        port = listener.getsockname()[1]
    inputs = dict(port=port, adminPassword=secrets.token_hex(32), clientSecret=secrets.token_hex(32),
                  brokerSecret=secrets.token_hex(32), userPassword=secrets.token_hex(32))
    # Supply our own configuration without default_keyfile so macOS LibreSSL emits the key on stdout.
    key = subprocess.run(['/usr/bin/openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes',
                          '-config', '/dev/stdin', '-subj', '/CN=localhost', '-addext',
                          'subjectAltName=DNS:localhost', '-days', '1', '-out', str(root / 'server.crt')],
                         input=b'[req]\ndistinguished_name=req_dn\n[req_dn]\n',
                         check=True, capture_output=True, timeout=15).stdout
    if not key.startswith(b'-----BEGIN ') or b'PRIVATE KEY-----' not in key:
        raise RuntimeError('OpenSSL did not supply the in-memory TLS key')
    return inputs, key


class DockerFixture:
    """Bind every operation to the local daemon and the exact resources created by this run."""

    def __init__(self, root, port):
        self.certificate = root / 'server.crt'
        self.port = port
        self.command = ['-euc', START, 'realm-adoption', 'start-dev', '--http-enabled=false',
                        f'--https-port={port}', f'--hostname=https://localhost:{port}',
                        '--https-certificate-file=/tmp/server.crt', '--https-certificate-key-file=/tmp/server.key']
        self.attachment = None
        self.owner = uuid.uuid4().hex
        self.volume = 'appsurface-realm-adoption-' + self.owner
        self.name = self.volume
        self.volume_attempted = False
        self.volume_identity = None
        self.container_attempted = False
        self.container = None
        self.stop_deadline = None
        self.marker = root / 'active.json'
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
        if (item.get('Id') != self.container or item.get('Name') != '/' + self.name
                or item.get('Image') != self.image_id or config.get('Image') != IMAGE
                or (config.get('Labels') or {}).get(OWNER_LABEL) != self.owner
                or host.get('Privileged') is not False or host.get('RestartPolicy', {}).get('Name') != 'no'
                or 'ALL' not in (host.get('CapDrop') or [])
                or host.get('PortBindings') != {f'{self.port}/tcp': [{'HostIp': '127.0.0.1', 'HostPort': str(self.port)}]}
                or config.get('User') != '1000' or config.get('OpenStdin') is not True or config.get('Tty') is not False
                or config.get('Entrypoint') != ['/bin/bash'] or config.get('Cmd') != self.command
                or host.get('Tmpfs') != {'/tmp': TMPFS} or host.get('LogConfig', {}).get('Type') != 'none'
                or len(mounts) != 1 or len(volume) != 1):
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
                          '--interactive', '--log-driver=none', '--tmpfs', f'/tmp:{TMPFS}',
                          '--env', 'JAVA_OPTS_KC_HEAP=-Xms128m -Xmx512m',
                          '--mount', f'type=volume,source={self.volume},target={DATA}',
                          '--entrypoint', '/bin/bash', IMAGE, *self.command)
        identifier = result.stdout.strip()
        if not is_full_container_id(identifier):
            raise RuntimeError('container creation outcome is unconfirmed')
        self.container = identifier
        self.save()
        self.inspect_container()

    def start(self, key, bootstrap=''):
        """Attach only to the verified container. Restarts reuse the existing administrator."""
        self.require_marker()
        if not is_stopped_container_state(self.inspect_container()):
            raise RuntimeError('container is not definitely stopped before start')
        self.stop_deadline = None
        self.attachment = subprocess.Popen([*self.prefix, 'start', '--attach', '--interactive', self.container],
                                           env=self.env, stdin=subprocess.PIPE, stdout=subprocess.DEVNULL,
                                           stderr=subprocess.DEVNULL)
        with self.attachment.stdin as pipe:
            pipe.write(b'\0'.join((bootstrap.encode(), key, self.certificate.read_bytes(), b'')))
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.load_verify_locations(cafile=str(self.certificate))
        deadline = time.monotonic() + 180
        while time.monotonic() < deadline:
            if self.attachment.poll() is not None:
                raise RuntimeError('container attachment exited during startup')
            connection = http.client.HTTPSConnection('localhost', self.port, context=context, timeout=3)
            try:
                connection.request('GET', '/realms/master/.well-known/openid-configuration')
                with connection.getresponse() as response:
                    ready = response.status == 200
            except ssl.SSLCertVerificationError:
                raise RuntimeError('Keycloak TLS certificate verification failed') from None
            except (OSError, http.client.HTTPException):
                # The listener may refuse or close connections while Keycloak initializes.
                ready = False
            finally:
                connection.close()
            if ready:
                if self.inspect_container().get('Running') is not True:
                    raise RuntimeError('container did not start')
                return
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
        if self.attachment is not None:
            self.attachment.wait(timeout=stop_time_remaining(deadline, maximum=8))
            self.attachment = None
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


def send_inputs(listener, process, deadline, inputs):
    """Admit a single reader and stop listening before sending any credentials."""
    listener.settimeout(0.5)
    while process.poll() is None and time.monotonic() < deadline:
        try:
            connection, _ = listener.accept()
        except socket.timeout:
            # Discovery may still be in progress. Check for an early testhost exit before retrying.
            continue
        with connection:
            listener.close()
            connection.settimeout(5)
            connection.sendall(json.dumps(inputs).encode())
        return
    raise RuntimeError('testhost did not request its private inputs')


def run_test(root, inputs, env):
    """Serve one phase over a private Unix socket. VSTest does not forward the driver's stdin."""
    command = ['dotnet', 'test', 'Auth/ForgeTrust.AppSurface.Auth.Keycloak.Tests', '--no-build',
               '--filter', 'FullyQualifiedName~RealmAdoptionLiveTests']
    deadline = time.monotonic() + 300
    endpoint = root / 'in.sock'
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as listener:
        # The kernel limits socket addresses in bytes. Avoid including a long checkout prefix.
        listener.bind(os.path.relpath(endpoint))
        listener.listen(1)
        with subprocess.Popen(command, cwd=REPO, env=env, stdin=subprocess.DEVNULL,
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as process:
            try:
                send_inputs(listener, process, deadline, inputs)
                endpoint.unlink()
                return process.wait(timeout=max(0, deadline - time.monotonic()))
            finally:
                if process.poll() is None:
                    process.kill()


def run_phase(root, phase, inputs):
    marker = root / (phase + '.passed')
    if marker.exists():
        raise RuntimeError(f'{phase} marker already exists')
    env = dict(os.environ, APPSURFACE_ADOPTION_ROOT=str(root), APPSURFACE_ADOPTION_PHASE=phase,
               DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
               DOTNET_GENERATE_ASPNET_CERTIFICATE='false')
    exit_code = run_test(root, inputs, env)
    # Only the allowlisted readback shape and completion marker cross the diagnostic boundary.
    if phase == 'fresh-google' and (root / 'google-shape.txt').is_file():
        fields = (root / 'google-shape.txt').read_text().splitlines()
        shape = r'(?:absent|null|canonical|override)(?:,(?:absent|null|canonical|override)){4}'
        if (len(fields) == 4 and fields[0] in ('Ready', 'ReadbackMismatch')
                and fields[1] in ('ready', 'effective-readback')
                and all(re.fullmatch(shape, field) for field in fields[2:])):
            code, stage, listed, direct = fields
            print(f'ordinary Google {code} at {stage}. list={listed} direct={direct}', flush=True)
    if exit_code or not marker.is_file() or marker.is_symlink() or marker.read_text() != 'passed':
        raise RuntimeError(f'{phase} failed or did not publish its marker (exit {exit_code}); output suppressed')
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
        inputs, key = prepare_inputs(root)
        fixture = DockerFixture(root, inputs['port'])
        removable = False
        try:
            fixture.create()
            fixture.start(key, inputs['adminPassword'])
            if os.environ.get('APPSURFACE_FRESH_GOOGLE_ONLY') == '1':
                run_phase(root, 'fresh-google', inputs)
                return
            run_phase(root, 'prime', inputs)
            fixture.stop()
            fixture.start(key)
            run_phase(root, 'collisions', inputs)
            if os.environ.get('APPSURFACE_COLLISION_ONLY') != '1':
                run_phase(root, 'adopt', inputs)
                fixture.stop()
                fixture.start(key)
                run_phase(root, 'restart', inputs)
        finally:
            fixture.cleanup()
            removable = True
    finally:
        if removable:
            shutil.rmtree(root)
        else:
            print(f'Resources and ownership record retained for inspection at {root}', file=sys.stderr)


if __name__ == '__main__':
    try:
        main()
    except (RuntimeError, OSError, ValueError, subprocess.SubprocessError) as error:
        print(f'Realm adoption proof failed: {error}', file=sys.stderr)
        sys.exit(1)
