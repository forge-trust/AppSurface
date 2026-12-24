"""Resolve host tools and enforce offline inputs for the Keycloak replay."""

from __future__ import annotations

from collections.abc import Iterable, Iterator, Sequence
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time
from typing import Literal, TextIO
import uuid
from xml.etree import ElementTree
from xml.sax.saxutils import quoteattr


SDK_VERSION = '10.0.405'  # Host SDK required when staging the checkout's global.json.
# Sources compiled into both supervised composition fixtures.
SUPERVISED_FIXTURE_SHARED_SOURCES = ('SeedReceipt.cs', 'SupervisedFixtureTransport.cs')
NORMAL_REPLAY_APPHOST_ASSEMBLY = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak.Tests'
NORMAL_REPLAY_APPHOST_DLL = f'{NORMAL_REPLAY_APPHOST_ASSEMBLY}.dll'
NORMAL_REPLAY_CLOSURE_DIRECTORIES = ('host', 'payload', 'browser', 'dcp', 'dashboard')
# The stopped-fixture cleanup recognizes these names in normal replay receipts.
NORMAL_REPLAY_RUN_PREFIX = 'i888-normal-run-'
NORMAL_REPLAY_VOLUME_PREFIX = 'appsurface-issue888-normal-'
FIXTURE_SDK_IMAGE = 'mcr.microsoft.com/dotnet/sdk@sha256:de4fe90a98845d75910b9769662465c84de1a934665c431279d1382b2bddc02b'
KEYCLOAK_FIXTURE_REPOSITORY = 'quay.io/keycloak/keycloak'
KEYCLOAK_FIXTURE_RELEASE = '26.7.2'
KEYCLOAK_FIXTURE_DIGEST = 'sha256:831330513f55695572286e521f94fcd3c7e285250ed5b848090265a33192f669'
MSBUILD_REFERENCE_PLACEHOLDER = '<!-- MSBUILD_REFERENCES -->'
STOP_BOUND_SECONDS = 30


def qualified_volume_mountpoint(identity: dict, volume_name: str) -> str:
    """Return the exact Docker mountpoint from a qualified volume identity."""
    if (not isinstance(identity, dict) or identity.get('Name') != volume_name
            or not isinstance(identity.get('CreatedAt'), str) or not identity['CreatedAt'].strip()):
        raise ValueError('volume identity is incomplete or has a different name')
    mountpoint = identity.get('Mountpoint')
    if (not isinstance(mountpoint, str) or not mountpoint.startswith('/')
            or any(character in mountpoint for character in ('\n', '\r', '\0', ','))):
        raise ValueError('volume identity has an invalid mountpoint')
    return mountpoint


def classify_run_bind_source(source: object, run_directory: Path,
                             volume_mountpoint: str | None) -> Literal['run', 'volume'] | None:
    """Classify a Docker bind by its lexical run path or exact recorded volume mountpoint.

    The caller qualifies the run directory and volume mountpoint. Cleanup separately verifies
    live volume metadata before acting on a volume-backed bind.
    """
    if not isinstance(source, str):
        return None
    path = Path(source)
    if path.is_absolute() and '..' not in path.parts and path.is_relative_to(run_directory):
        return 'run'
    if source == volume_mountpoint:
        return 'volume'
    return None


def stop_deadline_expired(deadline: float, *, now: float | None = None) -> bool:
    """Return whether the original monotonic stop deadline has been reached."""
    if now is None:
        now = time.monotonic()
    return now >= deadline


def stop_time_remaining(deadline: float, *, maximum: float | None = None, now: float | None = None,
                        message: str = 'shared stop deadline exhausted') -> float:
    """Return raw time left for a stop operation, capped when requested.

    Pass an existing monotonic sample to check the same observation without moving the boundary.
    An expired deadline raises with the caller's diagnostic before another operation is started.
    """
    if now is None:
        now = time.monotonic()
    remaining = deadline - now
    if maximum is not None:
        remaining = min(maximum, remaining)
    if remaining <= 0:
        raise TimeoutError(message)
    return remaining


@dataclass(frozen=True)
class JsonReceiptSnapshot:
    """Parsed receipt data and the digest of the exact bytes used to parse it."""

    value: dict
    sha256: str


