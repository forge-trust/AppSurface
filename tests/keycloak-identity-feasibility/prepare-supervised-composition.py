#!/usr/bin/env python3
"""Build copied real web/seed fixtures offline against extracted local packages, with fresh private caches."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import tempfile

from replay_environment import dotnet_host, prepared_file_manifest, run_offline_build, verify_sdk_version
from worker_payload import (PURE_LIBRARY, PURE_LIBRARY_MEMBER, WORKER_ASSEMBLY, open_package_snapshot,
                            read_paired_worker_payload, stage_payload_file, write_worker_payload)

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write_success_receipt(evidence, root, dotnet, packages, payload, closure, outcomes):
    browser_manifest = prepared_file_manifest(root / 'browser')
    receipt = {
        'schema': 1,
        'passed': True,
        'root': str(root),
        'sdk': str(dotnet.parent),
        'packages': packages,
        'extractedAssemblies': payload,
        'workerClosure': {name: hashlib.sha256(data).hexdigest() for name, data in closure.items()},
        'commands': outcomes,
        'emptyPackageCache': True,
        'noPackageFeeds': True,
        'projectReferences': [],
        'codeManifest': prepared_file_manifest(root/'code'),
        'sourceHashes': {
            folder: sha(root/'source'/folder/'Program.cs')
            for folder in ['supervised-web', 'supervised-seed']
        },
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
    root = Path(tempfile.mkdtemp(prefix='i888-compose-prepared-', dir='/private/tmp')).resolve()
    verify_sdk_version(dotnet, root)
    for name in ('code', 'source', 'browser'):
        (root/name).mkdir()
    repo = Path(__file__).resolve().parents[2]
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
    with (
        open_package_snapshot(pure) as (pure_package, pure_sha256),
        open_package_snapshot(adapter) as (adapter_package, adapter_sha256),
    ):
        pure_bytes, closure = read_paired_worker_payload(pure_package, adapter_package)
    stage_extracted_member(pure, PURE_LIBRARY_MEMBER, pure_bytes)
    write_worker_payload(root / 'code', closure, reject_existing_mismatch=True)
    packages[pure.name] = pure_sha256
    packages[adapter.name] = adapter_sha256
    assets = json.loads((repo/'Auth/ForgeTrust.AppSurface.Auth.AspNetCore.Oidc/obj/project.assets.json').read_text())
    target = next(iter(assets['targets'].values()))
    package_cache = Path(os.environ['NUGET_PACKAGES'])
    for library, value in target.items():
        if value['type']!='package':
            continue
        package_dir = package_cache/assets['libraries'][library]['path']
        path = package_dir/(library.replace('/','.').lower()+'.nupkg')
        members = [member for member in value.get('runtime', {}) if member.endswith('.dll')]
        if members:
            extract(path, members)
    outcomes=[]
    for folder,assembly,web in [('supervised-web','SupervisedWeb',True),('supervised-seed','SupervisedSeed',False)]:
        source=root/'source'/folder
        source.mkdir()
        shutil.copyfile(Path(__file__).with_name(folder)/'Program.cs',source/'Program.cs')
        refs=''.join('<Reference Include="'+dll.stem+'"><HintPath>'+str(dll)+'</HintPath></Reference>' for dll in (root/'code').glob('*.dll')
                     if dll.stem!=WORKER_ASSEMBLY)
        project = source/'Fixture.csproj'
        project.write_text('<Project Sdk="Microsoft.NET.Sdk'+('.Web' if web else '')+'"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><AssemblyName>'+assembly+'</AssemblyName><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><UseAppHost>false</UseAppHost><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup><ItemGroup>'+refs+'</ItemGroup></Project>')
        cache = source/'build-cache'
        result = run_offline_build(dotnet, project, cache_root=cache, publish_to=source/'publish',
                                   logs=(a.evidence/(folder+'-restore.log'), a.evidence/(folder+'-publish.log')))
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
    write_success_receipt(a.evidence, root, dotnet, packages, payload, closure, outcomes)
    print(json.dumps({'passed':True,'root':str(root)}))

if __name__=='__main__':
    main()
