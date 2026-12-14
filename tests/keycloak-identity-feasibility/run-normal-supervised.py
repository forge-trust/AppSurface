#!/usr/bin/env python3
"""Qualify the normal public adapter caller, persistent restarts, contention and guarded recovery."""
import argparse
from dataclasses import dataclass, field
from enum import Enum
import fcntl
import importlib.util
import json
import math
import os
from pathlib import Path
import secrets
import shutil
import socket
import subprocess
import tempfile
import time
from typing import Callable, Literal, Optional, TextIO, Union
import urllib.request
import uuid

from replay_environment import (NORMAL_REPLAY_APPHOST_DLL, NORMAL_REPLAY_CLOSURE_DIRECTORIES,
                                NORMAL_REPLAY_RUN_PREFIX, NORMAL_REPLAY_VOLUME_PREFIX, JsonReceiptSnapshot,
                                docker_endpoint, dotnet_host,
                                is_full_container_id, is_stopped_container_state, is_stopped_process_census,
                                is_successful_preparation,
                                keycloak_fixture_image, parse_owned_container_inspect, read_json_receipt,
                                supervised_lease_directory, verify_empty_cache,
                                verify_prepared_closure)

_readback_spec = importlib.util.spec_from_file_location('managed_seed_readback', Path(__file__).with_name('managed-seed-readback.py'))
readback = importlib.util.module_from_spec(_readback_spec)
_readback_spec.loader.exec_module(readback)

_legacy_spec = importlib.util.spec_from_file_location('prime_legacy_volume', Path(__file__).with_name('prime-legacy-volume.py'))

class StartupOutcome(Enum):
    WEB_READY = 'web-ready'
    PREFLIGHT_REJECTED = 'preflight-rejected'
    MISSING_VOLUME = 'missing-volume'
    SEED_FAILED = 'seed-failed'
    DRIFT_REJECTED = 'drift-rejected'
    PUBLIC_INPUT_REJECTED = 'public-input-rejected'


@dataclass(frozen=True)
class CaseExpectation:
    """Expected startup boundary and host result for one replay case."""

    startup: StartupOutcome = StartupOutcome.WEB_READY
    exit_code: int = 0
    diagnostic: Optional[str] = None
    retains_owner: bool = False


@dataclass(frozen=True)
class AcceptanceProfile:
    """Select the consumer fixture, ordered scenarios, and optional acceptance controls."""

    scenarios: tuple[str, ...]
    fixture: Literal['neutral', 'skoolit']
    legacy_volume: Optional[Literal['generated', 'uid1000']] = None
    measure_cold_login: bool = False


@dataclass
class HostRun:
    """Owns one launched host process and its observed shutdown state."""

    case: Path
    inputs: dict
    process: subprocess.Popen
    log: TextIO
    stopped_observation: Optional[dict] = None
    seed_receipt: Optional[JsonReceiptSnapshot] = field(default=None, init=False)
    browser_run: Optional[dict] = field(default=None, init=False)
    stop_stage: Optional[str] = field(default=None, init=False)
    _stop_started_at: Optional[float] = field(default=None, init=False)

    def start_stop(self, now: float) -> bool:
        """Record the first observed stop start and report whether it started here."""
        if self._stop_started_at is not None:
            return False
        self._stop_started_at = now
        return True

    @property
    def stop_deadline(self) -> Optional[float]:
        """Return the deadline measured from the first stop start, if present."""
        started = self._stop_started_at
        return None if started is None else started + STOP_BOUND_SECONDS

    def stop_elapsed(self, now: float) -> Optional[float]:
        """Measure elapsed stop time for the replay receipt."""
        started = self._stop_started_at
        return None if started is None else now - started

    def receipt_fields(self, exit_code: Optional[int], result: object) -> dict:
        """Project observations shared by normal completion and failure shutdown."""
        fields = {'exit': exit_code, 'result': result, 'preclean': self.stopped_observation}
        if self.seed_receipt is not None:
            fields['seedReceiptSha256'] = self.seed_receipt.sha256
        if self.browser_run is not None:
            fields['browserHarness'] = self.browser_run
        return fields


DEFAULT_CASES = ('success', 'restart', 'public-secret', 'seed-failure', 'uncertain-stop')
STOP_BOUND_SECONDS = 30
BROWSER_WATCHDOG_SECONDS = 75
BROWSER_TERMINATE_GRACE_SECONDS = 10
BROWSER_KILL_GRACE_SECONDS = 1
POST_SEED_CASES = ('post-seed-clean', 'drift-client', 'drift-mapper', 'drift-broker')
LEGACY_VOLUME_CASES = ('legacy-missing', 'legacy-repeat', 'legacy-moved', 'legacy-explicit')
ACCEPTANCE_PROFILES = {
    'neutral': AcceptanceProfile(('neutral-fresh', 'neutral-repeat'), fixture='neutral'),
    'skoolit': AcceptanceProfile(
        ('skoolit-fresh', 'skoolit-repeat', 'skoolit-google', 'skoolit-google-removed',
         'skoolit-seed-failure', 'skoolit-google-id-only', 'skoolit-google-secret-only', 'skoolit-unapproved-issuer'),
        fixture='skoolit',
    ),
    'cold': AcceptanceProfile(('neutral-fresh',), fixture='neutral', measure_cold_login=True),
    'legacy': AcceptanceProfile(LEGACY_VOLUME_CASES, fixture='neutral', legacy_volume='generated'),
    'legacy-uid1000': AcceptanceProfile(LEGACY_VOLUME_CASES, fixture='neutral', legacy_volume='uid1000'),
    'tunnel': AcceptanceProfile(('skoolit-tunnel', 'skoolit-unapproved-issuer'), fixture='skoolit'),
}
MANAGED_READBACK_CASES = frozenset(POST_SEED_CASES).union(
    *(profile.scenarios for profile in ACCEPTANCE_PROFILES.values())
)
CASE_EXPECTATIONS = {
    'success': CaseExpectation(),
    'restart': CaseExpectation(),
    'public-secret': CaseExpectation(StartupOutcome.PUBLIC_INPUT_REJECTED, 1, 'ASKEYC028'),
    'seed-failure': CaseExpectation(StartupOutcome.SEED_FAILED, 1),
    'uncertain-stop': CaseExpectation(exit_code=1, retains_owner=True),
    'post-seed-clean': CaseExpectation(),
    'drift-client': CaseExpectation(StartupOutcome.DRIFT_REJECTED, 1, 'ASKEYC031'),
    'drift-mapper': CaseExpectation(StartupOutcome.DRIFT_REJECTED, 1, 'ASKEYC031'),
    'drift-broker': CaseExpectation(StartupOutcome.DRIFT_REJECTED, 1, 'ASKEYC031'),
    'neutral-fresh': CaseExpectation(),
    'neutral-repeat': CaseExpectation(),
    'skoolit-fresh': CaseExpectation(),
    'skoolit-repeat': CaseExpectation(),
    'skoolit-google': CaseExpectation(),
    'skoolit-google-removed': CaseExpectation(),
    'skoolit-seed-failure': CaseExpectation(StartupOutcome.SEED_FAILED, 1),
    'skoolit-google-id-only': CaseExpectation(StartupOutcome.PREFLIGHT_REJECTED, 44, 'ASKEYC027'),
    'skoolit-google-secret-only': CaseExpectation(StartupOutcome.PREFLIGHT_REJECTED, 44, 'ASKEYC027'),
    'skoolit-unapproved-issuer': CaseExpectation(StartupOutcome.PREFLIGHT_REJECTED, 44, 'ASKEYC001'),
    'legacy-missing': CaseExpectation(StartupOutcome.MISSING_VOLUME, 1, 'ASKEYC028'),
    'legacy-repeat': CaseExpectation(),
    'legacy-moved': CaseExpectation(StartupOutcome.MISSING_VOLUME, 1, 'ASKEYC028'),
    'legacy-explicit': CaseExpectation(),
    'skoolit-tunnel': CaseExpectation(),
}
KEYCLOAK_IMAGE = keycloak_fixture_image(tagged=False)
KEYCLOAK_IMAGE_TAGGED = keycloak_fixture_image(tagged=True)