def read_json_receipt(path: Path) -> JsonReceiptSnapshot:
    """Read a receipt once so its parsed value and digest share one byte snapshot."""
    raw = path.read_bytes()
    return JsonReceiptSnapshot(json.loads(raw), hashlib.sha256(raw).hexdigest())


def fixture_identity_rejection_cases() -> tuple[tuple[str, dict[str, str | int]], ...]:
    """Return invalid public identity inputs that both supervised fixtures must reject during configuration."""
    return (
        ('malformed-run-id', {'expectedRunId': 'not-a-run-id'}),
        ('formatted-run-id', {'expectedRunId': '01234567-89ab-cdef-0123-456789abcdef'}),
        ('unexpected-transport-host', {
            'authority': 'https://127.0.0.1:18443/realms/sample', 'keycloakHost': '127.0.0.1',
        }),
        ('transport-port-below-range', {
            'authority': 'https://localhost:1023/realms/sample', 'keycloakPort': 1023,
        }),
        ('transport-port-above-range', {'keycloakPort': 65536}),
        ('mismatched-realm-client', {
            'authority': 'https://localhost:18443/realms/skoolit', 'clientId': 'sample-web', 'realm': 'skoolit',
        }),
    )


def require_fixture_rejection(case: str, result: subprocess.CompletedProcess[str], *,
                              exit_code: int, stage: str, error_type: str) -> None:
    """Check the exact failure diagnostic from a supervised seed or web test case."""
    expected = {'status': 'failed', 'stage': stage, 'errorType': error_type}
    try:
        diagnostic = json.loads(result.stderr)
    except (ValueError, RecursionError):
        raise RuntimeError(f'{case}: expected {expected}, got malformed stderr (exit {result.returncode})') from None
    diagnostic_matches = diagnostic == expected
    if result.returncode != exit_code or result.stdout or not diagnostic_matches:
        stdout_state = 'nonempty' if result.stdout else 'empty'
        raise RuntimeError(
            f'{case}: expected exit {exit_code}, empty stdout and {expected}. '
            f'Got exit {result.returncode}, {stdout_state} stdout and '
            f'{"the expected" if diagnostic_matches else "a different"} diagnostic.'
        )


class CleanupProgress:
    """Track the current step and acknowledge removals only after their actions succeed."""

    def __init__(self, require_unchanged_owner):
        self.require_unchanged_owner = require_unchanged_owner
        self.step = None
        self.unconfirmed_removal = None
        self.acknowledged = {}

    @property
    def removal_attempted(self):
        return self.unconfirmed_removal is not None or bool(self.acknowledged)

    def failure_record(self, error: Exception) -> dict:
        """Describe a failed cleanup step and any removal dispatched without acknowledgement."""
        return {
            'step': self.step,
            'type': type(error).__name__,
            'message': str(error)[:240],
            'unconfirmedRemoval': self.unconfirmed_removal,
        }

    def remove(self, operation, target, action, *args, receipt_entry=None, **kwargs):
        """Recheck ownership before dispatch and retain the acknowledged receipt entry."""
        self.step = {'operation': operation, 'target': target}
        self.require_unchanged_owner()
        self.unconfirmed_removal = self.step
        action(*args, **kwargs)
        self.acknowledged.setdefault(operation, []).append(target if receipt_entry is None else receipt_entry)
        self.unconfirmed_removal = None


def cleanup_failure_marker_fields(before: bytes | None, after: bytes | None) -> dict[str, bool]:
    """Project observed marker bytes into cleanup failure fields. None means the marker was absent.

    Callers remain responsible for lease checks and handling marker read errors before projecting
    the observation. An absent marker can be unchanged when it was also absent before cleanup.
    """
    return {'retainedMarkerUnchanged': after == before, 'activeMarkerRetained': after is not None}


def is_successful_preparation(value: object) -> bool:
    """Recognize the shared schema-1 success envelope before checking fixture-specific fields."""
    if not isinstance(value, dict):
        return False
    schema = value.get('schema')
    return type(schema) is int and schema == 1 and value.get('passed') is True


