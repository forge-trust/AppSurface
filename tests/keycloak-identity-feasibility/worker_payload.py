"""Load the exact recursive worker payload from a candidate adapter archive."""

from __future__ import annotations

from collections.abc import Callable, Iterator
from contextlib import contextmanager
from dataclasses import dataclass
import hashlib
from io import BytesIO
from pathlib import Path, PurePosixPath
from zipfile import ZipFile

from replay_environment import verify_prepared_closure


WORKER_PREFIX = 'tools/net10.0/any/realm-ready/'
# Keep the expected consumer layout independent of the MSBuild defaults under test.
WORKER_OUTPUT_DIRECTORY = 'appsurface-keycloak-realm-ready'
PURE_LIBRARY = 'ForgeTrust.AppSurface.Auth.Keycloak.dll'
PURE_LIBRARY_MEMBER = 'lib/net10.0/' + PURE_LIBRARY
WORKER_ASSEMBLY = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak.RealmReadyWorker'
WORKER_DLL = f'{WORKER_ASSEMBLY}.dll'
WORKER_DEPS_FILE = f'{WORKER_ASSEMBLY}.deps.json'
WORKER_RUNTIME_CONFIG = f'{WORKER_ASSEMBLY}.runtimeconfig.json'
WORKER_ENTRYPOINT_FILES = (WORKER_DLL, WORKER_DEPS_FILE, WORKER_RUNTIME_CONFIG)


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


@dataclass(frozen=True)
class WorkerPackagePair:
    """The open pure and adapter archive snapshots and the digests of those bytes."""

    pure_package: ZipFile
    pure_sha256: str
    adapter_package: ZipFile
    adapter_sha256: str

    def read_payload(self) -> tuple[bytes, dict[str, bytes]]:
        """Qualify the standalone DLL and matching executable worker closure."""
        pure = self.pure_package.read(PURE_LIBRARY_MEMBER)
        payload = read_worker_payload_entries(self.adapter_package)
        if payload.get(PURE_LIBRARY) != pure:
            raise ValueError('candidate pure and recursive worker closure differ')
        require_worker_entrypoint(payload)
        return pure, payload


@contextmanager
def open_worker_package_pair(pure_archive: Path, adapter_archive: Path, *,
                             record_pure_digest: Callable[[str], None] | None = None) -> Iterator[WorkerPackagePair]:
    """Open coordinated snapshots for payload and adapter member reads within the context.

    A replay failure receipt can record the pure digest before opening the adapter.
    Both digests are available as soon as the pair opens, even if payload qualification fails.
    """
    with open_package_snapshot(pure_archive) as (pure_package, pure_sha256):
        if record_pure_digest is not None:
            record_pure_digest(pure_sha256)
        with open_package_snapshot(adapter_archive) as (adapter_package, adapter_sha256):
            yield WorkerPackagePair(pure_package, pure_sha256, adapter_package, adapter_sha256)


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


def composition_reference_hashes(extracted: dict[str, dict[str, str]], worker: dict[str, str]) -> dict[str, str]:
    """Select top-level library bytes contributed by the package and worker inventories."""
    references = {name: assembly['sha256'] for name, assembly in extracted.items() if name != WORKER_DLL}
    for name, digest in worker.items():
        if '/' not in name and name.endswith('.dll') and name != WORKER_DLL:
            if references.setdefault(name, digest) != digest:
                raise ValueError(f'conflicting composition reference hashes: {name}')
    for name in references:
        if '/' in name or '\\' in name or not name.endswith('.dll'):
            raise ValueError(f'invalid composition reference name: {name}')
    return dict(sorted(references.items()))


def contains_worker_payload(runtime_manifest: dict[str, str], worker_manifest: dict[str, str]) -> bool:
    """Require every archived worker path and hash in the observed tree with its reader overlay."""
    return all(runtime_manifest.get(name) == digest for name, digest in worker_manifest.items())


def verify_staged_worker_payload(root: Path, payload: dict[str, bytes]) -> None:
    """Require the exact regular-file inventory and hashes from the worker archive."""
    verify_prepared_closure(root, worker_payload_manifest(payload),
                            mismatch_message='staged worker payload differs from archive')