def wait_for_browser_exit(process, deadline: float) -> Optional[int]:
    """Observe the harness exit within the given monotonic deadline."""
    try:
        return process.wait(timeout=max(0, deadline - time.monotonic()))
    except subprocess.TimeoutExpired:
        return None


def qualified_worker_reconciliation_seconds(envelope: dict) -> Optional[Union[int, float]]:
    """Select a qualified explicit or legacy worker reconciliation duration."""
    seconds = (envelope['reconciliationSeconds'] if 'reconciliationSeconds' in envelope
               else envelope.get('elapsedSeconds'))
    if type(seconds) not in (int, float) or not 0 < seconds < 30:
        return None
    return seconds


def has_aspire_free_references(envelope: dict) -> bool:
    """Require reference inventories from both the worker and the pure Keycloak library."""
    for field in ('workerReferences', 'pureReferences'):
        references = envelope.get(field)
        if not isinstance(references, list) or not references:
            return False
        if any(not isinstance(name, str) or not name.strip() or 'aspire.hosting' in name.casefold()
               for name in references):
            return False
    return True


def run_browser(browser_root: Path, case: Path, evidence: Path) -> dict:
    """Run the harness under one watchdog and preserve its available artifacts before validation."""
    output = case / 'browser'
    output.mkdir()
    args = [
        'node', str(browser_root / 'supervised-browser.mjs'), str(case / 'browser.json'),
        str(case / 'browser-private.json'),
        str(browser_root / 'engine/chrome-headless-shell-mac-arm64/chrome-headless-shell'), str(output),
    ]
    observation = {'pid': None, 'exit': None, 'timedOut': False, 'artifactsCopied': False}
    deadline = time.monotonic() + BROWSER_WATCHDOG_SECONDS
    kill_at = deadline - BROWSER_KILL_GRACE_SECONDS
    terminate_at = kill_at - BROWSER_TERMINATE_GRACE_SECONDS
    try:
        process = subprocess.Popen(args, cwd=browser_root, stdin=subprocess.DEVNULL,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        observation['pid'] = process.pid
        observation['exit'] = wait_for_browser_exit(process, terminate_at)
        if observation['exit'] is None:
            observation['timedOut'] = True
            # Let the Node signal handler close Chromium and the proxy before the final kill window.
            for send_signal, wait_until in ((process.terminate, kill_at), (process.kill, deadline)):
                try:
                    send_signal()
                except OSError as error:
                    observation['processError'] = type(error).__name__
                observation['exit'] = wait_for_browser_exit(process, wait_until)
                if observation['exit'] is not None:
                    break
    except OSError as error:
        observation['processError'] = type(error).__name__
    finally:
        try:
            shutil.copytree(output, evidence)
            observation['artifactsCopied'] = True
        except OSError as error:
            observation['artifactError'] = type(error).__name__
    return observation


def read_passing_browser_receipt(path: Path, *, cold: bool, tunnel: bool) -> Optional[dict]:
    """Read a copied schema-1 receipt and qualify the fields used by this replay mode."""
    try:
        receipt = json.loads(path.read_bytes())
    except (OSError, ValueError, RecursionError):
        return None
    if not isinstance(receipt, dict):
        return None
    schema = receipt.get('schema')
    if (type(schema) is not int or schema != 1
            or receipt.get('status') != 'passed' or receipt.get('resourcesClosed') is not True):
        return None
    if cold:
        seconds = receipt.get('loginVerifiedSeconds')
        if type(seconds) not in (int, float) or not 0 < seconds < math.inf:
            return None
    if tunnel:
        routes = receipt.get('localRoutes')
        if not isinstance(routes, list):
            return None
        for route in routes:
            if not isinstance(route, dict) or not all(
                    isinstance(route.get(field), str) for field in ('origin', 'transport', 'localAddress')):
                return None
    return receipt


def observe_copied_browser_processes(browser_root: Path) -> Optional[bool]:
    """Return whether the process census found no users of the copied browser tree."""
    try:
        census = subprocess.run(['/bin/ps', '-ax', '-o', 'command='], capture_output=True,
                                text=True, errors='replace', timeout=8)
    except (OSError, subprocess.TimeoutExpired):
        return None
    if census.returncode != 0:
        return None
    return not any(str(browser_root) in line for line in census.stdout.splitlines())


def public_input_rejected_before_publication(case, host_result, diagnostic):
    """Require screening to reject the same registered run before public config is written."""
    if not host_result or host_result.get('Code') != diagnostic:
        return False
    registration = case/'registration.json'
    if not registration.is_file():
        return False
    run_directory = json.loads(registration.read_text()).get('RunDirectory')
    observed_rejection = case/'lifecycle-public-input-rejected.json'
    return (bool(run_directory) and observed_rejection.is_file()
            and observed_rejection.read_text() == run_directory
            and Path(run_directory).is_dir()
            and not (Path(run_directory)/'public/config.json').exists())


def add_tunnel_theme_input(scenario, case, inputs):
    if scenario != 'skoolit-tunnel':
        return
    theme = case/'theme'
    css = theme/'login/resources/css/acceptance.css'
    css.parent.mkdir(parents=True)
    (theme/'login/theme.properties').write_text('parent=keycloak\nstyles=css/acceptance.css\n')
    css.write_text('/* issue888-theme-first */\n')
    inputs['ThemeDirectory'] = str(theme)
    inputs['ThemeImageReference'] = KEYCLOAK_IMAGE_TAGGED


def read_failure_host_result(path):
    """Read optional AppHost output without replacing the original driver failure."""
    try:
        return json.loads(path.read_text()), None
    except FileNotFoundError:
        return None, None
    except (OSError, ValueError) as error:
        return None, type(error).__name__


def read_active_marker_for_owner(active_marker: Path, *, owner_id: str, daemon_id: str, volume_name: str) -> dict:
    """Read the current marker and qualify its owner identity and container inventory."""
    try:
        marker = json.loads(active_marker.read_text())
    except (OSError, ValueError) as error:
        raise ValueError('active lease marker is unreadable') from error

    if not isinstance(marker, dict) or (marker.get('OwnerId'), marker.get('DaemonId'), marker.get('VolumeName')) != (
            owner_id, daemon_id, volume_name):
        raise ValueError('active lease marker identity differs from the live run')
    containers = marker.get('Containers')
    if not isinstance(containers, list) or any(not isinstance(resource, dict) for resource in containers):
        raise ValueError('active lease marker has an invalid container inventory')
    return marker


def observe_live_keycloak(active_marker, *, owner_id, daemon_id, volume_name, inspect_container):
    """Inspect the recorded live Keycloak container using Docker's JSON output."""
    marker = read_active_marker_for_owner(active_marker, owner_id=owner_id, daemon_id=daemon_id, volume_name=volume_name)
    keycloak_resources = [resource for resource in marker['Containers'] if resource.get('Role') == 'keycloak']
    if len(keycloak_resources) != 1:
        raise ValueError('active lease marker must record exactly one Keycloak container')
    container_id = keycloak_resources[0].get('Id')
    if not is_full_container_id(container_id):
        raise ValueError('active lease marker lacks a full Keycloak container ID')

    item = parse_owned_container_inspect(inspect_container(container_id), container_id=container_id, owner_id=owner_id)
    if item['State'].get('Running') is not True:
        raise ValueError('inspected Keycloak container is not running')
    return container_id, item


def verify_post_seed_readback(
    baseline: dict,
    observed: dict,
    receipt: JsonReceiptSnapshot,
    *,
    scenario: str,
    acceptance_realm: Optional[str],
    check: Callable[[str, bool], None],
) -> dict:
    """Validate the independent observation and bind its evidence to the same seed receipt used by the browser."""
    managed_state = observed.copy()
    seed = managed_state.pop('seed') if acceptance_realm is not None else None
    if seed is not None:
        check('independent-seeded-subject-readback',
              seed['id'] == receipt.value['expectedSubject'] and seed['username'] == 'seeded-user' and seed['enabled'])
        if acceptance_realm == 'skoolit':
            check('independent-skoolit-subject-schema-readback',
                  seed['applicationAttribute'] == [receipt.value['expectedAppSubject']]
                  and seed['applicationAttributeMultivalued'] is False
                  and seed['applicationAttributePermissions'] == {'view': ['admin'], 'edit': ['admin']})
    drift = CASE_EXPECTATIONS[scenario].startup is StartupOutcome.DRIFT_REJECTED
    expected = readback.expected_after(baseline, scenario)
    check('single-declared-change' if drift else 'managed-state-unchanged',
          managed_state == expected and (managed_state != baseline) == drift)
    return {'before': baseline, 'after': managed_state, 'seed': seed,
            'seedCode': receipt.value['code'], 'seedReceiptSha256': receipt.sha256}


def main():
    driver_started_at = time.time()
    driver_started = time.monotonic()
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--preparation',type=Path,required=True);p.add_argument('--evidence',type=Path,required=True)
    p.add_argument('--sdk', type=Path, help='Pinned SDK root, required for older preparation receipts')
    p.add_argument('--docker-endpoint', help='Qualified local Docker Unix endpoint')
    mode = p.add_mutually_exclusive_group()
    mode.add_argument('--pilot',action='store_true')
    mode.add_argument('--post-seed', choices=POST_SEED_CASES)
    mode.add_argument('--acceptance', choices=ACCEPTANCE_PROFILES)
    a=p.parse_args();os.umask(0o077)
    acceptance = ACCEPTANCE_PROFILES.get(a.acceptance)
    legacy_volume = acceptance.legacy_volume if acceptance else None
    historical_uid = legacy_volume == 'uid1000'
    legacy = legacy_volume is not None
    cold_login = acceptance.measure_cold_login if acceptance else False
    a.evidence.mkdir(parents=True,exist_ok=False)
    preparation = read_json_receipt(a.preparation)
    prepared = preparation.value
    if not is_successful_preparation(prepared):
        raise ValueError('normal preparation receipt must contain schema 1 and passed true')
    closure = Path(prepared['root'])
    dotnet = dotnet_host(a.sdk, prepared.get('sdk'))
    endpoint = docker_endpoint(a.docker_endpoint)
    fixture = acceptance.fixture if acceptance else 'sample'
    neutral = fixture == 'neutral'
    realm = 'appsurface-dev' if neutral else fixture
    client_id = 'appsurface-web' if neutral else fixture + '-web'
    callback = '/signin-appsurface-oidc' if neutral else '/signin-oidc'
    signed_out_callback = '/signout-callback-appsurface-oidc' if neutral else '/signout-callback-oidc'
    root = Path(tempfile.mkdtemp(prefix=NORMAL_REPLAY_RUN_PREFIX, dir='/private/tmp'))
    leases=root/'leases';leases.mkdir()
    nuget=root/'nuget';nuget.mkdir()
    volume = NORMAL_REPLAY_VOLUME_PREFIX + uuid.uuid4().hex
    docker=['docker','--host',endpoint]
    fixture_secrets = {name: secrets.token_urlsafe(32) for name in ('admin', 'client', 'user', 'broker')}
    cases=[];checks=[];fault=None
    children = []
    failure_shutdown = []
    bootstrap = None
    phase_times = {}
    legacy_project = moved_project = None
    for kind in NORMAL_REPLAY_CLOSURE_DIRECTORIES:
        verify_prepared_closure(closure/kind, prepared[kind+'Manifest'])
    verify_empty_cache(nuget)
    def check(name,value):
        checks.append({'name':name,'passed':bool(value)})
        if not value:raise AssertionError(name)
    def command(args,timeout=8,allowed=(0,),**options):
        r=subprocess.run(args,capture_output=True,text=True,timeout=timeout,**options)
        if r.returncode not in allowed:raise RuntimeError('tool unavailable: '+args[0])
        return r
    daemon=command(docker+['info','--format','{{.ID}}']).stdout.strip()
    lease_directory = supervised_lease_directory(leases, daemon, volume)
    def port():
        with socket.socket() as s:s.bind(('127.0.0.1',0));return s.getsockname()[1]
    def launch(scenario,expected=None, project=None, label=None):
        case=root/((label or scenario)+'-'+str(len(cases)));case.mkdir();private=case/'private';private.mkdir()
        for name, value in fixture_secrets.items():
            if not neutral or name != 'client': (private/name).write_text(value)
        inputs = {
            'LeaseRoot': str(leases), 'VolumeName': volume, 'KeycloakPort': port(), 'WebPort': port(),
            'Payload': str(closure / 'payload'), 'ExpectedOwner': expected, 'Scenario': scenario,
            'HoldForManagedReadback': scenario in MANAGED_READBACK_CASES,
        }
        if project is not None:
            inputs['ProjectDirectory'] = str(project)
        add_tunnel_theme_input(scenario, case, inputs)
        (case/'input.json').write_text(json.dumps(inputs))
        base_env = {key: os.environ[key] for key in ('PATH', 'HOME', 'TMPDIR', 'USER', 'LOGNAME') if key in os.environ}
        env=dict(base_env,DOTNET_ROOT=str(dotnet.parent),DOTNET_ENVIRONMENT='Testing',NUGET_PACKAGES=str(nuget),NUGET_HTTP_CACHE_PATH=str(root/'http'),NUGET_SCRATCH=str(root/'scratch'),
            DOCKER_HOST=endpoint,ASPIRE_ALLOW_UNSECURED_TRANSPORT='true',DOTNET_GENERATE_ASPNET_CERTIFICATE='false',DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
            DcpPublisher__CliPath=str(closure/'dcp/dcp'),DcpPublisher__ExtensionsPath=str(closure/'dcp'))
        if acceptance:
            env.update(DOTNET_HOST_TRACE='1', DOTNET_HOST_TRACEFILE=str(case/'host.trace'))
        log=(case/'host.log').open('x')
        proc = subprocess.Popen([dotnet, str(closure / 'host' / NORMAL_REPLAY_APPHOST_DLL), str(case), scenario],
                                cwd=closure / 'host', env=env, stdout=log, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
        host_run = HostRun(case, inputs, proc, log)
        children.append(host_run)
        return host_run
    def stop_time_remaining(deadline):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError('normal replay stop deadline exhausted')
        return remaining
    def release(path, value, *, deadline=None):
        if deadline is not None:
            stop_time_remaining(deadline)
        pending = path.with_suffix('.pending')
        pending.write_text(value)
        if deadline is not None:
            stop_time_remaining(deadline)
        pending.replace(path)
    def theme_mount_matches(mount, source):
        return mount.get('RW') is False and mount.get('Source') in (source, '/host_mnt'+source)
    def live_keycloak(registration, assertion):
        try:
            return observe_live_keycloak(
                lease_directory / 'active.json', owner_id=registration['OwnerId'], daemon_id=daemon,
                volume_name=volume,
                inspect_container=lambda container_id: command(docker + ['inspect', container_id]).stdout,
            )
        except ValueError:
            checks.append({'name': assertion, 'passed': False})
            raise
    def verify_acceptance_preclean_container(resource, inspected, *, run_directory, theme_directory, owner_fence_established):
        """Check the mounts and role-specific profile of one stopped acceptance container."""
        role = resource['Role']
        mounts = inspected.get('Mounts')
        if not isinstance(mounts, list) or any(
                not isinstance(mount, dict)
                or not all(isinstance(mount.get(field), str) for field in ('Type', 'Source', 'Destination'))
                for mount in mounts):
            raise ValueError('container inspect has an invalid mount inventory')

        def allowed_mount(mount):
            if mount['Type'] == 'volume':
                return mount.get('Name') == volume
            if mount['Type'] != 'bind':
                return False
            if role == 'keycloak' and theme_directory and mount['Destination'] == '/opt/keycloak/themes/acceptance':
                return theme_mount_matches(mount, theme_directory)
            return (Path(mount['Source']).is_relative_to(run_directory)
                    or mount['Source'] == '/var/lib/docker/volumes/' + volume + '/_data')

        check('preclean-no-checkout-mounts', all(allowed_mount(mount) for mount in mounts))
        if role == 'keycloak':
            check('pinned-keycloak-image', inspected['Config'].get('Image') in (KEYCLOAK_IMAGE, KEYCLOAK_IMAGE_TAGGED))
            if historical_uid and bootstrap:
                server_mount, = [mount for mount in mounts if mount['Destination'] == '/proof/server']
                check('recorded-historical-server-user-and-private-mount',
                      resource.get('HistoricalServerUser') and inspected['Config'].get('User') == '1000:0'
                      and server_mount.get('RW') is False
                      and Path(server_mount['Source']) == run_directory / 'private-server')
        elif historical_uid:
            check('server-inputs-not-mounted-in-other-workloads', all(
                not mount['Source'].endswith('/private-server') for mount in mounts))
        if role == 'anchor':
            check('owner-fence-established', owner_fence_established is True)
            check('anchor-private-mount-only-for-confidential',
                  any(mount['Destination'] == '/proof/private' for mount in mounts) != neutral)

    def observe_stopped_owner(host_run, deadline):
        """Return the stopped owner inventory after all preclean checks succeed."""
        def stopped_command(*args, allowed=(0,)):
            return command(docker + list(args), timeout=min(8, stop_time_remaining(deadline)), allowed=allowed)

        registration = json.loads((host_run.case / 'registration.json').read_text())
        run_directory = Path(registration['RunDirectory'])
        directory = lease_directory
        check('private-inputs-present-before-clean', any(run_directory.glob('private-*/*')))
        with (directory/'owner.lock').open('r+b') as contender:
            try:fcntl.flock(contender,fcntl.LOCK_EX|fcntl.LOCK_NB)
            except BlockingIOError:pass
            else:raise AssertionError('lease released before preclean')
        owner_id = registration['OwnerId']
        try:
            marker = read_active_marker_for_owner(
                directory / 'active.json', owner_id=owner_id, daemon_id=daemon, volume_name=volume,
            )
        except ValueError as error:
            checks.append({'name': 'preclean-exact-owner', 'passed': False})
            raise AssertionError('preclean-exact-owner') from error
        check('preclean-exact-owner', True)
        volume_identity = marker.get('Volume')
        root_identity = volume_identity.get('Root') if isinstance(volume_identity, dict) else None
        if (not isinstance(volume_identity, dict) or volume_identity.get('Name') != volume
                or not all(isinstance(volume_identity.get(field), str) and volume_identity[field].strip()
                           for field in ('CreatedAt', 'Mountpoint'))
                or not isinstance(root_identity, dict) or type(root_identity.get('Inode')) is not int
                or root_identity['Inode'] <= 0):
            raise ValueError('active lease marker lacks the stopped volume identity')
        stopped = []
        for resource in marker['Containers']:
            name = resource.get('Name')
            role = resource.get('Role')
            if (not isinstance(name, str) or not name.strip()
                    or not isinstance(role, str) or not role.strip() or 'Id' not in resource):
                raise ValueError('active lease marker has an incomplete container record')
            recorded_id = resource['Id']
            if recorded_id is not None and not is_full_container_id(recorded_id):
                raise ValueError('active lease marker has an invalid container ID')
            observed_id = stopped_command(
                'ps', '-aq', '--no-trunc', '--filter', 'name=^/' + name + '$'
            ).stdout.strip()
            if not observed_id:
                if recorded_id is not None or acceptance:
                    check('preclean-recorded-container-absent',
                          recorded_id is not None and not stopped_command(
                              'ps', '-aq', '--no-trunc', '--filter', 'id=' + recorded_id
                          ).stdout.strip())
                continue
            check('preclean-exact-id', is_full_container_id(observed_id)
                  and (recorded_id is None or recorded_id == observed_id))
            try:
                item = parse_owned_container_inspect(
                    stopped_command('inspect', observed_id).stdout, container_id=observed_id, owner_id=owner_id,
                )
            except ValueError:
                checks.append({'name': 'preclean-stopped-owned', 'passed': False})
                raise
            check('preclean-stopped-owned', is_stopped_container_state(item['State']))
            top = stopped_command('top', observed_id, allowed=(0, 1))
            check('preclean-stopped-census', is_stopped_process_census(top))
            if acceptance:
                verify_acceptance_preclean_container(
                    resource, item, run_directory=run_directory, theme_directory=host_run.inputs.get('ThemeDirectory'),
                    owner_fence_established=marker.get('OwnerFenceEstablished'),
                )
            stopped.append({'role': role, 'id': observed_id, 'pid': 0})
        owner_census = stopped_command(
            'ps', '-aq', '--no-trunc', '--filter', 'label=appsurface.run=' + owner_id,
        ).stdout.split()
        stopped_ids = {item['id'] for item in stopped}
        check('preclean-exact-owner-census', len(owner_census) == len(stopped_ids) == len(stopped)
              and set(owner_census) == stopped_ids)
        return {
            'leaseHeld': True, 'activeHeld': True, 'stopped': stopped, 'volumeIdentity': volume_identity,
        }

    def wait_for_host(host_run):
        host_run.stop_stage = 'wait-for-host'
        case = host_run.case
        limit = host_run.stop_deadline
        if limit is None:
            limit = time.monotonic() + 150
        while host_run.process.poll() is None:
            now = time.monotonic()
            if now >= limit:
                raise TimeoutError('owned host did not terminate')
            if host_run.stopped_observation is None and (case / 'preclean.ready').exists():
                # The AppHost independently bounds shutdowns it starts itself.
                host_run.start_stop(now)
                limit = min(limit, host_run.stop_deadline)
                host_run.stop_stage = 'observe-stopped'
                observation = observe_stopped_owner(host_run, limit)
                release(case / 'preclean.release', 'independently-observed-stopped', deadline=limit)
                host_run.stopped_observation = observation
                host_run.stop_stage = 'wait-for-host'
            delay = min(.05, limit - time.monotonic())
            if delay > 0:
                time.sleep(delay)
    def finish(host_run, expect):
        case = host_run.case
        wait_for_host(host_run)
        host_run.log.close()
        check('host-exit:'+case.name,host_run.process.returncode==expect)
        if (case / 'stop.request').exists():
            deadline = host_run.stop_deadline
            check('external-stop-under30:' + case.name, deadline is not None and time.monotonic() < deadline)
        text=(case/'host.log').read_text();safe=text
        for value in fixture_secrets.values():
            safe = safe.replace(value, '[REDACTED]')
        (a.evidence/(case.name+'.log')).write_text(safe);check('secret-free-host-log',safe==text)
        result=json.loads((case/'host-result.json').read_text()) if (case/'host-result.json').exists() else None
        if acceptance:
            trace = (case/'host.trace').read_text()
            check('host-probes-copied-closure', str(closure/'host') in trace)
            check('host-no-checkout-or-shared-cache-probes',
                  not any(hint in trace for hint in ('/.codex/worktrees/', '/.nuget/packages/', '/.config/developer-caches/')))
        if result:
            check('stop-under30:'+case.name,result['StopSeconds'] < STOP_BOUND_SECONDS)
            registration=json.loads((case/'registration.json').read_text())
            data=Path(registration['RunDirectory'])
            if result['ActiveRetained'] and data.exists():check('uncertain-inputs-retained',any(data.glob('private-*/*')))
            elif data.exists():check('private-inputs-cleaned',not any(data.glob('private-*/*')))
        entry = {'scenario': case.name, **host_run.receipt_fields(host_run.process.returncode, result)}
        cases.append(entry)
        return entry

    def assert_acceptance_declaration(baseline, inputs, scenario):
        client = baseline['client']
        ports = [inputs['WebPort']] if neutral else [inputs['WebPort'], 5000, 5055]
        origins = {f'http://{host}:{port}' for host in ('localhost', '127.0.0.1') for port in ports}
        if not neutral: origins.add('https://app-dev.getskoolit.com')
        check('fixture-mode-and-ids', baseline['realm']['realm'] == realm and client['clientId'] == client_id
              and client['publicClient'] == neutral)
        if scenario == 'skoolit-tunnel':
            check('theme-selected-by-real-keycloak', baseline['realm']['loginTheme'] == 'acceptance')
        check('exact-callback-origin-logout', set(client['redirectUris']) == {origin + callback for origin in origins}
              and set(client['logout'].split('##')) == {origin + signed_out_callback for origin in origins}
              and set(client['webOrigins']) == origins)
        check('no-alternate-client-grants', client['standardFlowEnabled'] is True
              and not any(client[key] for key in ('implicitFlowEnabled', 'directAccessGrantsEnabled', 'serviceAccountsEnabled')))
        if not neutral:
            subject = baseline['mappers']['skoolit app user id']
            provider = baseline['mappers']['skoolit identity provider alias']
            check('skoolit-exact-consumer-mappers',
                  subject['protocolMapper'] == 'oidc-usermodel-attribute-mapper'
                  and subject['config']['user.attribute'] == 'skoolit_app_user_id'
                  and subject['config']['claim.name'] == 'appsurface.subject_id'
                  and provider['protocolMapper'] == 'oidc-usersessionmodel-note-mapper'
                  and provider['config']['user.session.note'] == provider['config']['claim.name'] == 'identity_provider')
        brokers = baseline['brokers']
        if scenario == 'skoolit-google':
            google = brokers['google']
            check('google-configured-local-readback', google['providerId'] == 'google' and google['enabled']
                  and google['config']['clientId'] == 'synthetic-proof-client' and len(brokers) == 1)
            overrides = google['config'].get('managedEndpointOverridesSet')
            check('google-managed-endpoint-overrides-absent', isinstance(overrides, dict)
                  and all(overrides.get(key) is False for key in readback.MANAGED_GOOGLE_ENDPOINTS))
        else:
            check('google-absent-or-explicitly-removed', not brokers)

    def read_state(inputs, data, *, seed=False):
        return readback.observe(inputs['KeycloakPort'], data/'public/server.crt', fixture_secrets['admin'],
                                realm_name=realm, client_id=client_id, seed=seed,
                                legacy_users=legacy)

    def observe_worker_checkpoint(host_run, registration, data, scenario, timing, first_identity):
        """Qualify the worker and return the baseline, reconciliation duration, and first realm/client identity."""
        inputs = host_run.inputs
        envelope = json.loads((data / 'state/worker-result.json').read_text())
        worker = envelope['result']
        check('worker-ready-before-seed', worker['Ready'] is True
              and not (host_run.case / 'lifecycle-required-seed-intent.json').exists())
        baseline = read_state(inputs, data)
        check('effective-identities', baseline['realm']['id'] == worker['RealmId']
              and baseline['client']['id'] == worker['ClientInternalId'])
        if not acceptance:
            check('baseline-config', baseline['client']['publicClient'] is False
                  and baseline['client']['redirectUris'] == ['http://localhost:' + str(inputs['WebPort']) + '/signin-oidc']
                  and baseline['mappers']['managed-role']['config']['claim.value'] == 'viewer'
                  and baseline['brokers']['google']['enabled'] is True)
            return baseline, None, first_identity

        assert_acceptance_declaration(baseline, inputs, scenario)
        worker_seconds = qualified_worker_reconciliation_seconds(envelope)
        timing['reconciliation'] = {
            key: worker[key] for key in ('Writes', 'Readbacks', 'Retries', 'UnknownWrites')
        }
        check('worker-reconcile-under30', worker_seconds is not None)
        cases_identity = (baseline['realm']['id'], baseline['client']['id'])
        if first_identity is None:
            first_identity = cases_identity
        else:
            check('same-volume-realm-client-identities', first_identity == cases_identity)
        check('extracted-worker-only', all(item['location'].startswith(('/proof/code/', '/usr/share/dotnet/'))
              for item in envelope['assemblies']) and has_aspire_free_references(envelope))
        check('public-client-reference-absent' if neutral else 'confidential-client-reference-present',
              (data / 'state/client-reference.json').is_file() != neutral
              and (data / 'private-anchor/input.json').is_file() != neutral)
        if bootstrap:
            old = bootstrap['observedBeforeMigration']
            check('legacy-imported-realm-client-and-scaffold-users-preserved',
                  cases_identity == (old['realm']['id'], old['client']['id'])
                  and baseline['legacyUsers'] == old['legacyUsers'])
            if historical_uid:
                server, _ = live_keycloak(registration, 'exact-live-migrated-keycloak')
                check('exact-live-migrated-keycloak', True)
                actual = module.observe_data_ownership(
                    lambda *args: command(docker + list(args)).stdout.strip(), server)
                check('uid1000-volume-and-database-identity-preserved', actual == bootstrap['ownership'])
                check('private-host-run-ancestor', data.stat().st_mode & 0o077 == 0)
                timing['preservedOwnership'] = actual
        if scenario == 'skoolit-tunnel':
            admin = json.loads((data / 'private-worker/bindings.json').read_text())['BaseAddress']
            declaration = json.loads((data / 'public/desired.json').read_text())
            check('public-issuer-with-owned-loopback-admin-transport',
                  declaration['Authority'] == 'https://auth-dev.getskoolit.com/realms/skoolit'
                  and admin == f"https://localhost:{inputs['KeycloakPort']}/")
        return baseline, worker_seconds, first_identity

    def observe_seed_checkpoint(host_run, data, baseline, scenario, *, drift, timing, launch_time):
        """Save the receipt for browser and shutdown evidence, then verify and write the post-seed readback."""
        check('web-withheld-before-readback', not (host_run.case / 'lifecycle-real-web-intent.json').exists())
        seed_receipt = read_json_receipt(data / 'state/seed-result.json')
        host_run.seed_receipt = seed_receipt
        check('real-seed-completed',
              seed_receipt.value['code'] == ('FixtureDriftWritten' if drift else 'Seeded'))
        timing['seedCompleted'] = time.monotonic() - launch_time
        observed = read_state(host_run.inputs, data, seed=acceptance is not None)
        projection = json.dumps(verify_post_seed_readback(
            baseline, observed, seed_receipt, scenario=scenario,
            acceptance_realm=realm if acceptance else None, check=check,
        ), indent=2)
        check('secret-free-readback', not any(value in projection for value in fixture_secrets.values()))
        name = scenario + '-managed-readback.json' if acceptance else 'managed-readback.json'
        (a.evidence / name).write_text(projection + '\n')

    def theme_container(registration, inputs):
        native, item = live_keycloak(registration, 'theme-server-identity')
        check('theme-server-identity', item['Config'].get('Image') in (KEYCLOAK_IMAGE, KEYCLOAK_IMAGE_TAGGED))
        mount, = [mount for mount in item['Mounts'] if mount['Destination'] == '/opt/keycloak/themes/acceptance']
        check('theme-directory-mounted-read-only', theme_mount_matches(mount, inputs['ThemeDirectory']))
        return {'id': native, 'startedAt': item['State']['StartedAt']}

    def run_browser_proof(host_run, registration, timing, launch_time, first_subject):
        """Record the browser attempt before validating its receipt and assertions."""
        timing['webReady'] = time.monotonic() - launch_time
        inputs = host_run.inputs
        scenario = inputs['Scenario']
        tunnel = scenario == 'skoolit-tunnel'
        data = Path(registration['RunDirectory'])
        if host_run.seed_receipt is None:
            host_run.seed_receipt = read_json_receipt(data/'state/seed-result.json')
        subject = host_run.seed_receipt.value['expectedSubject']
        if first_subject is None:
            first_subject = subject
        else:
            check('persistent-subject-preserved', subject == first_subject)
        public = json.loads((data / 'public/config.json').read_text())
        public['CertificatePath'] = str(data / 'public/server.crt')
        public['ExpectedSubject'] = subject
        if tunnel:
            theme_before = theme_container(registration, inputs)
            css = Path(inputs['ThemeDirectory'])/'login/resources/css/acceptance.css'
            public['ThemeCssPath'] = str(css)
        (host_run.case / 'browser.json').write_text(json.dumps(public))
        (host_run.case / 'browser-private.json').write_text(json.dumps({
            'Username': 'seeded-user', 'UserPassword': fixture_secrets['user'],
        }))
        browser_evidence = a.evidence / (host_run.case.name + '-browser')
        timing['browserStarted'] = time.monotonic() - launch_time
        browser = host_run.browser_run = run_browser(closure / 'browser', host_run.case, browser_evidence)
        check('browser-within-watchdog', not browser['timedOut'])
        check('browser-exited-successfully', browser['exit'] == 0)
        check('browser-artifacts-copied', browser['artifactsCopied'])
        receipt = read_passing_browser_receipt(browser_evidence / 'receipt.json', cold=cold_login, tunnel=tunnel)
        check('real-oidc-browser:' + scenario, receipt is not None)
        timing['loginLogoutVerified'] = time.monotonic() - launch_time
        if cold_login:
            timing['loginVerified'] = timing['browserStarted'] + receipt['loginVerifiedSeconds']
            check('verified-first-login-timing',
                  0 < timing['workerCompleted'] <= timing['seedCompleted'] <= timing['webReady']
                  <= timing['browserStarted'] < timing['loginVerified'] < timing['loginLogoutVerified'])
            timing['firstLoginVerifiedUnix'] = driver_started_at + launch_time - driver_started + timing['loginVerified']
        if tunnel:
            theme_after = theme_container(registration, inputs)
            check('theme-changed-without-keycloak-restart', theme_before == theme_after
                  and css.read_text().strip() == '/* issue888-theme-second */')
            check('two-exact-public-origins-routed-to-loopback',
                  {route['origin'] for route in receipt['localRoutes'] if route['transport'] == 'CONNECT'}
                  == {'https://app-dev.getskoolit.com', 'https://auth-dev.getskoolit.com'}
                  and all(route['localAddress'] == '127.0.0.1' for route in receipt['localRoutes']))
            (a.evidence/'theme-container.json').write_text(json.dumps(
                {'before':theme_before,'after':theme_after,'readOnly':True}, indent=2)+'\n')
        if acceptance:
            browser['copiedProcessesAbsent'] = observe_copied_browser_processes(closure / 'browser')
            check('copied-browser-processes-absent', browser['copiedProcessesAbsent'] is True)
        return first_subject

    def discover_legacy(project, label, *, keep_import):
        host_run = launch('legacy-name', project=project, label=label)
        host_run.process.wait(timeout=15)
        host_run.log.close()
        check('historical-default-generated-volume', host_run.process.returncode == 0
              and not (host_run.case/'registration.json').exists())
        result = json.loads((host_run.case/'legacy-name.json').read_text())
        realm_file = Path(result['importPath'])
        check('historical-import-outside-checkout', realm_file.resolve().is_relative_to(host_run.case))
        if not keep_import:
            realm_file.unlink()
        return result['volume'], realm_file

    def absent(names):
        existing = set(command(docker+['volume', 'ls', '--format', '{{.Name}}']).stdout.splitlines())
        return existing.isdisjoint(names)
    try:
        first_subject = first_identity = first_volume = None
        if acceptance:
            scenarios = acceptance.scenarios
        elif a.post_seed:
            scenarios = (a.post_seed,)
        elif a.pilot:
            scenarios = ('success',)
        else:
            scenarios = DEFAULT_CASES
        if legacy:
            legacy_project = root/'original'
            moved_project = root/'moved'
            legacy_project.mkdir()
            moved_project.mkdir()
            volume, historical_import = discover_legacy(legacy_project, 'legacy-original-name', keep_import=True)
            moved_volume, _ = discover_legacy(moved_project, 'legacy-moved-name', keep_import=False)
            check('aspire-name-changes-on-move', volume != moved_volume)
            check('exact-proof-volume-names-absent-at-start', absent({volume, moved_volume}))
            lease_directory = supervised_lease_directory(leases, daemon, volume)
        for scenario in scenarios:
            launch_time = time.monotonic()
            timing = {}
            expected_case = CASE_EXPECTATIONS[scenario]
            expect_web = expected_case.startup is StartupOutcome.WEB_READY
            marker_before = (lease_directory/'active.json').exists()
            project = moved_project if scenario == 'legacy-moved' else legacy_project
            host_run=launch(scenario, project=project)
            case=host_run.case
            inputs=host_run.inputs
            if expected_case.startup is StartupOutcome.MISSING_VOLUME:
                result = finish(host_run, expected_case.exit_code)
                registration = json.loads((case/'registration.json').read_text())
                missing = volume if scenario == 'legacy-missing' else moved_volume
                missing_lease = supervised_lease_directory(leases, daemon, missing)
                check('missing-generated-name-does-not-create-or-stage',
                      absent({missing}) and result['result']['Code'] == expected_case.diagnostic
                      and not result['result']['ActiveRetained'] and result['preclean'] is None
                      and not missing_lease.exists() and not Path(registration['RunDirectory']).exists()
                      and not list(case.glob('lifecycle-*')))
                if scenario == 'legacy-missing':
                    check('missing-volume-leaves-no-lease-artifacts', not list(leases.iterdir()))
                    module = importlib.util.module_from_spec(_legacy_spec)
                    _legacy_spec.loader.exec_module(module)
                    bootstrap = module.prime(docker, root, closure, volume, uuid.uuid4().hex, historical_import,
                                             port(), fixture_secrets['admin'], lambda p, cert, password: readback.observe(
                                                 p, cert, password, realm_name=realm, client_id=client_id, legacy_users=True),
                                             historical_uid=historical_uid)
                    check('legacy-bootstrap-stopped-before-clean', bootstrap['activeCleared']
                          and bootstrap['stopSeconds'] < 30)
                    (a.evidence/'legacy-bootstrap.json').write_text(json.dumps(bootstrap, indent=2)+'\n')
                continue
            if expected_case.startup is StartupOutcome.PREFLIGHT_REJECTED:
                result = finish(host_run, expected_case.exit_code)
                check('pregraph-binding-or-issuer-rejection',
                      json.loads((case/'registration-rejection.json').read_text())['Code'] == expected_case.diagnostic
                      and not (case/'registration.json').exists() and not list(case.glob('lifecycle-*'))
                      and not marker_before and not (lease_directory/'active.json').exists())
                check('pregraph-no-preclean-needed', result['result'] is None and result['preclean'] is None)
                continue
            deadline=time.monotonic()+160
            web=False;registration=None
            baseline = rejection_started = None
            post_seed_verified = False
            worker_seconds = None
            needs_readback = inputs['HoldForManagedReadback']
            drift = expected_case.startup is StartupOutcome.DRIFT_REJECTED
            while host_run.process.poll() is None:
                if acceptance and 'keycloakStarted' not in timing and (case/'lifecycle-keycloak-started.json').exists():
                    timing['keycloakStarted'] = time.monotonic() - launch_time
                if (case/'registration.json').exists() and registration is None:
                    registration=json.loads((case/'registration.json').read_text());check('registration-effect-free',registration['staged'] is False)
                if (case/'preclean.ready').exists():break
                if needs_readback and registration:
                    data = Path(registration['RunDirectory'])
                    if baseline is None and (case / 'lifecycle-worker-completed.json').exists():
                        timing['workerCompleted'] = time.monotonic() - launch_time
                        baseline, worker_seconds, first_identity = observe_worker_checkpoint(
                            host_run, registration, data, scenario, timing, first_identity,
                        )
                        release(case / 'worker-completed.release', 'unchanged')
                    if not post_seed_verified and (case / 'lifecycle-seeds-completed.json').exists():
                        observe_seed_checkpoint(
                            host_run, data, baseline, scenario,
                            drift=drift, timing=timing, launch_time=launch_time,
                        )
                        if drift:
                            rejection_started = time.monotonic()
                        release(case / 'seeds-completed.release', 'drift' if drift else 'unchanged')
                        post_seed_verified = True
                if expect_web and registration and (not needs_readback or post_seed_verified):
                    try:
                        with urllib.request.urlopen('http://localhost:'+str(inputs['WebPort'])+'/state',timeout=1) as response:state=json.load(response)
                        if state['authenticated'] is False:web=True;break
                    except Exception:pass
                if time.monotonic()>deadline:raise TimeoutError('normal supervised startup')
                time.sleep(.1)
            if expect_web:
                if not web:
                    finish(host_run,1)
                check('real-web-started:'+scenario,web)
                first_subject = run_browser_proof(host_run, registration, timing, launch_time, first_subject)
                if scenario in ('legacy-repeat', 'legacy-explicit'):
                    opposite = 'legacy-explicit' if scenario == 'legacy-repeat' else 'legacy-repeat'
                    active = lease_directory/'active.json'
                    marker = active.read_bytes()
                    contender = launch(opposite, project=legacy_project, label=opposite+'-contender')
                    blocked = finish(contender, 1)
                    contending_run = json.loads((contender.case/'registration.json').read_text())['RunDirectory']
                    check('legacy-and-explicit-share-the-owner-lease',
                          not Path(contending_run).exists() and not list(contender.case.glob('lifecycle-*'))
                          and not blocked['result']['ActiveRetained'] and blocked['preclean'] is None
                          and active.read_bytes() == marker)
                # Same physical volume, separate AppHost. It must fail without reaching bootstrap or web effects.
                if scenario=='success' and not a.pilot:
                    other=launch('contention');finish(other,1)
                    check('contender-did-not-stage',not Path(json.loads((other.case/'registration.json').read_text())['RunDirectory']).exists())
                    live=launch('recover-live',registration['OwnerId']);finish(live,33)
                    check('live-recovery-did-not-build-graph',not (live.case/'registration.json').exists())
                host_run.start_stop(time.monotonic())
                (case/'stop.request').write_text('stop')
            result=finish(host_run,expected_case.exit_code)
            if expected_case.startup is StartupOutcome.PUBLIC_INPUT_REJECTED:
                check('public-secret-rejected-before-publication',
                      public_input_rejected_before_publication(case, result['result'], expected_case.diagnostic))
            if expected_case.startup is StartupOutcome.SEED_FAILED:
                data = Path(registration['RunDirectory']) if registration else None
                seed_path = data/'state/seed-result.json' if data else None
                seed = json.loads(seed_path.read_text()) if seed_path and seed_path.is_file() else {}
                check('required-seed-ran-and-failed',
                      (case/'lifecycle-required-seed-intent.json').exists()
                      and not (case/'lifecycle-seeds-completed.json').exists()
                      and seed.get('createdOrPreserved') is False
                      and seed.get('code') == 'InjectedRequiredSeedFailure')
                check('required-seed-failure-withholds-web',
                      not (case/'lifecycle-real-web-intent.json').exists())
            if acceptance:
                result['reconciliationSeconds'] = worker_seconds
                phase_times[scenario] = timing
                check('owned-stop-verified-before-clean', result['preclean'] is not None and not result['result']['ActiveRetained']
                      and not (lease_directory/'active.json').exists())
                volume_identity = result['preclean']['volumeIdentity']
                if first_volume is None: first_volume = volume_identity
                check('same-physical-volume-incarnation', volume_identity is not None and first_volume == volume_identity)
                if historical_uid:
                    check('same-as-primed-volume', volume_identity['Name'] == bootstrap['volume']
                          and volume_identity['CreatedAt'] == bootstrap['createdAt']
                          and volume_identity['Root']['Inode'] == bootstrap['ownership']['root']['inode'])
            if drift:
                check('post-seed-rejection-latched', rejection_started is not None and post_seed_verified
                      and result['result']['Code'] == expected_case.diagnostic and result['preclean'] is not None)
                check('drift-rejection-under30', time.monotonic() - rejection_started < 30)
                check('web-never-launched', not (case/'lifecycle-real-web-intent.json').exists())
            if a.post_seed:
                check('post-seed-observation-complete', baseline is not None and post_seed_verified)
            if expected_case.retains_owner:
                check('uncertain-stop-retains-active',result['result']['ActiveRetained'])
                owner=registration['OwnerId']
                other=launch('blocked-restart');finish(other,1)
                check('blocked-restart-did-not-stage',not Path(json.loads((other.case/'registration.json').read_text())['RunDirectory']).exists())
                for recovery,expected in [('recover-wrong',uuid.uuid4().hex),('recover-correct',owner),('recover-stale',owner)]:
                    recovery_run=launch(recovery,expected)
                    finish(recovery_run,0 if recovery=='recover-correct' else 33)
        check('runtime-cache-empty',not any(nuget.iterdir()))
        for kind in NORMAL_REPLAY_CLOSURE_DIRECTORIES:
            assertion = 'unchanged-' + kind + '-closure'
            try:
                verify_prepared_closure(closure/kind, prepared[kind+'Manifest'])
            except (OSError, ValueError):
                checks.append({'name': assertion, 'passed': False})
                raise
            check(assertion, True)
    except Exception as error:fault=type(error).__name__+': '+str(error)[:140]
    finally:
        reported_cases = {entry['scenario'] for entry in cases}
        for host_run in children:
            was_running = host_run.process.poll() is None
            stop_error = None
            if was_running:
                # Keep the deadline of a stop already in progress. Signal only when starting a stop here.
                host_run.stop_stage = 'signal-host'
                try:
                    if host_run.start_stop(time.monotonic()):
                        host_run.process.terminate()
                    wait_for_host(host_run)
                except (OSError, ValueError, AssertionError, RuntimeError, subprocess.TimeoutExpired) as error:
                    stop_error = {'stage': host_run.stop_stage, 'type': type(error).__name__}
            host_run.log.close()
            if not was_running and host_run.case.name in reported_cases:
                continue
            stop_seconds = host_run.stop_elapsed(time.monotonic()) if was_running else None
            result, result_error = read_failure_host_result(host_run.case / 'host-result.json')
            if (stop_seconds is None and host_run.stopped_observation is None and result is None
                    and result_error is None and stop_error is None and host_run.browser_run is None):
                continue
            exit_code = host_run.process.poll()
            if host_run.browser_run is not None and 'copiedProcessesAbsent' not in host_run.browser_run:
                host_run.browser_run['copiedProcessesAbsent'] = observe_copied_browser_processes(closure / 'browser')
            entry = {
                'case': host_run.case.name, 'seconds': stop_seconds,
                **host_run.receipt_fields(exit_code, result),
            }
            if stop_error is not None:
                entry['stopError'] = stop_error
            if result_error is not None:
                entry['resultReadError'] = result_error
            failure_shutdown.append(entry)
    receipt={'schema':1,'passed':fault is None,'fault':fault,'cases':cases,'assertions':checks,'root':str(root),'volume':volume,'daemon':daemon,'dockerEndpoint':endpoint,'preparationSha256':preparation.sha256}
    if acceptance:
        receipt.update(fixture=a.acceptance,driverDirectory=str(Path(__file__).resolve().parent),
                       preparationPath=str(a.preparation.resolve()),closurePath=str(closure),phaseTimes=phase_times)
    if bootstrap:
        receipt['legacyBootstrap'] = {key:bootstrap[key] for key in ('volume','label','createdAt','activeCleared')}
    if failure_shutdown:
        receipt['driverFailureShutdown'] = failure_shutdown
    (a.evidence/'receipt.json').write_text(json.dumps(receipt,indent=2)+'\n');print(json.dumps({'passed':receipt['passed'],'fault':fault,'cases':len(cases),'checks':len(checks)}))
    return 0 if fault is None else 1

if __name__=='__main__':raise SystemExit(main())