def stage_source_file(source: Path, destination: Path) -> str:
    """Stage one source snapshot and return the digest of the exact bytes written."""
    contents = source.read_bytes()
    destination.write_bytes(contents)
    return hashlib.sha256(contents).hexdigest()


def sync_directory(path: Path) -> None:
    """Flush directory-entry changes before reporting a durable filesystem transition."""
    descriptor = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(descriptor)
    finally:
        os.close(descriptor)


@contextmanager
def _staged_bytes(path: Path, contents: bytes) -> Iterator[Path]:
    """Stage flushed bytes next to their destination and remove any uncommitted file."""
    temporary = path.with_name(path.name + '.' + uuid.uuid4().hex + '.tmp')
    stream = temporary.open('xb')
    try:
        with stream:
            stream.write(contents)
            stream.flush()
            os.fsync(stream.fileno())
        yield temporary
    finally:
        temporary.unlink(missing_ok=True)


def publish_bytes_exclusive(path: Path, contents: bytes) -> None:
    """Publish exact bytes once and sync the directory without replacing an existing path."""
    with _staged_bytes(path, contents) as temporary:
        os.link(temporary, path)
        temporary.unlink()
        sync_directory(path.parent)


def publish_active_marker(path: Path, record: dict, *, previous_bytes: bytes | None) -> bytes:
    """Publish a marker under its owner lease and return the exact bytes written.

    Pass None for exclusive creation. Each update requires the snapshot returned by the
    last publication so a changed or missing marker halts the transition.
    """
    contents = json.dumps(record).encode('utf-8')
    if previous_bytes is None:
        publish_bytes_exclusive(path, contents)
    else:
        with _staged_bytes(path, contents) as temporary:
            if path.read_bytes() != previous_bytes:
                raise RuntimeError('active record changed')
            temporary.replace(path)
    return contents


def require_active_marker(path: Path, expected: dict, *, expected_bytes: bytes | None = None) -> bytes:
    """Verify the owner and resource record under its lease and return the exact bytes read."""
    original = path.read_bytes()
    try:
        actual = json.loads(original)
    except (TypeError, ValueError, RecursionError) as error:
        raise RuntimeError('active record changed') from error
    if actual != expected or expected_bytes is not None and original != expected_bytes:
        raise RuntimeError('active record changed')
    return original


def commit_active_marker_clear(path: Path, expected: dict, deadline: float | None, *,
                               expected_bytes: bytes | None = None,
                               injected_failure: BaseException | None = None) -> float:
    """Clear a qualified active marker and return its post-sync monotonic completion time.

    The caller holds the owner lease and supplies the expected owner/resource record. An optional
    byte snapshot further binds the check to the exact marker published by that caller. Pass None
    for a cleanup commit outside an already verified stopped-observation deadline. On commit
    failure, restore the original bytes only when the path is still absent.
    """
    original = require_active_marker(path, expected, expected_bytes=expected_bytes)
    if deadline is not None and stop_deadline_expired(deadline):
        raise TimeoutError('shared stop deadline exhausted')

    path.unlink()
    try:
        sync_directory(path.parent)
        if injected_failure is not None:
            raise injected_failure
        completed = time.monotonic()
        if deadline is not None and stop_deadline_expired(deadline, now=completed):
            raise TimeoutError('shared stop deadline exhausted')
        return completed
    except BaseException:
        publish_bytes_exclusive(path, original)
        raise


def supervised_lease_directory(lease_root: Path, daemon_id: str, volume_name: str) -> Path:
    """Match the supervised adapter's lease key for the daemon and volume."""
    identity = f'{daemon_id}\n{volume_name}'.encode('utf-8')
    return lease_root / hashlib.sha256(identity).hexdigest()


def keycloak_fixture_image(*, tagged: bool) -> str:
    """Build tagged and digest-only references from the independent fixture release pin."""
    release = ':' + KEYCLOAK_FIXTURE_RELEASE if tagged else ''
    return f'{KEYCLOAK_FIXTURE_REPOSITORY}{release}@{KEYCLOAK_FIXTURE_DIGEST}'


