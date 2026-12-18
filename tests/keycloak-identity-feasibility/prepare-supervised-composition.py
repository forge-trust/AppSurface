#!/usr/bin/env python3
"""Build copied real web/seed fixtures offline against extracted local packages, with fresh private caches."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import tempfile

from replay_environment import (SDK_VERSION, SUPERVISED_FIXTURE_SHARED_SOURCES, dotnet_host,
                                prepared_file_manifest, render_msbuild_project,
                                render_msbuild_references, run_offline_build, stage_source_file,
                                stage_and_verify_sdk_pin)
from worker_payload import (PURE_LIBRARY, PURE_LIBRARY_MEMBER, composition_reference_hashes, open_package_snapshot,
                            open_worker_package_pair, stage_payload_file, worker_payload_manifest, write_worker_payload)


def restore_package_folders(assets: dict) -> list[Path]:
    """Read the ordered package folders recorded by NuGet restore."""
    folders = assets.get('packageFolders')
    if not isinstance(folders, dict) or not folders:
        raise ValueError('OIDC project.assets.json is missing packageFolders')
    paths = []
    for folder in folders:
        path = Path(folder)
        if not folder or not path.is_absolute():
            raise ValueError(f'OIDC restore package folder is invalid: {folder!r}')
        paths.append(path)
    return paths


def restored_package_archive(library: str, libraries: dict, folders: list[Path]) -> Path:
    """Find the archive in the first restored package directory, in NuGet's folder order."""
    entry = libraries.get(library) if isinstance(libraries, dict) else None
    relative = entry.get('path') if isinstance(entry, dict) else None
    parts = relative.split('/') if isinstance(relative, str) else []
    if (len(parts) != 2 or any(not part or part in ('.', '..') or '\\' in part or ':' in part for part in parts)):
        raise ValueError(f'OIDC restore has an invalid package path for {library}: {relative!r}')
    for folder in folders:
        package_dir = folder.joinpath(*parts)
        if os.path.lexists(package_dir):
            if not package_dir.is_dir():
                raise ValueError(f'OIDC restored package location is not a directory: {package_dir}')
            archive = package_dir / f'{parts[0].lower()}.{parts[1].lower()}.nupkg'
            if not archive.is_file():
                raise ValueError(f'OIDC restored package archive is missing or invalid for {library}: {archive}')
            return archive
    raise ValueError(f'OIDC restored package directory is missing for {library}: {relative}')


