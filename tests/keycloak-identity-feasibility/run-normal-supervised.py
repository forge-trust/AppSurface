#!/usr/bin/env python3
"""Qualify the normal public adapter caller, persistent restarts, contention and guarded recovery."""
import argparse
from contextlib import contextmanager
from dataclasses import dataclass, field
from enum import Enum
from functools import partial
import fcntl
import hashlib
from http.client import HTTPException
import importlib.util
import json
import math
import os
from pathlib import Path
import secrets
from select import PIPE_BUF
import shutil
import socket
import subprocess
import tempfile
import time
from types import ModuleType
from typing import BinaryIO, Callable, Iterator, Literal, Optional, TextIO, Union
import urllib.request
import uuid

from replay_environment import (NORMAL_REPLAY_APPHOST_DLL, NORMAL_REPLAY_CLOSURE_DIRECTORIES,
                                NORMAL_REPLAY_RUN_PREFIX, NORMAL_REPLAY_VOLUME_PREFIX, STOP_BOUND_SECONDS,
                                JsonReceiptSnapshot,
                                classify_run_bind_source, docker_endpoint, dotnet_host,
                                is_full_container_id, is_stopped_container_state, is_stopped_process_census,
                                is_successful_preparation,
                                keycloak_fixture_image, parse_owned_container_inspect, publish_bytes_exclusive, read_json_receipt,
                                qualified_volume_mountpoint,
                                stop_deadline_expired, stop_time_remaining as shared_stop_time_remaining,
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
class LegacyCasePlan:
    """Select the lease, initial priming, and contention proof for a legacy case."""

    use_moved_volume: bool = False
    prime_volume: bool = False
    contender: Optional[str] = None


@dataclass(frozen=True)
class CaseExpectation:
    """Expected startup, host result, and proof controls for one replay case."""

    startup: StartupOutcome = StartupOutcome.WEB_READY
    exit_code: int = 0
    diagnostic: Optional[str] = None
    retains_owner: bool = False
    tunnel_proof: bool = False
    legacy: LegacyCasePlan = LegacyCasePlan()


@dataclass(frozen=True)
class AcceptanceProfile:
    """Select the consumer fixture, ordered scenarios, and optional acceptance controls."""

    scenarios: tuple[str, ...]
    fixture: Literal['neutral', 'skoolit']
    legacy_volume: Optional[Literal['generated', 'uid1000']] = None
    measure_cold_login: bool = False


@dataclass(frozen=True)
class FixtureIdentity:
    """Expected realm and browser client settings for the selected replay fixture."""

    realm: str
    client_id: str
    callback_path: str
    signed_out_callback_path: str
    public_client: bool


@dataclass(frozen=True)
class LeaseTarget:
    """The expected physical volume and daemon-qualified lease directory for a launch."""

    lease_root: Path
    daemon_id: str
    volume_name: str

    @property
    def directory(self) -> Path:
        """Resolve the lease directory from this launch's daemon and physical volume."""
        return supervised_lease_directory(self.lease_root, self.daemon_id, self.volume_name)


@dataclass(frozen=True)
class TunnelTheme:
    """Bind staged stylesheet bytes to the browser edit and final driver observation."""

    stylesheet: Path
    initial_marker: str
    edited_marker: str

    def browser_input(self) -> dict[str, str]:
        """Project the public stylesheet declaration for the copied browser harness."""
        return {'CssPath': str(self.stylesheet), 'InitialMarker': self.initial_marker,
                'EditedMarker': self.edited_marker}


@dataclass(frozen=True)
class PrecleanAcceptance:
    """Capture the mount and server identity expectations for one acceptance launch."""

    confidential_client: bool
    historical_uid: bool
    require_historical_server_user: bool
    theme_directory: Optional[str]


@dataclass(frozen=True)
class LegacyBootstrap:
    """Keep the loaded legacy helper with the result of its priming operation."""

    helper: ModuleType
    result: dict


@dataclass
class HostRun:
    """Owns a launched host, its lease target, and its observed shutdown state."""

    case: Path
    inputs: dict
    process: subprocess.Popen
    log: TextIO
    lease: LeaseTarget
    expectation: CaseExpectation = CaseExpectation()
    theme: Optional[TunnelTheme] = None
    preclean_acceptance: Optional[PrecleanAcceptance] = None
    stopped_observation: Optional[dict] = None
    seed_receipt: Optional[JsonReceiptSnapshot] = field(default=None, init=False)
    managed_sha256: Optional[str] = field(default=None, init=False)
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
        if self.managed_sha256 is not None:
            fields['managedSha256'] = self.managed_sha256
        if self.browser_run is not None:
            fields['browserHarness'] = self.browser_run
        return fields


@dataclass(frozen=True)
class StartupObservation:
    """Record what startup established before the scenario proceeds to browser checks or shutdown."""

    registration: Optional[dict]
    web_ready: bool
    baseline: Optional[dict]
    post_seed_verified: bool
    rejection_started: Optional[float]
    worker_seconds: Optional[float]
    first_identity: Optional[tuple[str, str]]


DEFAULT_CASES = ('success', 'restart', 'public-secret', 'seed-failure', 'uncertain-stop')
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
    'legacy-missing': CaseExpectation(StartupOutcome.MISSING_VOLUME, 1, 'ASKEYC028',
                                      legacy=LegacyCasePlan(prime_volume=True)),
    'legacy-repeat': CaseExpectation(legacy=LegacyCasePlan(contender='legacy-explicit')),
    'legacy-moved': CaseExpectation(StartupOutcome.MISSING_VOLUME, 1, 'ASKEYC028',
                                    legacy=LegacyCasePlan(use_moved_volume=True)),
    'legacy-explicit': CaseExpectation(legacy=LegacyCasePlan(contender='legacy-repeat')),
    'skoolit-tunnel': CaseExpectation(tunnel_proof=True),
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


def has_no_aspire_hosting_references(envelope: dict) -> bool:
    """Require direct reference inventories without Aspire.Hosting names in either assembly."""
    for field in ('workerReferences', 'pureReferences'):
        references = envelope.get(field)
        if not isinstance(references, list) or not references:
            return False
        if any(not isinstance(name, str) or not name.strip() or 'aspire.hosting' in name.casefold()
               for name in references):
            return False
    return True


@contextmanager
def private_json_input(values: dict[str, str]) -> Iterator[BinaryIO]:
    """Stage a bounded fixture input in an anonymous pipe before spawning its sole reader."""
    payload = json.dumps(values).encode('utf-8')
    if len(payload) > PIPE_BUF:
        raise ValueError('fixture credential input exceeds the pipe budget')
    read_fd, write_fd = os.pipe()
    with os.fdopen(read_fd, 'rb') as reader:
        with os.fdopen(write_fd, 'wb') as writer:
            writer.write(payload)
        yield reader


def run_browser(browser_root: Path, case: Path, evidence: Path, browser_input: dict[str, str]) -> dict:
    """Run the harness under one watchdog and preserve its available artifacts before validation."""
    output = case / 'browser'
    output.mkdir()
    args = [
        'node', str(browser_root / 'supervised-browser.mjs'), str(case / 'browser.json'),
        '/dev/stdin',
        str(browser_root / 'engine/chrome-headless-shell-mac-arm64/chrome-headless-shell'), str(output),
    ]
    observation = {'pid': None, 'exit': None, 'timedOut': False, 'artifactsCopied': False}
    deadline = time.monotonic() + BROWSER_WATCHDOG_SECONDS
    kill_at = deadline - BROWSER_KILL_GRACE_SECONDS
    terminate_at = kill_at - BROWSER_TERMINATE_GRACE_SECONDS
    try:
        with private_json_input(browser_input) as stdin:
            process = subprocess.Popen(args, cwd=browser_root, stdin=stdin,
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


def read_passing_browser_receipt(path: Path, *, cold: bool, tunnel: bool, harness=None) -> Optional[dict]:
    """Read a copied schema-1 receipt and qualify the fields used by this replay mode."""
    try:
        snapshot = read_json_receipt(path)
        receipt = snapshot.value
        if harness is not None:
            harness['receiptSha256'] = snapshot.sha256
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


def check_acceptance_host_trace(
    trace: str, host_directory: Path, dotnet: Path, check: Callable[[str, bool], None],
) -> None:
    """Require the staged AppHost and qualify the pinned .NET host's recorded probes and search paths."""
    host_directory = host_directory.resolve()
    sdk = dotnet.parent.resolve()
    allowed = (host_directory, sdk / 'host', sdk / 'shared')
    separators = {
        'APP_CONTEXT_BASE_DIRECTORY': None,
        'APP_CONTEXT_DEPS_FILES': ';',
        'APP_PATHS': os.pathsep,
        'FX_DEPS_FILE': None,
        'NATIVE_DLL_SEARCH_DIRECTORIES': os.pathsep,
        'PLATFORM_RESOURCE_ROOTS': os.pathsep,
        'PROBING_DIRECTORIES': os.pathsep,
        'TRUSTED_PLATFORM_ASSEMBLIES': os.pathsep,
    }
    properties = {}
    probe_paths = set()
    launches = set()
    for line in trace.splitlines():
        line = line.lstrip()
        if line.startswith('Property '):
            name, _, value = line.removeprefix('Property ').partition(' = ')
            if name in separators:
                separator = separators[name]
                paths = {Path(p) for p in (value.split(separator) if separator else (value,)) if p}
                properties.setdefault(name, set()).update(paths)
                probe_paths.update(paths)
        elif line.startswith(('probe type=', 'Using probe config:')) and 'dir=[' in line:
            probe_paths.add(Path(line.partition('dir=[')[2].rpartition(']')[0]))
        elif line.startswith('Probed ') and "'" in line:
            probe_paths.add(Path(line.partition("'")[2].rpartition("'")[0]))
        elif line.startswith(('Additional probe dir: ', 'Skipped file existence check: ')):
            probe_paths.add(Path(line.split(': ', 1)[1]))
        elif line.startswith('Adding tpa entry: '):
            probe_paths.add(Path(line.removeprefix('Adding tpa entry: ').partition(', AssemblyVersion:')[0]))
        elif line.startswith('Launch host: '):
            runner, app_separator, remainder = line.removeprefix('Launch host: ').partition(', app: ')
            application, argument_separator, _ = remainder.partition(', argc: ')
            if app_separator and argument_separator:
                launches.add((Path(runner), Path(application)))

    check('host-probes-copied-closure',
          properties.get('APP_CONTEXT_BASE_DIRECTORY') == {host_directory}
          and launches == {(sdk / 'dotnet', host_directory / NORMAL_REPLAY_APPHOST_DLL)})
    # Check containment before resolving links so foreign paths never need to be accessed.
    check('host-no-checkout-or-shared-cache-probes',
          'PROBING_DIRECTORIES' in properties and bool(properties.get('TRUSTED_PLATFORM_ASSEMBLIES'))
          and all(path.is_absolute() and '..' not in path.parts
                  and any(path.is_relative_to(root) and path.resolve().is_relative_to(root) for root in allowed)
                  for path in probe_paths))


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


def add_tunnel_theme_input(expectation: CaseExpectation, case: Path, inputs: dict) -> Optional[TunnelTheme]:
    """Stage the tunnel stylesheet and declare its read-only mount for the AppHost."""
    if not expectation.tunnel_proof:
        return None
    directory = case / 'theme'
    resources = directory / 'login/resources'
    theme = TunnelTheme(resources / 'css/acceptance.css', 'issue888-theme-first', 'issue888-theme-second')
    theme.stylesheet.parent.mkdir(parents=True)
    relative_stylesheet = theme.stylesheet.relative_to(resources).as_posix()
    (directory / 'login/theme.properties').write_text(f'parent=keycloak\nstyles={relative_stylesheet}\n')
    theme.stylesheet.write_text(f'/* {theme.initial_marker} */\n')
    inputs['ThemeDirectory'] = str(directory)
    inputs['ThemeImageReference'] = KEYCLOAK_IMAGE_TAGGED
    return theme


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


def record_check(checks: list[dict], name: str, value: bool) -> None:
    """Record the assertion outcome before raising on failure."""
    checks.append({'name': name, 'passed': bool(value)})
    if not value:
        raise AssertionError(name)


def theme_mount_matches(mount: dict, source: str) -> bool:
    """Match the launch's theme directory in native and Docker Desktop path forms."""
    return mount.get('RW') is False and mount.get('Source') in (source, '/host_mnt' + source)


def verify_acceptance_preclean_container(
    resource: dict,
    inspected: dict,
    expectations: PrecleanAcceptance,
    *,
    run_directory: Path,
    owner_fence_established: object,
    volume_name: str,
    volume_mountpoint: str,
    check: Callable[[str, bool], None],
) -> None:
    """Check the mounts and role-specific profile of one stopped acceptance container."""
    role = resource['Role']
    theme_directory = expectations.theme_directory
    mounts = inspected.get('Mounts')
    if not isinstance(mounts, list) or any(
            not isinstance(mount, dict)
            or not all(isinstance(mount.get(field), str) for field in ('Type', 'Source', 'Destination'))
            for mount in mounts):
        raise ValueError('container inspect has an invalid mount inventory')

    def allowed_mount(mount):
        if mount['Type'] == 'volume':
            return mount.get('Name') == volume_name
        if mount['Type'] != 'bind':
            return False
        if role == 'keycloak' and theme_directory and mount['Destination'] == '/opt/keycloak/themes/acceptance':
            return theme_mount_matches(mount, theme_directory)
        return classify_run_bind_source(mount['Source'], run_directory, volume_mountpoint) is not None

    check('preclean-no-checkout-mounts', all(allowed_mount(mount) for mount in mounts))
    if role == 'keycloak':
        check('pinned-keycloak-image', inspected['Config'].get('Image') in (KEYCLOAK_IMAGE, KEYCLOAK_IMAGE_TAGGED))
        if expectations.require_historical_server_user:
            server_mount, = [mount for mount in mounts if mount['Destination'] == '/proof/server']
            check('recorded-historical-server-user-and-private-mount',
                  resource.get('HistoricalServerUser') and inspected['Config'].get('User') == '1000:0'
                  and server_mount.get('RW') is False
                  and Path(server_mount['Source']) == run_directory / 'private-server')
    elif expectations.historical_uid:
        check('server-inputs-not-mounted-in-other-workloads', all(
            not mount['Source'].endswith('/private-server') for mount in mounts))
    if role == 'anchor':
        check('owner-fence-established', owner_fence_established is True)
        check('anchor-private-mount-only-for-confidential',
              any(mount['Destination'] == '/proof/private' for mount in mounts) == expectations.confidential_client)


def observe_stopped_owner(
    host_run: HostRun,
    *,
    stopped_command: Callable[..., subprocess.CompletedProcess[str]],
    checks: list[dict],
) -> dict:
    """Verify one host's launch-time lease and stopped inventory before cleanup release.

    The caller supplies a command bounded by the host's remaining stop time. A recorded
    ID is always checked for absence when available. Acceptance uses the launch's policy
    to require recorded IDs for absent containers and verify the inspected profiles.
    """
    check = partial(record_check, checks)
    acceptance = host_run.preclean_acceptance
    registration = json.loads((host_run.case / 'registration.json').read_text())
    run_directory = Path(registration['RunDirectory'])
    directory = host_run.lease.directory
    volume_name = host_run.lease.volume_name
    check('private-inputs-present-before-clean', any(run_directory.glob('private-*/*')))
    with (directory / 'owner.lock').open('r+b') as contender:
        try:
            fcntl.flock(contender, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            pass
        else:
            raise AssertionError('lease released before preclean')
    owner_id = registration['OwnerId']
    try:
        marker = read_active_marker_for_owner(
            directory / 'active.json', owner_id=owner_id, daemon_id=host_run.lease.daemon_id,
            volume_name=volume_name,
        )
    except ValueError as error:
        checks.append({'name': 'preclean-exact-owner', 'passed': False})
        raise AssertionError('preclean-exact-owner') from error
    check('preclean-exact-owner', True)
    volume_identity = marker.get('Volume')
    root_identity = volume_identity.get('Root') if isinstance(volume_identity, dict) else None
    if (not isinstance(volume_identity, dict) or volume_identity.get('Name') != volume_name
            or not isinstance(root_identity, dict) or type(root_identity.get('Inode')) is not int
            or root_identity['Inode'] <= 0):
        raise ValueError('active lease marker lacks the stopped volume identity')
    volume_mountpoint = qualified_volume_mountpoint(volume_identity, volume_name)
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
            if recorded_id is not None or acceptance is not None:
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
        if acceptance is not None:
            verify_acceptance_preclean_container(
                resource, item, acceptance, run_directory=run_directory,
                owner_fence_established=marker.get('OwnerFenceEstablished'), volume_name=volume_name,
                volume_mountpoint=volume_mountpoint, check=check,
            )
        record = {'role': role, 'id': observed_id, 'pid': 0}
        if 'Image' in item:
            record['imageId'] = item['Image']
        stopped.append(record)
    owner_census = stopped_command(
        'ps', '-aq', '--no-trunc', '--filter', 'label=appsurface.run=' + owner_id,
    ).stdout.split()
    stopped_ids = {item['id'] for item in stopped}
    check('preclean-exact-owner-census', len(owner_census) == len(stopped_ids) == len(stopped)
          and set(owner_census) == stopped_ids)
    return {
        'leaseHeld': True, 'activeHeld': True, 'stopped': stopped, 'volumeIdentity': volume_identity,
    }


def check_google_broker(brokers: dict, check: Callable[[str, bool], None], *, phase: Literal['before', 'after']) -> None:
    """Check the built-in provider at each pause and record only a bounded issuer category."""
    google = brokers.get('google')
    check('google-configured-local-readback', isinstance(google, dict) and len(brokers) == 1
          and google.get('providerId') == 'google' and isinstance(google.get('enabled'), bool)
          and (phase == 'after' or google['enabled'])
          and isinstance(google.get('config'), dict) and google['config'].get('clientId') == 'synthetic-proof-client')
    config = google['config']
    issuer = config.get('googleIssuerState')
    if issuer not in ('omitted', 'canonical') or google.get('directIssuerState') != issuer:
        issuer = 'invalid'
    check(f'google-issuer-{phase}-{issuer}', issuer != 'invalid')
    overrides = config.get('managedEndpointOverridesSet')
    check('google-managed-endpoint-overrides-absent', isinstance(overrides, dict)
          and set(overrides) == set(readback.MANAGED_GOOGLE_ENDPOINTS)
          and all(value is False for value in overrides.values()))


def assert_acceptance_declaration(
    baseline: dict,
    *,
    identity: FixtureIdentity,
    web_port: int,
    scenario: str,
    expectation: CaseExpectation,
    check: Callable[[str, bool], None],
) -> None:
    """Check the real worker's observed declaration against the selected acceptance fixture."""
    client = baseline['client']
    ports = [web_port] if identity.public_client else [web_port, 5000, 5055]
    origins = {f'http://{host}:{port}' for host in ('localhost', '127.0.0.1') for port in ports}
    if not identity.public_client:
        origins.add('https://app-dev.getskoolit.com')
    check('fixture-mode-and-ids', baseline['realm']['realm'] == identity.realm and client['clientId'] == identity.client_id
          and client['publicClient'] is identity.public_client)
    if expectation.tunnel_proof:
        check('theme-selected-by-real-keycloak', baseline['realm']['loginTheme'] == 'acceptance')
    check('exact-callback-origin-logout',
          sorted(client['redirectUris']) == sorted(origin + identity.callback_path for origin in origins)
          and sorted(client['logout'].split('##')) == sorted(
              origin + identity.signed_out_callback_path for origin in origins)
          and sorted(client['webOrigins']) == sorted(origins))
    check('no-alternate-client-grants', client['standardFlowEnabled'] is True
          and all(client[key] is False
                  for key in ('implicitFlowEnabled', 'directAccessGrantsEnabled', 'serviceAccountsEnabled')))
    if not identity.public_client:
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
        check_google_broker(brokers, check, phase='before')
    else:
        check('google-absent-or-explicitly-removed', not brokers)


def verify_post_seed_readback(
    baseline: dict,
    observed: dict,
    receipt: JsonReceiptSnapshot,
    *,
    scenario: str,
    drift: bool,
    acceptance_realm: Optional[str],
    check: Callable[[str, bool], None],
) -> dict:
    """Validate the independent observation and bind its evidence to the same seed receipt used by the browser."""
    managed_state = observed.copy()
    seed = managed_state.pop('seed') if acceptance_realm is not None else None
    if acceptance_realm is not None:
        check('independent-seeded-subject-readback',
              isinstance(seed, dict) and isinstance(seed['id'], str) and bool(seed['id'].strip())
              and seed['id'] == receipt.value['expectedSubject'] and seed['username'] == 'seeded-user'
              and seed['enabled'] is True)
        if acceptance_realm == 'skoolit':
            check('independent-skoolit-subject-schema-readback',
                  receipt.value['expectedAppSubject'] == 'skoolit-proof-app-user'
                  and seed['applicationAttribute'] == [receipt.value['expectedAppSubject']]
                  and seed['applicationAttributeMultivalued'] is False
                  and seed['applicationAttributePermissions'] == {'view': ['admin'], 'edit': ['admin']})
    if scenario == 'skoolit-google' or scenario in POST_SEED_CASES:
        check_google_broker(managed_state['brokers'], check, phase='after')
    expected = readback.expected_after(baseline, scenario)
    check('single-declared-change' if drift else 'managed-state-unchanged',
          readback.same_state(managed_state, expected) and (not readback.same_state(managed_state, baseline)) == drift)
    return {'before': baseline, 'after': managed_state, 'seed': seed,
            'seedCode': receipt.value['code'], 'seedReceiptSha256': receipt.sha256}


def stop_time_remaining(deadline: float, *, maximum: Optional[float] = None, now: Optional[float] = None) -> float:
    """Return time left for this replay's stop operations with its boundary diagnostic."""
    return shared_stop_time_remaining(deadline, maximum=maximum, now=now,
                                      message='normal replay stop deadline exhausted')


def publish_checkpoint_release(path: Path, value: str, *, deadline: Optional[float] = None) -> None:
    """Publish an observed checkpoint atomically, checking the stop deadline when one applies."""
    if deadline is not None:
        stop_time_remaining(deadline)
    pending = path.with_suffix('.pending')
    pending.write_text(value)
    if deadline is not None:
        stop_time_remaining(deadline)
    pending.replace(path)


def wait_for_host(
    host_run: HostRun,
    *,
    docker_command: Callable[..., subprocess.CompletedProcess[str]],
    checks: list[dict],
) -> None:
    """Wait for exit and release preclean only after independently observing a stopped owner.

    The Docker callback accepts a per-command timeout and allowed return codes. Discovery
    before preclean has its own wait limit. Once stopping is observed, commands and release
    use the remaining time on the host's original stop deadline.
    """
    def stopped_command(*args, allowed=(0,)):
        timeout = stop_time_remaining(limit, maximum=8)
        return docker_command(*args, timeout=timeout, allowed=allowed)

    host_run.stop_stage = 'wait-for-host'
    case = host_run.case
    limit = host_run.stop_deadline
    if limit is None:
        limit = time.monotonic() + 150
    while host_run.process.poll() is None:
        now = time.monotonic()
        if stop_deadline_expired(limit, now=now):
            raise TimeoutError('owned host did not terminate')
        if host_run.stopped_observation is None and (case / 'preclean.ready').exists():
            # The AppHost independently bounds shutdowns it starts itself.
            host_run.start_stop(now)
            limit = host_run.stop_deadline
            host_run.stop_stage = 'observe-stopped'
            observation = observe_stopped_owner(host_run, stopped_command=stopped_command, checks=checks)
            publish_checkpoint_release(case / 'preclean.release', 'independently-observed-stopped', deadline=limit)
            host_run.stopped_observation = observation
            host_run.stop_stage = 'wait-for-host'
        now = time.monotonic()
        if not stop_deadline_expired(limit, now=now):
            time.sleep(stop_time_remaining(limit, maximum=.05, now=now))


def collect_failure_shutdown(
    host_runs: list[HostRun],
    reported_cases: set[str],
    *,
    docker_command: Callable[..., subprocess.CompletedProcess[str]],
    checks: list[dict],
    browser_root: Path,
) -> list[dict]:
    """Settle launched hosts in order and return the shutdown evidence missing from case receipts.

    Signal a running host only if this call starts its stop. Keep shutdown and result-read
    diagnostics in the returned records so the caller can preserve the original replay fault.
    """
    records = []
    for host_run in host_runs:
        was_running = host_run.process.poll() is None
        stop_error = None
        if was_running:
            host_run.stop_stage = 'signal-host'
            try:
                if host_run.start_stop(time.monotonic()):
                    host_run.process.terminate()
                wait_for_host(host_run, docker_command=docker_command, checks=checks)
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
            host_run.browser_run['copiedProcessesAbsent'] = observe_copied_browser_processes(browser_root)
        entry = {
            'case': host_run.case.name, 'seconds': stop_seconds,
            **host_run.receipt_fields(exit_code, result),
        }
        if stop_error is not None:
            entry['stopError'] = stop_error
        if result_error is not None:
            entry['resultReadError'] = result_error
        records.append(entry)
    return records


def observe_startup(
    host_run: HostRun,
    *,
    launch_time: float,
    timing: dict,
    record_acceptance_timing: bool,
    first_identity: Optional[tuple[str, str]],
    observe_worker: Callable[..., tuple[dict, Optional[float], Optional[tuple[str, str]]]],
    observe_seeds: Callable[..., None],
    check: Callable[[str, bool], None],
) -> StartupObservation:
    """Follow the startup checkpoints until web is ready, the host exits, or preclean begins."""
    case = host_run.case
    inputs = host_run.inputs
    deadline = time.monotonic() + 160
    registration = None
    web_ready = False
    baseline = rejection_started = worker_seconds = None
    post_seed_verified = False
    needs_readback = inputs['HoldForManagedReadback']
    drift = host_run.expectation.startup is StartupOutcome.DRIFT_REJECTED
    expect_web = host_run.expectation.startup is StartupOutcome.WEB_READY
    registration_path = case / 'registration.json'

    while host_run.process.poll() is None:
        if (record_acceptance_timing and 'keycloakStarted' not in timing
                and (case / 'lifecycle-keycloak-started.json').exists()):
            timing['keycloakStarted'] = time.monotonic() - launch_time
        if registration is None and registration_path.exists():
            registration = json.loads(registration_path.read_text())
            check('registration-effect-free', registration['staged'] is False)
        if (case / 'preclean.ready').exists():
            break
        if needs_readback and registration:
            data = Path(registration['RunDirectory'])
            if baseline is None and (case / 'lifecycle-worker-completed.json').exists():
                timing['workerCompleted'] = time.monotonic() - launch_time
                baseline, worker_seconds, first_identity = observe_worker(
                    host_run, registration, data, timing, first_identity,
                )
                check('seed-and-web-withheld-through-worker-read',
                      not any((case / name).exists() for name in ('lifecycle-required-seed-intent.json',
                              'lifecycle-seeds-completed.json', 'lifecycle-real-web-intent.json')))
                publish_checkpoint_release(case / 'worker-completed.release', 'unchanged')
            if not post_seed_verified and (case / 'lifecycle-seeds-completed.json').exists():
                check('observed-worker-before-seed-completion', baseline is not None)
                observe_seeds(host_run, data, baseline, drift=drift, timing=timing, launch_time=launch_time)
                check('web-withheld-through-seed-read', not (case / 'lifecycle-real-web-intent.json').exists())
                if drift:
                    rejection_started = time.monotonic()
                publish_checkpoint_release(case / 'seeds-completed.release', 'drift' if drift else 'unchanged')
                post_seed_verified = True
        if expect_web and registration and (not needs_readback or post_seed_verified):
            try:
                with urllib.request.urlopen(f"http://localhost:{inputs['WebPort']}/state", timeout=1) as response:
                    state = json.load(response)
                if isinstance(state, dict) and state.get('authenticated') is False:
                    web_ready = True
                    break
            except (OSError, HTTPException, json.JSONDecodeError):
                # The endpoint can refuse connections or return incomplete responses during startup.
                pass
        if time.monotonic() > deadline:
            raise TimeoutError('normal supervised startup')
        time.sleep(.1)

    return StartupObservation(
        registration=registration, web_ready=web_ready, baseline=baseline, post_seed_verified=post_seed_verified,
        rejection_started=rejection_started, worker_seconds=worker_seconds, first_identity=first_identity,
    )


def fixture_port() -> int:
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        return listener.getsockname()[1]


class NormalReplay:
    """Own one prepared replay's cases, lease selection, and final evidence."""

    def __init__(self, options: argparse.Namespace, *, driver_started_at: float, driver_started: float):
        self.options = options
        self.driver_started_at = driver_started_at
        self.driver_started = driver_started
        self.acceptance = ACCEPTANCE_PROFILES.get(options.acceptance)
        legacy_volume = self.acceptance.legacy_volume if self.acceptance else None
        self.historical_uid = legacy_volume == 'uid1000'
        self.legacy = legacy_volume is not None
        self.cold_login = self.acceptance.measure_cold_login if self.acceptance else False
        options.evidence.mkdir(parents=True, exist_ok=False)
        self.preparation = read_json_receipt(options.preparation)
        self.prepared = self.preparation.value
        if not is_successful_preparation(self.prepared):
            raise ValueError('normal preparation receipt must contain schema 1 and passed true')
        self.closure = Path(self.prepared['root'])
        self.dotnet = dotnet_host(options.sdk, self.prepared.get('sdk'))
        self.endpoint = docker_endpoint(options.docker_endpoint)
        self.fixture = self.acceptance.fixture if self.acceptance else 'sample'
        self.neutral = self.fixture == 'neutral'
        self.identity = FixtureIdentity(
            realm='appsurface-dev' if self.neutral else self.fixture,
            client_id='appsurface-web' if self.neutral else self.fixture + '-web',
            callback_path='/signin-appsurface-oidc' if self.neutral else '/signin-oidc',
            signed_out_callback_path='/signout-callback-appsurface-oidc' if self.neutral else '/signout-callback-oidc',
            public_client=self.neutral,
        )
        self.root = Path(tempfile.mkdtemp(prefix=NORMAL_REPLAY_RUN_PREFIX, dir='/private/tmp'))
        self.leases = self.root / 'leases'
        self.leases.mkdir()
        self.nuget = self.root / 'nuget'
        self.nuget.mkdir()
        self.initial_volume = NORMAL_REPLAY_VOLUME_PREFIX + uuid.uuid4().hex
        self.docker = ['docker', '--host', self.endpoint]
        self.fixture_secrets = {name: secrets.token_urlsafe(32) for name in ('admin', 'client', 'user', 'broker')}
        self.cases = []
        self.checks = []
        self.children = []
        self.legacy_bootstrap = None
        self.phase_times = {}
        self.daemon = None
        self.lease_target = None
        self.check = partial(record_check, self.checks)

    def docker_command(self, *args, timeout=8, allowed=(0,), **options):
        result = subprocess.run(self.docker + list(args), capture_output=True, text=True, timeout=timeout, **options)
        if result.returncode not in allowed:
            raise RuntimeError('tool unavailable: ' + self.docker[0])
        return result

    def launch(self, scenario, lease: LeaseTarget, *, expectation: CaseExpectation = CaseExpectation(),
               expected=None, project=None, label=None):
        case = self.root / ((label or scenario) + '-' + str(len(self.cases)))
        case.mkdir()
        apphost_input = {name: value for name, value in self.fixture_secrets.items() if not self.neutral or name != 'client'}
        inputs = {
            'LeaseRoot': str(lease.lease_root), 'VolumeName': lease.volume_name, 'KeycloakPort': fixture_port(), 'WebPort': fixture_port(),
            'Payload': str(self.closure / 'payload'), 'ExpectedOwner': expected, 'Scenario': scenario,
            'Fixture': self.fixture,
            'HoldForManagedReadback': scenario in MANAGED_READBACK_CASES,
        }
        if project is not None:
            inputs['ProjectDirectory'] = str(project)
        theme = add_tunnel_theme_input(expectation, case, inputs)
        preclean_acceptance = None
        if self.acceptance is not None:
            preclean_acceptance = PrecleanAcceptance(
                confidential_client=not self.neutral,
                historical_uid=self.historical_uid,
                require_historical_server_user=self.historical_uid and bool(self.legacy_bootstrap and self.legacy_bootstrap.result),
                theme_directory=inputs.get('ThemeDirectory'),
            )
        (case/'input.json').write_text(json.dumps(inputs))
        base_env = {key: os.environ[key] for key in ('PATH', 'HOME', 'TMPDIR', 'USER', 'LOGNAME') if key in os.environ}
        env=dict(base_env,DOTNET_ROOT=str(self.dotnet.parent),DOTNET_ENVIRONMENT='Testing',NUGET_PACKAGES=str(self.nuget),NUGET_HTTP_CACHE_PATH=str(self.root/'http'),NUGET_SCRATCH=str(self.root/'scratch'),
            DOCKER_HOST=self.endpoint,ASPIRE_ALLOW_UNSECURED_TRANSPORT='true',DOTNET_GENERATE_ASPNET_CERTIFICATE='false',DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
            DcpPublisher__CliPath=str(self.closure/'dcp/dcp'),DcpPublisher__ExtensionsPath=str(self.closure/'dcp'))
        if self.acceptance:
            env.update(DOTNET_HOST_TRACE='1', DOTNET_HOST_TRACEFILE=str(case/'host.trace'))
        log = (case / 'host.log').open('x')
        try:
            with private_json_input(apphost_input) as stdin:
                proc = subprocess.Popen(
                    [self.dotnet, str(self.closure / 'host' / NORMAL_REPLAY_APPHOST_DLL), str(case), inputs['Scenario'],
                     '--fixture-credentials-stdin'],
                    cwd=self.closure / 'host', env=env, stdout=log, stderr=subprocess.STDOUT, stdin=stdin,
                )
        except BaseException:
            log.close()
            raise
        host_run = HostRun(case, inputs, proc, log, lease, expectation=expectation,
                           theme=theme, preclean_acceptance=preclean_acceptance)
        self.children.append(host_run)
        return host_run

    def live_keycloak(self, host_run, registration, assertion):
        try:
            return observe_live_keycloak(
                host_run.lease.directory / 'active.json', owner_id=registration['OwnerId'],
                daemon_id=host_run.lease.daemon_id, volume_name=host_run.lease.volume_name,
                inspect_container=lambda container_id: self.docker_command('inspect', container_id).stdout,
            )
        except ValueError:
            self.checks.append({'name': assertion, 'passed': False})
            raise

    def finish(self, host_run, expect, *, require_host_result=True):
        """Verify the host exit and require its result for runs that enter the supervised lifecycle."""
        case = host_run.case
        wait_for_host(host_run, docker_command=self.docker_command, checks=self.checks)
        host_run.log.close()
        self.check('host-exit:'+case.name,host_run.process.returncode==expect)
        if (case / 'stop.request').exists():
            deadline = host_run.stop_deadline
            self.check('external-stop-under30:' + case.name, deadline is not None and not stop_deadline_expired(deadline))
        text=(case/'host.log').read_text();safe=text
        for value in self.fixture_secrets.values():
            safe = safe.replace(value, '[REDACTED]')
        (self.options.evidence/(case.name+'.log')).write_text(safe);self.check('secret-free-host-log',safe==text)
        result_path = case / 'host-result.json'
        result_present = result_path.exists()
        if require_host_result:
            self.check('host-result-present:' + case.name, result_present)
        result = None
        if result_present:
            result = json.loads(result_path.read_text())
            self.check('host-result-object:' + case.name, isinstance(result, dict) and bool(result))
        if self.acceptance:
            check_acceptance_host_trace((case / 'host.trace').read_text(), self.closure / 'host', self.dotnet, self.check)
        if result is not None:
            self.check('stop-under30:'+case.name,result['StopSeconds'] < STOP_BOUND_SECONDS)
            registration=json.loads((case/'registration.json').read_text())
            data=Path(registration['RunDirectory'])
            if result['ActiveRetained'] and data.exists():self.check('uncertain-inputs-retained',any(data.glob('private-*/*')))
            elif data.exists():self.check('private-inputs-cleaned',not any(data.glob('private-*/*')))
        entry = {'scenario': case.name, **host_run.receipt_fields(host_run.process.returncode, result)}
        self.cases.append(entry)
        return entry

    def read_state(self, inputs, data, *, seed=False):
        return readback.observe(inputs['KeycloakPort'], data/'public/server.crt', self.fixture_secrets['admin'],
                                realm_name=self.identity.realm, client_id=self.identity.client_id, seed=seed,
                                legacy_users=self.legacy, managed=True)

    def observe_worker_checkpoint(self, host_run, registration, data, timing, first_identity):
        """Qualify the worker and return the baseline, reconciliation duration, and first realm/client identity."""
        inputs = host_run.inputs
        envelope = json.loads((data / 'state/worker-result.json').read_text())
        worker = envelope['result']
        self.check('worker-ready-before-seed', worker['Ready'] is True
              and not (host_run.case / 'lifecycle-required-seed-intent.json').exists())
        baseline = self.read_state(inputs, data)
        self.check('effective-identities', baseline['realm']['id'] == worker['RealmId']
              and baseline['client']['id'] == worker['ClientInternalId'])
        if not self.acceptance:
            self.check('baseline-config', baseline['client']['publicClient'] is False
                  and baseline['client']['redirectUris'] == ['http://localhost:' + str(inputs['WebPort']) + '/signin-oidc']
                  and baseline['mappers']['managed-role']['config']['claim.value'] == 'viewer')
            check_google_broker(baseline['brokers'], self.check, phase='before')
            return baseline, None, first_identity

        assert_acceptance_declaration(
            baseline, identity=self.identity, web_port=inputs['WebPort'], scenario=inputs['Scenario'],
            expectation=host_run.expectation, check=self.check,
        )
        worker_seconds = qualified_worker_reconciliation_seconds(envelope)
        timing['reconciliation'] = {
            key: worker[key] for key in ('Writes', 'Readbacks', 'Retries', 'UnknownWrites')
        }
        self.check('worker-reconcile-under30', worker_seconds is not None)
        cases_identity = (baseline['realm']['id'], baseline['client']['id'])
        if first_identity is None:
            first_identity = cases_identity
        else:
            self.check('same-volume-realm-client-identities', first_identity == cases_identity)
        self.check('extracted-worker-only', all(item['location'].startswith(('/proof/code/', '/usr/share/dotnet/'))
              for item in envelope['assemblies']) and has_no_aspire_hosting_references(envelope))
        self.check('public-client-reference-absent' if self.neutral else 'confidential-client-reference-present',
              (data / 'state/client-reference.json').is_file() != self.neutral
              and (data / 'private-anchor/input.json').is_file() != self.neutral)
        if self.legacy_bootstrap and self.legacy_bootstrap.result:
            old = self.legacy_bootstrap.result['observedBeforeMigration']
            self.check('legacy-imported-realm-client-and-scaffold-users-preserved',
                  cases_identity == (old['realm']['id'], old['client']['id'])
                  and baseline['legacyUsers'] == old['legacyUsers'])
            if self.historical_uid:
                server, _ = self.live_keycloak(host_run, registration, 'exact-live-migrated-keycloak')
                self.check('exact-live-migrated-keycloak', True)
                actual = self.legacy_bootstrap.helper.observe_data_ownership(
                    lambda *args: self.docker_command(*args).stdout.strip(), server)
                self.check('uid1000-volume-and-database-identity-preserved', actual == self.legacy_bootstrap.result['ownership'])
                self.check('private-host-run-ancestor', data.stat().st_mode & 0o077 == 0)
                timing['preservedOwnership'] = actual
        if host_run.expectation.tunnel_proof:
            admin = json.loads((data / 'private-worker/bindings.json').read_text())['BaseAddress']
            declaration = json.loads((data / 'public/desired.json').read_text())
            self.check('public-issuer-with-owned-loopback-admin-transport',
                  declaration['Authority'] == 'https://auth-dev.getskoolit.com/realms/skoolit'
                  and admin == f"https://localhost:{inputs['KeycloakPort']}/")
        return baseline, worker_seconds, first_identity

    def observe_seed_checkpoint(self, host_run, data, baseline, *, drift, timing, launch_time):
        """Save the receipt for browser and shutdown evidence, then verify and write the post-seed readback."""
        scenario = host_run.inputs['Scenario']
        self.check('web-withheld-before-readback', not (host_run.case / 'lifecycle-real-web-intent.json').exists())
        seed_receipt = read_json_receipt(data / 'state/seed-result.json')
        host_run.seed_receipt = seed_receipt
        self.check('real-seed-completed',
              seed_receipt.value['code'] == ('FixtureDriftWritten' if drift else 'Seeded'))
        if self.acceptance:
            issuer = ('https://auth-dev.getskoolit.com' if host_run.expectation.tunnel_proof
                      else f"https://localhost:{host_run.inputs['KeycloakPort']}")
            readback.require_seed_identity(seed_receipt.value, owner=data.name, realm=self.identity.realm,
                                           client_id=self.identity.client_id,
                                           issuer=issuer + '/realms/' + self.identity.realm)
        timing['seedCompleted'] = time.monotonic() - launch_time
        observed = self.read_state(host_run.inputs, data, seed=self.acceptance is not None)
        projection = json.dumps(verify_post_seed_readback(
            baseline, observed, seed_receipt, scenario=scenario, drift=drift,
            acceptance_realm=self.identity.realm if self.acceptance else None, check=self.check,
        ), indent=2)
        self.check('secret-free-readback', not any(value in projection for value in self.fixture_secrets.values()))
        name = scenario + '-managed-readback.json' if self.acceptance else 'managed-readback.json'
        contents = (projection + '\n').encode()
        publish_bytes_exclusive(self.options.evidence / name, contents)
        host_run.managed_sha256 = hashlib.sha256(contents).hexdigest()

    def theme_container(self, host_run, registration):
        inputs = host_run.inputs
        native, item = self.live_keycloak(host_run, registration, 'theme-server-identity')
        self.check('theme-server-identity', item['Config'].get('Image') in (KEYCLOAK_IMAGE, KEYCLOAK_IMAGE_TAGGED))
        mount, = [mount for mount in item['Mounts'] if mount['Destination'] == '/opt/keycloak/themes/acceptance']
        self.check('theme-directory-mounted-read-only', theme_mount_matches(mount, inputs['ThemeDirectory']))
        return {'id': native, 'startedAt': item['State']['StartedAt']}

    def run_browser_proof(self, host_run, registration, timing, launch_time, first_subject):
        """Record the browser attempt before validating its receipt and assertions."""
        timing['webReady'] = time.monotonic() - launch_time
        inputs = host_run.inputs
        scenario = inputs['Scenario']
        tunnel = host_run.expectation.tunnel_proof
        data = Path(registration['RunDirectory'])
        if host_run.seed_receipt is None:
            host_run.seed_receipt = read_json_receipt(data/'state/seed-result.json')
        subject = host_run.seed_receipt.value['expectedSubject']
        if first_subject is None:
            first_subject = subject
        else:
            self.check('persistent-subject-preserved', subject == first_subject)
        public = json.loads((data / 'public/config.json').read_text())
        public['CertificatePath'] = str(data / 'public/server.crt')
        public['ExpectedSubject'] = subject
        theme = host_run.theme
        if tunnel:
            self.check('tunnel-theme-prepared', theme is not None)
            theme_before = self.theme_container(host_run, registration)
            public['ThemeEdit'] = theme.browser_input()
        (host_run.case / 'browser.json').write_text(json.dumps(public))
        browser_input = {'Username': 'seeded-user', 'UserPassword': self.fixture_secrets['user']}
        browser_evidence = self.options.evidence / (host_run.case.name + '-browser')
        timing['browserStarted'] = time.monotonic() - launch_time
        browser = host_run.browser_run = run_browser(self.closure / 'browser', host_run.case, browser_evidence, browser_input)
        self.check('browser-within-watchdog', not browser['timedOut'])
        self.check('browser-exited-successfully', browser['exit'] == 0)
        self.check('browser-artifacts-copied', browser['artifactsCopied'])
        receipt = read_passing_browser_receipt(browser_evidence / 'receipt.json', cold=self.cold_login, tunnel=tunnel,
                                               harness=browser)
        self.check('real-oidc-browser:' + scenario, receipt is not None)
        timing['loginLogoutVerified'] = time.monotonic() - launch_time
        if self.cold_login:
            timing['loginVerified'] = timing['browserStarted'] + receipt['loginVerifiedSeconds']
            self.check('verified-first-login-timing',
                  0 < timing['workerCompleted'] <= timing['seedCompleted'] <= timing['webReady']
                  <= timing['browserStarted'] < timing['loginVerified'] < timing['loginLogoutVerified'])
            timing['firstLoginVerifiedUnix'] = self.driver_started_at + launch_time - self.driver_started + timing['loginVerified']
        if tunnel:
            theme_after = self.theme_container(host_run, registration)
            self.check('theme-changed-without-keycloak-restart', theme_before == theme_after
                  and theme.stylesheet.read_text().strip() == f'/* {theme.edited_marker} */')
            self.check('two-exact-public-origins-routed-to-loopback',
                  {route['origin'] for route in receipt['localRoutes'] if route['transport'] == 'CONNECT'}
                  == {'https://app-dev.getskoolit.com', 'https://auth-dev.getskoolit.com'}
                  and all(route['localAddress'] == '127.0.0.1' for route in receipt['localRoutes']))
            (self.options.evidence/'theme-container.json').write_text(json.dumps(
                {'before':theme_before,'after':theme_after,'readOnly':True}, indent=2)+'\n')
        if self.acceptance:
            browser['copiedProcessesAbsent'] = observe_copied_browser_processes(self.closure / 'browser')
            self.check('copied-browser-processes-absent', browser['copiedProcessesAbsent'] is True)
        return first_subject

    def discover_legacy(self, project, label, discovery_lease: LeaseTarget, *, keep_import):
        host_run = self.launch('legacy-name', discovery_lease, project=project, label=label)
        host_run.process.wait(timeout=15)
        host_run.log.close()
        self.check('historical-default-generated-volume', host_run.process.returncode == 0
              and not (host_run.case/'registration.json').exists())
        result = json.loads((host_run.case/'legacy-name.json').read_text())
        realm_file = Path(result['importPath'])
        self.check('historical-import-outside-checkout', realm_file.resolve().is_relative_to(host_run.case))
        if not keep_import:
            realm_file.unlink()
        return result['volume'], realm_file

    def absent(self, names):
        existing = set(self.docker_command('volume', 'ls', '--format', '{{.Name}}').stdout.splitlines())
        return existing.isdisjoint(names)

    def verify_closure(self, assertion_prefix: str) -> None:
        """Verify the prepared inventory and record the result under the current phase."""
        for kind in NORMAL_REPLAY_CLOSURE_DIRECTORIES:
            assertion = f'{assertion_prefix}-{kind}-closure'
            try:
                verify_prepared_closure(self.closure / kind, self.prepared[kind + 'Manifest'])
            except (OSError, ValueError):
                self.checks.append({'name': assertion, 'passed': False})
                raise
            self.check(assertion, True)

    def run_scenarios(self):
        """Execute the selected cases, retaining partial bootstrap state for failure receipts."""
        legacy_project = moved_project = None
        first_subject = first_identity = first_volume = None
        if self.acceptance:
            scenarios = self.acceptance.scenarios
        elif self.options.post_seed:
            scenarios = (self.options.post_seed,)
        elif self.options.pilot:
            scenarios = ('success',)
        else:
            scenarios = DEFAULT_CASES
        legacy_moved_lease = None
        if self.legacy:
            legacy_project = self.root/'original'
            moved_project = self.root/'moved'
            legacy_project.mkdir()
            moved_project.mkdir()
            volume, historical_import = self.discover_legacy(
                legacy_project, 'legacy-original-name', self.lease_target, keep_import=True)
            moved_volume, _ = self.discover_legacy(moved_project, 'legacy-moved-name', self.lease_target, keep_import=False)
            self.check('aspire-name-changes-on-move', volume != moved_volume)
            self.check('exact-proof-volume-names-absent-at-start', self.absent({volume, moved_volume}))
            self.lease_target = LeaseTarget(self.leases, self.daemon, volume)
            legacy_moved_lease = LeaseTarget(self.leases, self.daemon, moved_volume)
        for scenario in scenarios:
            launch_time = time.monotonic()
            timing = {}
            expected_case = CASE_EXPECTATIONS[scenario]
            expect_web = expected_case.startup is StartupOutcome.WEB_READY
            if expected_case.legacy.use_moved_volume:
                assert legacy_moved_lease is not None
                case_lease, project = legacy_moved_lease, moved_project
            else:
                case_lease, project = self.lease_target, legacy_project
            active_marker = case_lease.directory / 'active.json'
            marker_before = active_marker.exists()
            host_run = self.launch(scenario, case_lease, expectation=expected_case, project=project)
            case=host_run.case
            if expected_case.startup is StartupOutcome.MISSING_VOLUME:
                result = self.finish(host_run, expected_case.exit_code)
                registration = json.loads((case/'registration.json').read_text())
                self.check('missing-generated-name-does-not-create-or-stage',
                      self.absent({host_run.lease.volume_name}) and result['result']['Code'] == expected_case.diagnostic
                      and not result['result']['ActiveRetained'] and result['preclean'] is None
                      and not host_run.lease.directory.exists() and not Path(registration['RunDirectory']).exists()
                      and not list(case.glob('lifecycle-*')))
                if expected_case.legacy.prime_volume:
                    self.check('missing-volume-leaves-no-lease-artifacts', not list(self.leases.iterdir()))
                    helper = importlib.util.module_from_spec(_legacy_spec)
                    _legacy_spec.loader.exec_module(helper)
                    primed = helper.prime(
                        self.docker, self.root, self.closure, host_run.lease.volume_name, uuid.uuid4().hex, historical_import,
                        fixture_port(), self.fixture_secrets['admin'], lambda p, cert, password: readback.observe(
                            p, cert, password, realm_name=self.identity.realm,
                            client_id=self.identity.client_id, legacy_users=True),
                        historical_uid=self.historical_uid)
                    self.legacy_bootstrap = LegacyBootstrap(helper, primed)
                    self.check('legacy-bootstrap-stopped-before-clean', self.legacy_bootstrap.result['activeCleared']
                          and self.legacy_bootstrap.result['stopSeconds'] < STOP_BOUND_SECONDS)
                    (self.options.evidence/'legacy-bootstrap.json').write_text(json.dumps(self.legacy_bootstrap.result, indent=2)+'\n')
                continue
            if expected_case.startup is StartupOutcome.PREFLIGHT_REJECTED:
                result = self.finish(host_run, expected_case.exit_code, require_host_result=False)
                self.check('pregraph-binding-or-issuer-rejection',
                      json.loads((case/'registration-rejection.json').read_text())['Code'] == expected_case.diagnostic
                      and not (case/'registration.json').exists() and not list(case.glob('lifecycle-*'))
                      and not marker_before and not active_marker.exists())
                self.check('pregraph-no-preclean-needed', result['result'] is None and result['preclean'] is None)
                continue
            startup = observe_startup(
                host_run, launch_time=launch_time, timing=timing,
                record_acceptance_timing=self.acceptance is not None, first_identity=first_identity,
                observe_worker=self.observe_worker_checkpoint, observe_seeds=self.observe_seed_checkpoint, check=self.check,
            )
            first_identity = startup.first_identity
            registration = startup.registration
            if expect_web:
                if not startup.web_ready:
                    self.finish(host_run,1)
                self.check('real-web-started:'+scenario,startup.web_ready)
                first_subject = self.run_browser_proof(host_run, registration, timing, launch_time, first_subject)
                if (opposite := expected_case.legacy.contender) is not None:
                    marker = active_marker.read_bytes()
                    contender = self.launch(opposite, host_run.lease, project=legacy_project, label=opposite+'-contender')
                    blocked = self.finish(contender, 1)
                    contending_run = json.loads((contender.case/'registration.json').read_text())['RunDirectory']
                    self.check('legacy-and-explicit-share-the-owner-lease',
                          not Path(contending_run).exists() and not list(contender.case.glob('lifecycle-*'))
                          and not blocked['result']['ActiveRetained'] and blocked['preclean'] is None
                          and active_marker.read_bytes() == marker)
                # Same physical volume, separate AppHost. It must fail without reaching bootstrap or web effects.
                if scenario=='success' and not self.options.pilot:
                    other=self.launch('contention', host_run.lease);self.finish(other,1)
                    self.check('contender-did-not-stage',not Path(json.loads((other.case/'registration.json').read_text())['RunDirectory']).exists())
                    live = self.launch('recover-live', host_run.lease, expected=registration['OwnerId'])
                    self.finish(live, 33, require_host_result=False)
                    self.check('live-recovery-did-not-build-graph',not (live.case/'registration.json').exists())
                host_run.start_stop(time.monotonic())
                (case/'stop.request').write_text('stop')
            result=self.finish(host_run,expected_case.exit_code)
            if expected_case.startup is StartupOutcome.PUBLIC_INPUT_REJECTED:
                self.check('public-secret-rejected-before-publication',
                      public_input_rejected_before_publication(case, result['result'], expected_case.diagnostic))
            if expected_case.startup is StartupOutcome.SEED_FAILED:
                data = Path(registration['RunDirectory']) if registration else None
                seed_path = data/'state/seed-result.json' if data else None
                seed = json.loads(seed_path.read_text()) if seed_path and seed_path.is_file() else {}
                self.check('required-seed-ran-and-failed',
                      (case/'lifecycle-required-seed-intent.json').exists()
                      and not (case/'lifecycle-seeds-completed.json').exists()
                      and seed.get('createdOrPreserved') is False
                      and seed.get('code') == 'InjectedRequiredSeedFailure')
                self.check('required-seed-failure-withholds-web',
                      not (case/'lifecycle-real-web-intent.json').exists())
            if self.acceptance:
                result['reconciliationSeconds'] = startup.worker_seconds
                self.phase_times[scenario] = timing
                self.check('owned-stop-verified-before-clean', result['preclean'] is not None and not result['result']['ActiveRetained']
                      and not active_marker.exists())
                volume_identity = result['preclean']['volumeIdentity']
                if first_volume is None: first_volume = volume_identity
                self.check('same-physical-volume-incarnation', volume_identity is not None and first_volume == volume_identity)
                if self.historical_uid:
                    self.check('same-as-primed-volume', volume_identity['Name'] == self.legacy_bootstrap.result['volume']
                          and volume_identity['CreatedAt'] == self.legacy_bootstrap.result['createdAt']
                          and volume_identity['Root']['Inode'] == self.legacy_bootstrap.result['ownership']['root']['inode'])
            if expected_case.startup is StartupOutcome.DRIFT_REJECTED:
                self.check('post-seed-rejection-latched', startup.rejection_started is not None and startup.post_seed_verified
                      and result['result']['Code'] == expected_case.diagnostic and result['preclean'] is not None)
                self.check('drift-rejection-under30', time.monotonic() - startup.rejection_started < 30)
                self.check('web-never-launched', not (case/'lifecycle-real-web-intent.json').exists())
            if self.options.post_seed:
                self.check('post-seed-observation-complete', startup.baseline is not None and startup.post_seed_verified)
            if expected_case.retains_owner:
                self.check('uncertain-stop-retains-active',result['result']['ActiveRetained'])
                owner=registration['OwnerId']
                other=self.launch('blocked-restart', host_run.lease);self.finish(other,1)
                self.check('blocked-restart-did-not-stage',not Path(json.loads((other.case/'registration.json').read_text())['RunDirectory']).exists())
                for recovery,expected in [('recover-wrong',uuid.uuid4().hex),('recover-correct',owner),('recover-stale',owner)]:
                    recovery_run=self.launch(recovery, host_run.lease, expected=expected)
                    self.finish(recovery_run, 0 if recovery == 'recover-correct' else 33, require_host_result=False)

    def run(self) -> int:
        fault = None
        try:
            # A valid preparation owns the evidence directory even if setup cannot proceed.
            self.verify_closure('prepared')
            verify_empty_cache(self.nuget)
            observed_daemon = self.docker_command('info', '--format', '{{.ID}}').stdout.strip()
            if not observed_daemon:
                raise ValueError('Docker daemon identity unavailable')
            self.daemon = observed_daemon
            self.lease_target = LeaseTarget(self.leases, self.daemon, self.initial_volume)
            self.run_scenarios()
            self.check('runtime-cache-empty',not any(self.nuget.iterdir()))
            self.verify_closure('unchanged')
        except Exception as error:
            fault = type(error).__name__ + ': ' + str(error)[:140]
        finally:
            failure_shutdown = collect_failure_shutdown(
                self.children, {entry['scenario'] for entry in self.cases},
                docker_command=self.docker_command, checks=self.checks, browser_root=self.closure / 'browser',
            )
        return self.publish_receipt(fault, failure_shutdown)

    def publish_receipt(self, fault, failure_shutdown) -> int:
        receipt = {
            'schema': 1, 'passed': fault is None, 'fault': fault, 'cases': self.cases, 'assertions': self.checks,
            'root': str(self.root), 'volume': self.lease_target.volume_name if self.lease_target else self.initial_volume,
            'daemon': self.daemon, 'dockerEndpoint': self.endpoint, 'preparationSha256': self.preparation.sha256,
        }
        if self.acceptance:
            receipt.update(fixture=self.options.acceptance,driverDirectory=str(Path(__file__).resolve().parent),
                           preparationPath=str(self.options.preparation.resolve()),closurePath=str(self.closure),phaseTimes=self.phase_times)
        if self.legacy_bootstrap and self.legacy_bootstrap.result:
            receipt['legacyBootstrap'] = {key:self.legacy_bootstrap.result[key] for key in ('volume','label','createdAt','activeCleared')}
        if failure_shutdown:
            receipt['driverFailureShutdown'] = failure_shutdown
        contents = (json.dumps(receipt, indent=2) + '\n').encode('utf-8')
        publish_bytes_exclusive(self.options.evidence / 'receipt.json', contents)
        print(json.dumps({'passed': receipt['passed'], 'fault': fault, 'cases': len(self.cases), 'checks': len(self.checks)}))
        return 0 if fault is None else 1


def main():
    driver_started_at = time.time()
    driver_started = time.monotonic()
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--preparation', type=Path, required=True)
    parser.add_argument('--evidence', type=Path, required=True)
    parser.add_argument('--sdk', type=Path, help='Pinned SDK root, required for older preparation receipts')
    parser.add_argument('--docker-endpoint', help='Qualified local Docker Unix endpoint')
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument('--pilot', action='store_true')
    mode.add_argument('--post-seed', choices=POST_SEED_CASES)
    mode.add_argument('--acceptance', choices=ACCEPTANCE_PROFILES)
    options = parser.parse_args()
    os.umask(0o077)
    return NormalReplay(options, driver_started_at=driver_started_at, driver_started=driver_started).run()


if __name__ == '__main__':
    raise SystemExit(main())