def docker_endpoint(requested: str | None = None, recorded: str | None = None) -> str:
    """Select one qualified local socket and honor the endpoint in a newer receipt."""
    desktop = 'unix://' + str(Path.home() / '.docker/run/docker.sock')
    if requested is not None and recorded is not None and requested != recorded:
        raise ValueError('Docker endpoint differs from the run receipt')
    endpoint = recorded if recorded is not None else requested
    if endpoint is None:
        return desktop
    if endpoint not in (desktop, 'unix:///var/run/docker.sock'):
        raise ValueError('unqualified Docker endpoint')
    return endpoint


def parse_single_inspect(output: str) -> dict:
    """Return the one object from a Docker inspect command for a single target."""
    try:
        items = json.loads(output)
    except (TypeError, ValueError, RecursionError) as error:
        raise ValueError('Docker inspect returned invalid JSON') from error
    if not isinstance(items, list) or len(items) != 1 or not isinstance(items[0], dict):
        raise ValueError('Docker inspect must return exactly one object')
    return items[0]


def is_full_container_id(value: object) -> bool:
    """Identify a full native Docker ID before using it for an exact lookup."""
    return (isinstance(value, str) and len(value) == 64
            and all(character in '0123456789abcdef' for character in value))


def parse_owned_container_inspect(output: str, *, container_id: str, owner_id: str) -> dict:
    """Qualify an exact inspect result before the caller applies its lifecycle checks.

    Validate the full container ID before making the inspect request.
    """
    item = parse_single_inspect(output)
    config = item.get('Config')
    labels = config.get('Labels') if isinstance(config, dict) else None
    if (item.get('Id') != container_id or not isinstance(labels, dict)
            or labels.get('appsurface.run') != owner_id or not isinstance(item.get('State'), dict)):
        raise ValueError('container inspect lacks the exact ID, recorded owner, or state')
    return item


def is_stopped_container_state(state: object) -> bool:
    """Require a typed Docker state that confirms a created or exited container has no live process."""
    if not isinstance(state, dict):
        return False
    pid = state.get('Pid')
    return (
        state.get('Running') is False
        and state.get('Paused') is False
        and state.get('Restarting') is False
        and type(pid) is int and pid == 0
        and state.get('Status') in ('created', 'exited')
    )


def is_stopped_process_census(result: subprocess.CompletedProcess[str]) -> bool:
    """Check that Docker top explicitly reports a stopped container and lists no processes."""
    return result.returncode == 1 and 'is not running' in result.stderr.lower() and not result.stdout.strip()


def dotnet_host(sdk: Path | None, recorded_sdk: str | None = None) -> Path:
    """Use the recorded SDK or an explicit SDK for a receipt that predates the pin."""
    selected = sdk.resolve(strict=True) if sdk is not None else None
    if recorded_sdk is not None:
        recorded = Path(recorded_sdk)
        if not recorded.is_absolute():
            raise ValueError('recorded SDK root must be absolute')
        recorded = recorded.resolve(strict=True)
        if selected is not None and selected != recorded:
            raise ValueError('SDK root differs from the preparation receipt')
        selected = recorded
    if selected is None:
        raise ValueError('pass --sdk when the preparation receipt lacks the SDK root')
    dotnet = selected / 'dotnet'
    if not dotnet.is_file() or not os.access(dotnet, os.X_OK):
        raise ValueError('SDK root does not contain an executable dotnet host')
    if not (selected / 'sdk' / SDK_VERSION).is_dir():
        raise ValueError(f'SDK root does not contain SDK {SDK_VERSION}')
    return dotnet


def sdk_pin_version(sdk_pin: bytes) -> str:
    """Read the expected SDK version from the global.json bytes supplied by the caller."""
    try:
        version = json.loads(sdk_pin)['sdk']['version']
    except (ValueError, KeyError, TypeError) as error:
        raise ValueError('global.json must specify an SDK version') from error
    if not isinstance(version, str) or not version.strip():
        raise ValueError('global.json must specify an SDK version')
    return version


def verify_sdk_version(dotnet: Path, directory: Path, expected_version: str) -> None:
    """Require the active SDK to match the expected version in the specified working directory."""
    result = subprocess.run([dotnet, '--version'], cwd=directory, capture_output=True, text=True,
                            timeout=15, check=True)
    if result.stdout.strip() != expected_version:
        raise ValueError(f'replay SDK must be {expected_version}')


