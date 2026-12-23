"""Exercise the archive's command protocol outside the checkout with no package fallback."""

from __future__ import annotations

import json
import math
from pathlib import Path
import signal
import socket
import subprocess

from replay_environment import prepare_offline_nuget, verify_empty_cache
from worker_consumer_proof import CORE
from worker_payload import (WORKER_ASSEMBLY, WORKER_DEPS_FILE, WORKER_DLL,
                            verify_staged_worker_payload, write_worker_payload)


CONSOLE_ASSEMBLY = 'ForgeTrust.AppSurface.Console'
REQUIRED_WORKER_ASSEMBLIES = (CONSOLE_ASSEMBLY, CORE, 'CliFx')


def verify_worker_dependencies(payload: dict[str, bytes]) -> None:
    """Check the archived runtime target, library graph and files for the shared CLI closure."""
    deps = json.loads(payload[WORKER_DEPS_FILE])
    libraries = deps['libraries']
    targets = deps['targets']
    target = targets[deps['runtimeTarget']['name']]

    def library_name(key: str) -> str:
        name, separator, version = key.rpartition('/')
        if not separator or not name or not version:
            raise ValueError(f'Invalid worker dependency identity: {key}')
        return name

    def check_identity(name: str) -> None:
        # The executable retains its original Aspire.Keycloak assembly identity.
        if name != WORKER_ASSEMBLY and 'aspire' in name.casefold().split('.'):
            raise ValueError(f'Aspire dependency in worker payload: {name}')

    for key in libraries:
        check_identity(library_name(key))
    for entries in targets.values():
        for key, entry in entries.items():
            check_identity(library_name(key))
            for dependency in entry.get('dependencies', {}):
                check_identity(dependency)
    for name in payload:
        leaf = name.rsplit('/', 1)[-1]
        if leaf.endswith('.dll'):
            check_identity(leaf.removesuffix('.dll'))

    for entry in target.values():
        for asset in entry.get('runtime', {}):
            if asset.rsplit('/', 1)[-1] not in payload:
                raise ValueError(f'Missing worker runtime asset: {asset}')
        for asset in entry.get('runtimeTargets', {}):
            if asset not in payload:
                raise ValueError(f'Missing worker platform asset: {asset}')

    for name in REQUIRED_WORKER_ASSEMBLIES:
        matches = [key for key in target if library_name(key) == name]
        if len(matches) != 1 or matches[0] not in libraries:
            raise ValueError(f'Worker runtime target must contain one {name} library')
        runtime = target[matches[0]].get('runtime', {})
        if not any(asset.rsplit('/', 1)[-1] == f'{name}.dll' for asset in runtime):
            raise ValueError(f'Worker runtime target lacks the {name} assembly')


def verify_loaded_worker(receipt: dict, worker: Path) -> None:
    """Require the real command runtime loaded from the archive during a rejected local request."""
    result = receipt['result']
    if result['Ready'] is not False or (result['Code'], result['Stage']) != ('InvalidConfiguration', 'validation'):
        raise ValueError('Expected a validation rejection before any network access')
    loaded = {entry['name']: entry['location'] for entry in receipt['assemblies']}
    for name in REQUIRED_WORKER_ASSEMBLIES:
        if name not in receipt['workerReferences'] or loaded.get(name) != str(worker / f'{name}.dll'):
            raise ValueError(f'Worker did not load its packaged {name} assembly')


def prove_worker_cancellation(command: list[Path], cwd: Path, environment: dict[str, str], interrupt: int) -> None:
    """Wait for the baseline probe to connect locally before interrupting its pending TLS handshake."""
    with socket.create_server(('127.0.0.1', 0)) as server:
        server.settimeout(10)
        settings = {
            'AUTHORITY': f'https://127.0.0.1:{server.getsockname()[1]}/realms/test',
            'CLIENT_ID': 'test', 'SEEDED_USER_NAMES': 'test', 'REALM_IMPORT_DIRECTORY': str(cwd),
            'CALLBACK_PATH': '/signin', 'REDIRECT_URIS': '["http://localhost/signin"]',
            'SIGNED_OUT_CALLBACK_PATH': '/logout', 'POST_LOGOUT_REDIRECT_URIS': '["http://localhost/logout"]',
        }
        inputs = {f'APPSURFACE_KEYCLOAK_REALM_READY_{key}': value for key, value in settings.items()}
        with subprocess.Popen([*command, '--appsurface-keycloak-realm-ready'], cwd=cwd, env=environment | inputs,
                              stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True) as process:
            try:
                with server.accept()[0]:
                    process.send_signal(interrupt)
                    stdout, stderr = process.communicate(timeout=30)
            finally:
                if process.poll() is None:
                    process.kill()
            if (process.returncode, stdout, stderr) != (124, b'', b'AppSurface Keycloak realm-ready gate was cancelled.\n'):
                raise ValueError(f'Worker signal {interrupt} returned {process.returncode}, stdout={stdout!r}, stderr={stderr!r}')


