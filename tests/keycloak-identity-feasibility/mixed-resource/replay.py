"""Local, synthetic mixed-resource proof. No published ports for PostgreSQL."""
import argparse
from contextlib import contextmanager
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import secrets
import shutil
import socket
import subprocess
import tempfile
import time

HERE = Path(__file__).resolve().parent
OBSERVE = runpy.run_path(str(HERE.parent / 'managed-seed-readback.py'))['observe']
BROWSER = HERE / 'host/bin/browser'
HOST = HERE / 'host/bin/Release/net10.0/MixedHost.dll'
INSTRUMENTED = HERE / 'host/bin/StopControl/net10.0/ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests.dll'
ENDPOINT = 'unix://' + str(Path.home() / '.docker/run/docker.sock')


CONTROLS = {
    'fail': ('ASKEYC031', 'DatabaseMigration'),
    'timeout': ('ASKEYC032', 'DatabaseMigration'),
    'cancel': ('ASKEYC032', 'AppHost'),
    'seed-failure': ('ASKEYC031', 'RequiredSeed'),
    'map-failure': ('ASKEYC031', 'RequiredSeed'),
    'worker-drift': ('ASKEYC031', 'DatabaseMigration'),
    'seed-drift': ('ASKEYC031', 'RequiredSeed'),
}


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def ports():
    with socket.socket() as identity, socket.socket() as web:
        for listener in (identity, web):
            listener.bind(('127.0.0.1', 0))
        return identity.getsockname()[1], web.getsockname()[1]


def docker(*args):
    result = subprocess.run(['docker', '--host', ENDPOINT, *args], capture_output=True, timeout=10)
    require(result.returncode == 0, 'Docker operation failed: ' + args[0])
    return result.stdout.decode().strip()


def wait_for(child, path, seconds=180):
    deadline = time.monotonic() + seconds
    while not path.is_file():
        require(child.poll() is None, f'host exited before {path.name}')
        require(time.monotonic() < deadline, f'timed out before {path.name}')
        time.sleep(.1)


def read_owner(child, case):
    path = case / 'owner'
    wait_for(child, path)
    owner = path.read_bytes()
    require(re.fullmatch(rb'[0-9a-f]{32}', owner), 'invalid owner')
    return owner.decode('ascii')


def checkpoint(child, state, name, owner):
    path = state / name
    wait_for(child, path)
    require(path.read_bytes() == owner.encode('ascii'), 'checkpoint belongs to another run')


def release(state, name, unchanged):
    path = state / name
    pending = path.with_suffix('.pending')
    with pending.open('xb') as stream:
        stream.write(b'unchanged' if unchanged else b'drift')
    pending.rename(path)


def require_absent(owner, role):
    name = f'appsurface-owned-{owner}-{role}'
    require(not docker('ps', '-aq', '--filter', f'name=^/{name}$'), f'unexpected {role} launch')


def verify_launch_intents(case, owner):
    # The successful observed case proves the same recorder sees web intent when web is allowed.
    evidence = json.loads((case / 'launch-intents.json').read_text())
    expected = ['migration-intent']
    if case.name == 'observed':
        expected.append('real-web-intent')
    require(evidence == {'OwnerId': owner, 'Intents': expected}, 'unexpected launch intent or missing witness')