def stage_and_verify_sdk_pin(dotnet: Path, directory: Path, sdk_pin: bytes, *,
                             required_version: str | None = None) -> None:
    """Stage the exact pin bytes and check SDK selection, optionally requiring a qualified replay version."""
    version = sdk_pin_version(sdk_pin)
    if required_version is not None and version != required_version:
        raise ValueError(f'replay SDK must be {required_version}')
    (directory / 'global.json').write_bytes(sdk_pin)
    verify_sdk_version(dotnet, directory, version)


@dataclass(frozen=True)
class OfflineBuildStep:
    """One completed SDK command and its real exit status."""

    stage: str
    command: list[str]
    exit_code: int
    seconds: float


@dataclass(frozen=True)
class OfflineBuildResult:
    """Completed SDK commands and the verification stage that rejected the result, if any."""

    commands: tuple[OfflineBuildStep, ...]
    verification_failure: str | None = None

    @property
    def failed_stage(self) -> str | None:
        """Return the stage that stopped preparation, or None after a verified build or publish."""
        if self.verification_failure is not None:
            return self.verification_failure
        final_command = self.commands[-1]
        return final_command.stage if final_command.exit_code else None


@dataclass(frozen=True)
class OfflineNuGetConfiguration:
    """The restore config, private environment, and policy used to verify its assets."""

    config_path: Path
    environment: dict[str, str]
    packages: Path
    feed: Path | None

    def verify_assets(self, assets: Path) -> None:
        """Require the configured sources and the exact private package folder.

        A restore without a feed may resolve no package libraries and must leave its cache empty.
        """
        if self.feed is not None and self.feed.resolve(strict=True) != self.feed:
            raise ValueError('offline restore feed path changed')
        verify_offline_restore_assets(assets, package_folder=str(self.packages), feed=self.feed)
        if self.feed is None:
            verify_empty_cache(self.packages)


def verify_offline_restore_assets(assets: Path, *, package_folder: str, feed: Path | None = None) -> None:
    """Verify effective restore inputs before the next SDK command.

    Without a feed, require no sources and no libraries. The package folder must be the
    exact path visible to the SDK and can be a container mount. Callers verify the
    corresponding host cache separately.
    """
    restored = json.loads(assets.read_text())
    project = restored.get('project') if isinstance(restored, dict) else None
    restore = project.get('restore') if isinstance(project, dict) else None
    if not isinstance(restore, dict):
        raise ValueError('offline restore metadata is missing')
    sources = restore.get('sources', {})
    expected_sources = set() if feed is None else {str(feed)}
    if not isinstance(sources, dict) or set(sources) != expected_sources:
        raise ValueError('offline restore recorded unexpected package sources')
    if feed is None and restored.get('libraries') != {}:
        raise ValueError('offline restore resolved package libraries')
    folders = restored.get('packageFolders')
    if not isinstance(folders, dict) or set(folders) != {package_folder}:
        raise ValueError('offline restore recorded unexpected package folders')


def render_msbuild_references(paths: Iterable[Path], *, copy_local: bool = True) -> str:
    """Serialize assembly references for an MSBuild ItemGroup, preserving names and hint paths.

    Set copy_local to False for fixtures that already stage those assemblies beside the output.
    """
    items = []
    for path in paths:
        reference = ElementTree.Element('Reference', Include=path.stem)
        ElementTree.SubElement(reference, 'HintPath').text = str(path)
        if not copy_local:
            ElementTree.SubElement(reference, 'Private').text = 'false'
        items.append(ElementTree.tostring(reference, encoding='unicode'))
    return ''.join(items)


def render_msbuild_project(template: Path, *, references: str = '') -> str:
    """Render the caller's reference inventory into one checked-in project template."""
    contents = template.read_text()
    if contents.count(MSBUILD_REFERENCE_PLACEHOLDER) != 1:
        raise ValueError(f'{template} must contain exactly one MSBuild reference placeholder')
    return contents.replace(MSBUILD_REFERENCE_PLACEHOLDER, references)