def write_success_receipt(evidence, root, dotnet, *, packages, payload, worker_manifest, outcomes, source_hashes):
    browser_manifest = prepared_file_manifest(root / 'browser')
    receipt = {
        'schema': 1,
        'passed': True,
        'root': str(root),
        'sdk': str(dotnet.parent),
        'packages': packages,
        'extractedAssemblies': payload,
        'workerClosure': worker_manifest,
        'commands': outcomes,
        'emptyPackageCache': True,
        'noPackageFeeds': True,
        'projectReferences': [],
        'codeManifest': prepared_file_manifest(root/'code'),
        'sourceHashes': source_hashes,
        'browserManifest': browser_manifest,
        'browserScriptSha256': browser_manifest['supervised-browser.mjs'],
    }
    (evidence/'receipt.json').write_text(json.dumps(receipt, indent=2)+'\n')


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--packages', type=Path, required=True)
    p.add_argument('--evidence', type=Path, required=True)
    p.add_argument('--sdk', type=Path, required=True)
    p.add_argument('--playwright-modules', type=Path, required=True, help='Directory containing playwright and playwright-core')
    p.add_argument('--chromium-engine', type=Path, required=True, help='Root of the pinned Chromium headless shell distribution')
    p.add_argument('--version', required=True)
    p.add_argument('--identity-version', help='Use a coordinated pure Keycloak/adapter pair with an existing OIDC package closure')
    a = p.parse_args()
    dotnet = dotnet_host(a.sdk)
    os.umask(0o077)
    a.evidence.mkdir(parents=True, exist_ok=False)
    repo = Path(__file__).resolve().parents[2]
    sdk_pin_bytes = (repo / 'global.json').read_bytes()
    root = Path(tempfile.mkdtemp(prefix='i888-compose-prepared-', dir='/private/tmp')).resolve()
    stage_and_verify_sdk_pin(dotnet, root, sdk_pin_bytes, required_version=SDK_VERSION)
    for name in ('code', 'source', 'browser'):
        (root/name).mkdir()
    packages = {}
    payload = {}

    def stage_extracted_member(path: Path, member: str, data: bytes) -> None:
        """Stage one assembly and record the digest of the exact bytes copied."""
        name = Path(member).name
        stage_payload_file(root / 'code', name, data, conflict_message=f'conflicting extracted assembly: {name}')
        payload[name] = {'package': path.name, 'member': member, 'sha256': hashlib.sha256(data).hexdigest()}

    def extract(path: Path, members: list[str]) -> None:
        """Stage the selected assemblies and record provenance from one package snapshot."""
        with open_package_snapshot(path) as (archive, package_sha256):
            for member in members:
                stage_extracted_member(path, member, archive.read(member))
        packages[path.name] = package_sha256

    names = ['ForgeTrust.AppSurface.Core','ForgeTrust.AppSurface.Auth','ForgeTrust.AppSurface.Auth.AspNetCore',
             'ForgeTrust.AppSurface.Auth.AspNetCore.Oidc']
    for name in names:
        extract(a.packages / f'{name}.{a.version}.nupkg', [f'lib/net10.0/{name}.dll'])
    identity_version = a.identity_version or a.version
    pure = a.packages / f'{Path(PURE_LIBRARY).stem}.{identity_version}.nupkg'
    adapter = a.packages / f'ForgeTrust.AppSurface.Auth.Aspire.Keycloak.{identity_version}.nupkg'
    with open_worker_package_pair(pure, adapter) as pair:
        pure_bytes, closure = pair.read_payload()
    stage_extracted_member(pure, PURE_LIBRARY_MEMBER, pure_bytes)
    write_worker_payload(root / 'code', closure, reject_existing_mismatch=True)
    packages[pure.name] = pair.pure_sha256
    packages[adapter.name] = pair.adapter_sha256
    assets = json.loads((repo/'Auth/ForgeTrust.AppSurface.Auth.AspNetCore.Oidc/obj/project.assets.json').read_text())
    target = assets.get('targets', {}).get('net10.0')
    if target is None:
        raise ValueError("OIDC project.assets.json is missing the required 'net10.0' target")
    package_folders = restore_package_folders(assets)
    for library, value in target.items():
        if value['type']!='package':
            continue
        members = [member for member in value.get('runtime', {}) if member.endswith('.dll')]
        if members:
            path = restored_package_archive(library, assets.get('libraries', {}), package_folders)
            extract(path, members)
    worker_manifest = worker_payload_manifest(closure)
    reference_hashes = composition_reference_hashes(payload, worker_manifest)
    web_refs = render_msbuild_references(root / 'code' / name for name in reference_hashes)
    outcomes=[]
    shared_sources = {
        name: Path(__file__).with_name(name).read_bytes() for name in SUPERVISED_FIXTURE_SHARED_SOURCES
    }
    source_hashes = {name: hashlib.sha256(contents).hexdigest() for name, contents in shared_sources.items()}
    for folder, references in (('supervised-web', web_refs), ('supervised-seed', '')):
        source=root/'source'/folder
        source.mkdir()
        source_hashes[folder] = stage_source_file(
            Path(__file__).with_name(folder) / 'Program.cs', source / 'Program.cs'
        )
        for name, contents in shared_sources.items():
            (source / name).write_bytes(contents)
        template = Path(__file__).with_name(folder) / 'Fixture.csproj.template'
        project = source/'Fixture.csproj'
        project.write_text(render_msbuild_project(template, references=references))
        cache = source/'build-cache'
        result = run_offline_build(dotnet, project, cache_root=cache, publish_to=source/'publish',
                                   restore_log=a.evidence/(folder+'-restore.log'),
                                   output_log=a.evidence/(folder+'-publish.log'))
        if result.failed_stage is not None:
            raise RuntimeError(folder+' '+result.failed_stage+' failed; inspect saved log')
        outcomes.extend({'command': step.command, 'exitCode': step.exit_code} for step in result.commands)
        for path in (source / 'publish').iterdir():
            if path.suffix in ('.dll', '.json'):
                stage_payload_file(root / 'code', path.name, path.read_bytes(),
                                   conflict_message='fixture replaces candidate bytes')
    for module in ['playwright','playwright-core']:
        shutil.copytree(a.playwright_modules/module,root/'browser/node_modules'/module)
    shutil.copytree(a.chromium_engine,root/'browser/engine')
    shutil.copyfile(Path(__file__).with_name('supervised-browser.mjs'),root/'browser/supervised-browser.mjs')
    write_success_receipt(a.evidence, root, dotnet, packages=packages, payload=payload, worker_manifest=worker_manifest,
                          outcomes=outcomes, source_hashes=source_hashes)
    print(json.dumps({'passed':True,'root':str(root)}))

if __name__=='__main__':
    main()