def prove_worker_dispatch(dotnet: Path, payload: dict[str, bytes], root: Path) -> None:
    """Run the archived worker with synthetic inputs and an empty private NuGet cache."""
    verify_worker_dependencies(payload)
    if root.resolve().is_relative_to(Path(__file__).resolve().parents[2]):
        raise ValueError('Worker dispatch proof must run outside the checkout')
    root.mkdir(parents=True)
    worker = root / 'worker'
    worker.mkdir()
    write_worker_payload(worker, payload)
    verify_staged_worker_payload(worker, payload)
    cwd = root / 'unrelated-cwd'
    cwd.mkdir()
    nuget = prepare_offline_nuget(dotnet, cwd, root / 'packages')
    home = root / 'home'
    temporary = root / 'tmp'
    home.mkdir()
    temporary.mkdir()
    # Pass only the private runtime and cache settings. Never inherit real worker bindings or host overrides.
    environment = {key: nuget.environment[key] for key in (
        'DOTNET_ROOT', 'NUGET_PACKAGES', 'NUGET_HTTP_CACHE_PATH', 'NUGET_SCRATCH')}
    environment.update(HOME=str(home), TMPDIR=str(temporary), DOTNET_MULTILEVEL_LOOKUP='0')
    command = [dotnet, worker / WORKER_DLL]

    def expect(exit_code: int, stderr: bytes, *arguments: str) -> None:
        verify_empty_cache(nuget.packages)
        result = subprocess.run([*command, *arguments], cwd=cwd, env=environment, capture_output=True, timeout=30)
        verify_empty_cache(nuget.packages)
        if (result.returncode, result.stdout, result.stderr) != (exit_code, b'', stderr):
            raise ValueError(f'Worker {arguments[0]} returned {result.returncode}, '
                             f'stdout={result.stdout!r}, stderr={result.stderr!r}')

    expect(1, b'', '--unknown-synthetic-mode')
    expect(1, b'AppSurface Keycloak realm-ready gate failed. Code: ASKEYC001.\n',
           '--appsurface-keycloak-realm-ready')
    # An incomplete anchor is rejected without opening a declaration or starting custody.
    expect(1, b'', '--appsurface-keycloak-memory-anchor')

    case = root / 'reconciliation'
    case.mkdir()
    receipt = case / 'result.json'
    receipt.write_bytes(b'previous synthetic receipt')
    expect(70, b'AppSurface Keycloak realm-ready gate failed. Code: WorkerBoundaryFailure.\n',
           '--appsurface-keycloak-reconcile', str(case / 'missing-desired.json'),
           str(case / 'missing-bindings.json'), str(receipt))
    receipt_bytes = receipt.read_bytes()
    document = json.loads(receipt_bytes)
    if not isinstance(document, dict) or set(document) != {'code', 'stage', 'type', 'elapsedSeconds', 'workerExecutionSeconds'}:
        raise ValueError('Worker failure receipt has unexpected fields')
    seconds = document['workerExecutionSeconds']
    if (document['code'] != 'WorkerBoundaryFailure' or document['stage'] != 'configuration'
            or document['type'] != 'InvalidDataException' or type(seconds) not in (int, float)
            or type(document['elapsedSeconds']) not in (int, float)
            or not math.isfinite(seconds) or seconds < 0 or document['elapsedSeconds'] != seconds
            or set(case.iterdir()) != {receipt}):
        raise ValueError('Worker failure receipt or staging does not match the contract')
    expect(70, b'AppSurface Keycloak realm-ready gate failed. Code: WorkerBoundaryFailure.\n',
           '--appsurface-keycloak-reconcile', str(case / 'missing-desired.json'),
           str(case / 'missing-bindings.json'), str(case))
    if set(case.iterdir()) != {receipt} or receipt.read_bytes() != receipt_bytes:
        raise ValueError('Worker changed files for an invalid receipt destination')

    # Plain HTTP fails the worker's origin check before any Admin API call. This produces a real
    # result envelope, including the loaded assembly paths, even with no Keycloak server.
    desired = cwd / '--help'
    bindings = cwd / '--version'
    desired.write_text('{}')
    bindings.write_text('{"baseAddress":"http://127.0.0.1/","adminUsername":"test","adminPassword":"test"}')
    bindings.chmod(0o400)
    expect(20, b'AppSurface Keycloak reconciliation: InvalidConfiguration/validation.\n',
           '--appsurface-keycloak-reconcile', desired.name, bindings.name, str(receipt))
    verify_loaded_worker(json.loads(receipt.read_bytes()), worker)
    for interrupt in (signal.SIGTERM, signal.SIGINT):
        prove_worker_cancellation(command, cwd, environment, interrupt)
    verify_empty_cache(nuget.packages)
    verify_staged_worker_payload(worker, payload)
    print('Archived worker: Aspire-free Console closure, machine diagnostics, receipts and signals verified.', flush=True)