def write_offline_nuget_config(directory: Path, *, feed: Path | None = None) -> Path:
    """Clear NuGet sources and fallback folders, optionally allowing a resolved local feed."""
    source = '' if feed is None else f'<add key="fixture" value={quoteattr(str(feed))} />'
    config = directory / 'NuGet.Config'
    config.write_text(f'<configuration><packageSources><clear />{source}</packageSources>'
                      '<fallbackPackageFolders><clear /></fallbackPackageFolders></configuration>\n')
    return config


def prepare_offline_nuget(dotnet: Path, directory: Path, packages: Path, *,
                          feed: Path | None = None) -> OfflineNuGetConfiguration:
    """Write a restore config and create private caches for an isolated SDK consumer.

    The config clears all sources and fallbacks. An optional local feed is the only source added.
    Use the configured path and environment for restore, then verify the resulting assets.
    """
    http_cache = packages.parent / 'http-cache'
    scratch = packages.parent / 'scratch'
    for cache in (packages, http_cache, scratch):
        cache.mkdir(mode=0o700, parents=True)
    feed = feed.resolve(strict=True) if feed is not None else None
    config = write_offline_nuget_config(directory, feed=feed)

    # MSBuild reads environment variables as properties, which can override the isolated config.
    restore_overrides = {'restoresources', 'restoreadditionalprojectsources', 'restorefallbackfolders',
                         'restoreadditionalprojectfallbackfolders', 'restoreconfigfile', 'restorepackagespath'}
    env = {key: value for key, value in os.environ.items() if key.casefold() not in restore_overrides}
    env.update(DOTNET_ROOT=str(dotnet.parent), NUGET_PACKAGES=str(packages),
               NUGET_HTTP_CACHE_PATH=str(http_cache), NUGET_SCRATCH=str(scratch),
               DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1',
               MSBUILDDISABLENODEREUSE='1')
    return OfflineNuGetConfiguration(config, env, packages, feed)


@dataclass(frozen=True)
class _VerifiedSdkStep:
    """The actual SDK result, if launched, and any independent restore-asset rejection."""

    process: subprocess.CompletedProcess[str] | None
    seconds: float
    verification_error: OSError | ValueError | None = None


# Each pair specifies asset verification before launch and after a successful exit.
_SDK_ASSET_VERIFICATION = {
    'restore': (False, True),
    'build': (True, True),
    'publish': (True, True),
    'clean': (False, False),
}


def _run_verified_sdk_step(
    command: Sequence[str | Path], directory: Path, nuget: OfflineNuGetConfiguration,
    *, timeout: int, stdout: TextIO | int | None = None,
) -> _VerifiedSdkStep:
    """Apply the replay SDK asset policy around a command, preserving its actual exit status."""
    if len(command) < 2:
        raise ValueError('provide an SDK command')
    stage = str(command[1])
    if stage not in _SDK_ASSET_VERIFICATION:
        raise ValueError(f'unsupported replay SDK command: {stage}')
    verify_before, verify_after = _SDK_ASSET_VERIFICATION[stage]
    assets = directory / 'obj/project.assets.json'
    if verify_before:
        try:
            nuget.verify_assets(assets)
        except (OSError, ValueError) as error:
            return _VerifiedSdkStep(None, 0.0, error)

    started = time.monotonic()
    result = subprocess.run(command, cwd=directory, env=nuget.environment, stdout=stdout,
                            stderr=subprocess.STDOUT if stdout is not None else None,
                            text=True, timeout=timeout)
    seconds = time.monotonic() - started
    if result.returncode == 0 and verify_after:
        try:
            nuget.verify_assets(assets)
        except (OSError, ValueError) as error:
            return _VerifiedSdkStep(result, seconds, error)
    return _VerifiedSdkStep(result, seconds)


def run_consumer_sdk_step(
    dotnet: Path, arguments: Sequence[str | Path], consumer: Path, nuget: OfflineNuGetConfiguration,
    *, capture_output: bool = False,
) -> subprocess.CompletedProcess[str]:
    """Run an isolated package-consumer command and verify the assets it uses or produces.

    Build and publish verify existing assets before launch. Successful restore, build, and
    publish verify assets again before callers use their outputs. Clean can run without
    assets. Unsupported commands are rejected before launch. SDK failures retain their exit
    status and any captured diagnostics so callers can check an expected rejection.
    """
    step = _run_verified_sdk_step(
        [dotnet, *arguments, '-m:1', '-nr:false'], consumer, nuget,
        timeout=60, stdout=subprocess.PIPE if capture_output else None,
    )
    if step.verification_error is not None:
        raise step.verification_error
    assert step.process is not None
    return step.process