class Proof:
    def __init__(self):
        self.root = Path(tempfile.mkdtemp(prefix='mixed-', dir=HERE / 'host/bin')).resolve()
        print(f'Proof directory {self.root}', flush=True)
        self.volume = 'i1007-' + secrets.token_hex(12)
        self.secrets = {key: secrets.token_hex(24) for key in ('Admin', 'User', 'Client', 'Database', 'Reader')}
        self.keycloak, self.web = ports()
        self.volumes = {}
        self.daemon = docker('info', '--format', '{{.ID}}')
        existing = docker('volume', 'ls', '--format', '{{.Name}}').splitlines()
        require(self.daemon and self.volume not in existing and self.volume + '-pg' not in existing,
                'expected a fresh pair of fixture volumes')
        self.subject = None
        self.creator = None

    def launch(self, name, recover=None):
        case = self.root / name
        case.mkdir()
        data = dict(Root=str(self.root), Case=str(case), Payload=str(HERE),
                    Volume=self.volume, KeycloakPort=self.keycloak, WebPort=self.web,
                    Scenario=name, CreatorOwnerId=self.creator, RecoverOwner=recover, **(self.secrets if recover is None else {}))
        env = dict(os.environ, DOTNET_ENVIRONMENT='Testing', DOCKER_HOST=ENDPOINT,
                   ASPIRE_ALLOW_UNSECURED_TRANSPORT='true')
        with (case / 'host.log').open('wb') as log:
            host = INSTRUMENTED if name in CONTROLS or name in ('observed', 'uncertain') else HOST
            child = subprocess.Popen(['dotnet', host], cwd=case, env=env, stdin=subprocess.PIPE,
                                     stdout=log, stderr=subprocess.STDOUT)
        child.stdin.write(json.dumps(data).encode())
        child.stdin.close()
        return child, case

    def finish(self, child, case, code):
        # The timeout control can still owe the entire migration deadline plus the shared stop budget.
        status = child.wait(timeout=75 if case.name == 'timeout' else 45)
        output = (case / 'host.log').read_text()
        self.check_private(output)
        result = json.loads((case / 'result.json').read_text())
        print(case.name, result, flush=True)
        require(result['Code'] == code and status == result['ExitCode'] == int(code != 'Completed'),
                'unexpected host result')
        require(result['StopSeconds'] < 30, 'shutdown exceeded the shared deadline')
        require(result['ActiveRetained'] == (code == 'ASKEYC034'), 'unexpected owner retention')
        run = self.root / 'runs' / result['OwnerId']
        if case.name == 'observed':
            require((case / 'preclean').is_file(), 'independent pre-clean inventory missing')
        if (run / 'state/migration-entered').exists() and code != 'ASKEYC034':
            require(not list(run.glob('private-*')) and not list((self.root / 'leases').glob('*/active.json'))
                    and not docker('ps', '-aq', '--filter', 'volume=' + self.volume + '-pg')
                    and not docker('ps', '-aq', '--filter', 'label=appsurface.run=' + result['OwnerId']),
                    'incomplete cleanup after shutdown')
        return result

    def reject(self):
        child, case = self.launch('reject')
        result = self.finish(child, case, 'ASKEYC028')
        require(not result['ActiveRetained'] and not (self.root / 'runs').exists()
                and not (self.root / 'leases').exists(), 'rejection was too late')


    def inventory(self, owner):
        names = [self.volume, self.volume + '-pg', 'mixed-socket-' + owner]
        observed = json.loads(docker('volume', 'inspect', *names))
        require(len(observed) == len(names), "incomplete volume inventory")
        for name, metadata in zip(names, observed):
            require(metadata['Name'] == name and metadata['Driver'] == 'local'
                    and self.volumes.setdefault(name, metadata) == metadata, 'volume changed')
        expected = f'v1:{self.volume}:{self.volume}-pg:school_portal:{self.creator}'
        require(observed[1]['Labels'].get('appsurface.postgres') == expected, 'unexpected database binding')
        (self.root / 'inventory.json').write_text(json.dumps(self.volumes))

    @contextmanager
    def cleanup_lease(self):
        # Use the same daemon/volume key and nonblocking native lock as SupervisedVolumeLease.
        key = hashlib.sha256((self.daemon + '\n' + self.volume).encode()).hexdigest()
        directory = self.root / 'leases' / key
        lock = directory / 'owner.lock'
        with os.fdopen(os.open(lock, os.O_RDWR | os.O_NOFOLLOW), 'r+b') as held:
            fcntl.flock(held, fcntl.LOCK_EX | fcntl.LOCK_NB)

            def verify():
                require(os.path.samestat(os.fstat(held.fileno()), lock.lstat())
                        and not os.path.lexists(directory / 'active.json')
                        and self.daemon == docker('info', '--format', '{{.ID}}'), 'uncertain owner or daemon')

            verify()
            yield verify

    def cleanup(self):
        if not self.volumes:
            return
        with self.cleanup_lease() as verify:
            for name, original in self.volumes.items():
                require(not docker('ps', '-aq', '--filter', 'volume=' + name)
                        and json.loads(docker('volume', 'inspect', name)) == [original], 'attached or changed volume')
            verify()
            docker('volume', 'rm', *self.volumes)

    def blocked(self, name, code):
        child, case = self.launch(name)
        result = self.finish(child, case, code)
        require(not (self.root / 'runs' / result['OwnerId']).exists() and not list(case.glob('phase-*')),
                'contender staged resources')

    def recover(self, owner, run):
        active, = (self.root / 'leases').glob('*/active.json')
        original = active.read_bytes()
        marker = json.loads(original)
        require(marker['Schema'] == 5 and marker['Postgres']['Name'] == self.volume + '-pg'
                and marker['OwnerId'] == owner and marker['VolumeName'] == self.volume
                and (run / 'private-reader/password').is_file(), 'recovery owner mismatch')
        ids = [item['Id'] for item in marker['Containers']]
        deadline = time.monotonic() + 30
        while True:
            inventory = json.loads(docker('inspect', *ids))
            stopped = all(item['State']['Status'] == 'exited' and item['State']['Pid'] == 0
                          and item['Config']['Labels']['appsurface.run'] == owner for item in inventory)
            detached = not docker('ps', '-aq', '--filter', 'volume=' + self.volume + '-pg')
            require(time.monotonic() < deadline, 'unconfirmed stop after owner loss')
            if stopped and detached:
                break
            time.sleep(.2)
        self.blocked('blocked-' + owner, 'ASKEYC029')
        require(active.read_bytes() == original, 'marker changed during contention')
        self.inventory(owner)
        child, case = self.launch('recover-' + owner, recover=owner)
        require(child.wait(timeout=35) == 0 and not active.exists()
                and 'workloads_started=false' in (case / 'host.log').read_text(), 'guarded recovery failed')
        with self.cleanup_lease() as verify:
            self.inventory(owner)
            require((run / 'private-reader/password').is_file(), 'recovery unexpectedly removed private state')
            # Recovery only clears the marker. The harness owns these verified, stopped synthetic fixtures.
            verify()
            docker('rm', *ids)
            for directory in run.glob('private-*'):
                verify()
                shutil.rmtree(directory)

    def browser(self, case, run, subject, engine):
        config = json.loads((run / 'public/config.json').read_text())
        config.update(CertificatePath=str(run / 'public/server.crt'), ExpectedSubject=subject)
        public = case / 'public.json'
        public.write_text(json.dumps(config))
        private = case / 'browser-private.json'
        private.write_text(json.dumps(dict(Username='seeded-user', UserPassword=self.secrets['User'])))
        (case / 'browser').mkdir()
        try:
            result = subprocess.run(['node', BROWSER / 'supervised-browser.mjs', public, private, engine,
                                     case / 'browser'], timeout=70, capture_output=True)
        finally:
            private.unlink()
        receipt = json.loads((case / 'browser/receipt.json').read_text())
        require(result.returncode == 0 and receipt['status'] == 'passed' and receipt['resourcesClosed'],
                'Chromium proof failed at ' + receipt['stage'])

    def verify_public(self, run, owner):
        ids = docker('ps', '-aq', '--no-trunc', '--filter', 'label=appsurface.run=' + owner).split()
        inventory = json.loads(docker('inspect', *ids, 'mixed-pg-' + owner))
        for container in inventory:
            settings = container['Config']
            self.check_private(json.dumps([settings['Cmd'], settings['Env'], container['Args']]))
        self.check_private((run / 'public/config.json').read_text())
        pg = inventory[-1]
        require('POSTGRES_DB=school_portal' in pg['Config']['Env'], 'wrong application database')
        require(not pg['HostConfig']['PortBindings'] and pg['State']['Health']['Status'] == 'healthy',
                'database is exposed or unhealthy')
        require(docker('exec', pg['Id'], 'sh', '-c', 'pg_isready -h 127.0.0.1 > /dev/null; echo $?') == '2',
                'PostgreSQL accepts TCP')
        by_name = {item['Name']: item for item in inventory}
        for role in ('migration', 'identity-seed', 'subject-map', 'real-web'):
            item = by_name[f'/appsurface-owned-{owner}-{role}']
            if role != 'real-web':
                state = item['State']
                require((state['Status'], state['Pid'], state['ExitCode']) == ('exited', 0, 0),
                        'finite workload did not complete')
            mounts = {m['Destination']: m for m in item['Mounts']}
            if role == 'identity-seed':
                require('/var/run/postgresql' not in mounts, 'identity seed received database socket')
            else:
                require('PGDATABASE=school_portal' in item['Config']['Env'], 'wrong database consumer')
                sock = mounts['/var/run/postgresql']
                require(sock['Name'] == 'mixed-socket-' + owner and not sock['RW'], 'wrong socket grant')
            if role == 'real-web':
                require('/proof/private' not in mounts and not mounts['/proof/database']['RW'],
                        'web received privileged bindings')

    def check_private(self, text):
        require(not any(value in text for value in self.secrets.values()), 'private input leaked')

    def exercise(self, name, engine=None):
        child, case = self.launch(name)
        try:
            owner = read_owner(child, case)
            run = self.root / 'runs' / owner
            state = run / 'state'
            checkpoint(child, state, 'migration-entered', owner)
            self.creator = self.creator or owner
            self.inventory(owner)
            certificate = run / 'public/server.crt'
            require(json.loads((state / 'worker-result.json').read_text())['result']['Ready'] is True,
                    'missing realm readiness')
            require_absent(owner, 'identity-seed')
            before = OBSERVE(self.keycloak, certificate, self.secrets['Admin'])
            require(before['client']['publicClient'] is False, 'client must be confidential')
            release(state, 'worker-read.release', name != 'worker-drift')
            if name in ('timeout', 'cancel'):
                wait_for(child, state / 'sql-wait', seconds=10)
                if name == 'cancel':
                    child.terminate()
            if name not in CONTROLS or name == 'seed-drift':
                checkpoint(child, state, 'mapping-completed', owner)
                checkpoint(child, state, 'migration-completed', owner)
                after = OBSERVE(self.keycloak, certificate, self.secrets['Admin'], seed=True)
                subject = after.pop('seed')['id']
                require(before == after and subject and self.subject in (None, subject), 'managed drift or subject changed')
                self.subject = subject
                require_absent(owner, 'real-web')
                release(state, 'seed-read.release', name != 'seed-drift')
            if name in CONTROLS:
                code, phase = CONTROLS[name]
                result = self.finish(child, case, code)
                require(result['OwnerId'] == owner, 'unexpected result owner')
                verify_launch_intents(case, owner)
                require(f'First failure phase: {phase}.' in (case / 'host.log').read_text(), 'wrong failure phase')
                require(not (case / 'phase-ready').exists(), 'web crossed failed gate')
                if name == 'seed-failure':
                    receipt = json.loads((state / 'seed-result.json').read_text())
                    require(receipt['code'] == 'InjectedRequiredSeedFailure' and not receipt['createdOrPreserved']
                            and receipt['expectedRunId'] == owner, 'missing injected seed failure')
                    require(not (state / 'mapping-completed').exists(), 'mapping crossed failed seed')
                elif name == 'map-failure':
                    require((state / 'map-failed').is_file(), 'missing injected mapping failure')
                elif name != 'seed-drift':
                    require(not (state / 'seed-result.json').exists(), 'seed crossed failed gate')
                if name == 'fail':
                    require((state / 'sql-failed').read_text() == '22012', 'missing injected SQL error')
                return
            wait_for(child, case / 'phase-ready')
            self.verify_public(run, owner)
            if name == 'loss':
                self.blocked('contender', 'ASKEYC028')
                child.kill()
                require(child.wait(timeout=5) < 0, 'AppHost loss injection failed')
                self.recover(owner, run)
                return
            if engine and name not in ('observed', 'uncertain'):
                self.browser(case, run, subject, engine)
            child.terminate()
            self.finish(child, case, 'ASKEYC034' if name == 'uncertain' else 'Completed')
            if name == 'observed':
                verify_launch_intents(case, owner)
            if name == 'uncertain':
                self.recover(owner, run)
        finally:
            if child.poll() is None:
                child.terminate()
                child.wait(timeout=40)


if __name__ == '__main__':
    os.umask(0o077)
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('scenario', choices=['reject', 'fresh', 'restart', 'loss', 'uncertain', 'observed', 'controls', 'all',
                                             *CONTROLS])
    parser.add_argument('--engine', type=Path)
    args = parser.parse_args()
    proof = Proof()
    if args.engine:
        shutil.copyfile(HERE.parent / 'supervised-browser.mjs', BROWSER / 'supervised-browser.mjs')
    groups = {'restart': ['fresh', 'restart'], 'controls': list(CONTROLS), 'loss': ['loss', 'recovered'],
              'all': ['reject', 'fresh', 'restart', *CONTROLS, 'observed', 'uncertain', 'loss', 'recovered']}
    for scenario in groups.get(args.scenario, [args.scenario]):
        if scenario == 'reject':
            proof.reject()
        else:
            proof.exercise(scenario, args.engine)
    proof.cleanup()
