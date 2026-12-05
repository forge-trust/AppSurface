"""Load the exact recursive worker payload from a candidate adapter archive."""

from __future__ import annotations

from collections.abc import Iterator
from contextlib import contextmanager
import hashlib
from io import BytesIO
from pathlib import Path, PurePosixPath
from zipfile import ZipFile

from replay_environment import prepared_file_manifest


WORKER_PREFIX = 'tools/net10.0/any/realm-ready/'
# Keep the expected consumer layout independent of the MSBuild defaults under test.
WORKER_OUTPUT_DIRECTORY = 'appsurface-keycloak-realm-ready'
PURE_LIBRARY = 'ForgeTrust.AppSurface.Auth.Keycloak.dll'
PURE_LIBRARY_MEMBER = 'lib/net10.0/' + PURE_LIBRARY
WORKER_ASSEMBLY = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker'
WORKER_RUNTIME_CONFIG = f'{WORKER_ASSEMBLY}.runtimeconfig.json'
WORKER_ENTRYPOINT_FILES = (
    f'{WORKER_ASSEMBLY}.dll',
    f'{WORKER_ASSEMBLY}.deps.json',
    WORKER_RUNTIME_CONFIG,
)


@contextmanager
def open_package_snapshot(archive: Path) -> Iterator[tuple[ZipFile, str]]:
    """Yield a ZIP reader and the SHA-256 of its exact input bytes.

    Take one private snapshot before reading any members. A later repack at the
    same path cannot change the ZIP reader or the digest used in a receipt.
    """
    data = archive.read_bytes()
    with BytesIO(data) as contents, ZipFile(contents) as package:
        yield package, hashlib.sha256(data).hexdigest()


def read_worker_payload_entries(package: ZipFile) -> dict[str, bytes]:
    """Read file members using canonical ZIP paths and unique relative names."""
    payload = {}
    for member in package.infolist():
        if not member.filename.startswith(WORKER_PREFIX) or member.is_dir():
            continue
        name = member.filename.removeprefix(WORKER_PREFIX)
        relative = PurePosixPath(name)
        if relative.is_absolute() or any(part in ('', '.', '..') for part in name.split('/')) or '\\' in name:
            raise ValueError('unsafe package entry')
        if name in payload:
            raise ValueError('duplicate worker payload entry')
        payload[name] = package.read(member)
    if not payload:
        raise ValueError('candidate archive has no worker payload')
    return payload


def require_worker_entrypoint(payload: dict[str, bytes]) -> None:
    """Require the files needed to launch the packed worker as a .NET application."""
    missing = [name for name in WORKER_ENTRYPOINT_FILES if name not in payload]
    if missing:
        raise ValueError('packed worker is missing entry-point files: ' + ', '.join(missing))


def read_paired_worker_payload(pure_package: ZipFile, adapter_package: ZipFile) -> tuple[bytes, dict[str, bytes]]:
    """Read the standalone DLL and worker closure from the already-open package snapshots.

    The worker must contain the same pure Keycloak DLL. Callers can read other
    adapter members and record digests from these same snapshots.
    """
    pure = pure_package.read(PURE_LIBRARY_MEMBER)
    payload = read_worker_payload_entries(adapter_package)
    if payload.get(PURE_LIBRARY) != pure:
        raise ValueError('candidate pure and recursive worker closure differ')
    require_worker_entrypoint(payload)
    return pure, payload


def worker_payload_target(root: Path, member: str | PurePosixPath) -> Path:
    """Resolve a worker file inside its staging root, including existing parent links."""
    relative = Path(member)
    if not relative.parts or relative.is_absolute() or '..' in relative.parts:
        raise ValueError('unsafe package entry')
    target = (root / relative).resolve()
    if target == root or not target.is_relative_to(root):
        raise ValueError('unsafe package entry')
    return target


def stage_payload_file(root: Path, member: str, data: bytes, *, conflict_message: str | None) -> None:
    """Write beneath the staging root. A conflict message requires any existing bytes to match."""
    target = worker_payload_target(root, member)
    if conflict_message is not None and target.exists() and target.read_bytes() != data:
        raise ValueError(conflict_message)
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_bytes(data)


def write_worker_payload(root: Path, payload: dict[str, bytes], *, reject_existing_mismatch: bool = False) -> None:
    """Write worker files beneath their staging root, optionally rejecting conflicting files."""
    conflict_message = 'worker/pure candidate mismatch' if reject_existing_mismatch else None
    for name, data in payload.items():
        stage_payload_file(root, name, data, conflict_message=conflict_message)


def worker_payload_manifest(payload: dict[str, bytes]) -> dict[str, str]:
    """Hash the expected worker files by relative path from the supplied bytes."""
    return {name: hashlib.sha256(data).hexdigest() for name, data in sorted(payload.items())}


def verify_staged_worker_payload(root: Path, payload: dict[str, bytes]) -> None:
    """Require the exact regular-file inventory and hashes from the worker archive."""
    if prepared_file_manifest(root) != worker_payload_manifest(payload):
        raise ValueError('staged worker payload differs from archive')