def run_offline_build(dotnet: Path, project: Path, *, cache_root: Path, restore_log: Path, output_log: Path,
                      publish_to: Path | None = None) -> OfflineBuildResult:
    """Verify private restore assets before building or publishing, then verify the final state.

    Require the restore log and the build or publish log before preparing the private caches.
    SDK exit codes are recorded as returned. A verification rejection stops preparation, records
    its stage separately in the result, and saves the reason in that step's log.
    """
    if not isinstance(restore_log, Path) or not isinstance(output_log, Path):
        raise ValueError('provide both the restore log path and the build or publish log path')
    nuget = prepare_offline_nuget(dotnet, project.parent, cache_root / 'nuget')
    stage = 'build' if publish_to is None else 'publish'
    build = [str(dotnet), stage, str(project), '--no-restore', '-c', 'Release',
             '-m:1', '-nr:false', '-p:UseSharedCompilation=false']
    if publish_to is not None:
        build.extend(['--output', str(publish_to)])
    restore = [str(dotnet), 'restore', str(project), '--configfile', str(nuget.config_path),
               '--packages', str(nuget.packages)]
    commands = [('restore', restore, restore_log), (stage, build, output_log)]
    outcomes = []
    for stage, command, log_path in commands:
        with log_path.open('x') as log:
            step = _run_verified_sdk_step(command, project.parent, nuget, timeout=120, stdout=log)
            if step.process is not None:
                outcomes.append(OfflineBuildStep(stage, command, step.process.returncode, step.seconds))
            if step.verification_error is not None:
                verification = f'verify-{stage}'
                log.write(f'\n{verification} failed: {step.verification_error}\n')
                return OfflineBuildResult(tuple(outcomes), verification_failure=verification)
            assert step.process is not None
            if step.process.returncode:
                break
    return OfflineBuildResult(tuple(outcomes))


def publish_offline_fixture(dotnet: Path, project: Path, *, fixture_name: str) -> Path:
    """Publish a staged fixture with private caches and report the failed SDK or verification stage with its logs."""
    root = project.parent
    published = root / 'publish'
    restore_log = root / 'restore.log'
    publish_log = root / 'publish.log'
    build = run_offline_build(dotnet, project, cache_root=root / 'cache', restore_log=restore_log,
                              output_log=publish_log, publish_to=published)
    if (failed_stage := build.failed_stage) is not None:
        diagnostics = '\n'.join(log.read_text() for log in (restore_log, publish_log) if log.exists())
        raise RuntimeError(f'{fixture_name} {failed_stage} failed:\n{diagnostics}')
    return published


def verify_empty_cache(packages: Path) -> None:
    if any(packages.iterdir()):
        raise ValueError('private NuGet cache is not empty')


def prepared_file_manifest(root: Path) -> dict[str, str]:
    """Hash the full regular-file inventory of a copied replay directory."""
    if root.is_symlink() or not root.is_dir():
        raise ValueError('prepared closure must be a directory')
    manifest = {}
    for member in sorted(root.rglob('*')):
        if member.is_symlink():
            raise ValueError('prepared closure contains a symbolic link')
        if member.is_dir():
            continue
        if not member.is_file():
            raise ValueError('prepared closure contains a non-regular file')
        digest = hashlib.sha256()
        with member.open('rb') as source:
            for block in iter(lambda: source.read(1024 * 1024), b''):
                digest.update(block)
        manifest[member.relative_to(root).as_posix()] = digest.hexdigest()
    return manifest


def verify_prepared_closure(root: Path, manifest: dict[str, str], *,
                            mismatch_message: str = 'prepared closure changed') -> dict[str, str]:
    """Require exact file names and hashes, using the caller's message for an inventory mismatch."""
    observed = prepared_file_manifest(root)
    if observed != manifest:
        raise ValueError(mismatch_message)
    return observed
