#!/usr/bin/env python3
"""Prepare a copied normal-API AppHost with extracted candidate bytes and offline Aspire prerequisites."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import tempfile
from xml.etree import ElementTree

from replay_environment import (NORMAL_REPLAY_APPHOST_ASSEMBLY, NORMAL_REPLAY_APPHOST_DLL,
                                NORMAL_REPLAY_CLOSURE_DIRECTORIES, SDK_VERSION, dotnet_host, is_successful_preparation,
                                prepared_file_manifest, read_json_receipt, render_msbuild_references,
                                run_offline_build, stage_and_verify_sdk_pin, stage_source_file,
                                verify_prepared_closure)
from worker_payload import PURE_LIBRARY, WORKER_OUTPUT_DIRECTORY, open_worker_package_pair, write_worker_payload

def sha(p):return hashlib.sha256(p.read_bytes()).hexdigest()


def read_verified_fixture_contract(composition: dict, source: Path) -> tuple[bytes, str]:
    """Read the shared fixture contract once and verify it matches composition provenance."""
    source_hashes = composition.get('sourceHashes')
    expected = source_hashes.get('SeedReceipt.cs') if isinstance(source_hashes, dict) else None
    if not isinstance(expected, str) or not expected:
        raise ValueError("Composition preparation receipt is missing sourceHashes['SeedReceipt.cs']. "
                         'Regenerate matching composition preparation.')
    try:
        contents = source.read_bytes()
    except OSError as error:
        raise ValueError('Shared SeedReceipt.cs fixture source is unavailable. Regenerate matching composition preparation.') from error
    digest = hashlib.sha256(contents).hexdigest()
    if digest != expected:
        raise ValueError("Shared SeedReceipt.cs does not match composition preparation sourceHashes['SeedReceipt.cs']. "
                         'Regenerate matching composition preparation.')
    return contents, digest


def stage_candidate_packages(pure_archive: Path, adapter_archive: Path, host: Path) -> tuple[str, str]:
    """Stage the candidate AppHost dependencies and return the pure and adapter SHA-256 digests in that order."""
    adapter_library = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak.dll'
    with open_worker_package_pair(pure_archive, adapter_archive) as pair:
        pure, worker_payload = pair.read_payload()
        adapter = pair.adapter_package.read('lib/net10.0/' + adapter_library)

    (host / adapter_library).write_bytes(adapter)
    (host / PURE_LIBRARY).write_bytes(pure)
    write_worker_payload(host / WORKER_OUTPUT_DIRECTORY, worker_payload)
    return pair.pure_sha256, pair.adapter_sha256


def stage_verified_composition(composition: dict, root: Path) -> bool:
    """Stage and verify composition inputs, returning whether the full browser manifest was verified."""
    prepared = Path(composition['root'])
    payload = root / 'payload'
    browser = root / 'browser'
    shutil.copytree(prepared / 'code', payload)
    verify_prepared_closure(payload, composition['codeManifest'])
    shutil.copytree(prepared / 'browser', browser)
    if sha(browser / 'supervised-browser.mjs') != composition['browserScriptSha256']:
        raise ValueError('prepared browser driver changed')
    if 'browserManifest' not in composition:
        return False
    verify_prepared_closure(browser, composition['browserManifest'])
    return True


def stage_acceptance_bootstrap(bootstrap: Path, packages: Path, root: Path) -> str:
    """Copy the qualified AppHost closure and native tools for its restored Aspire version."""
    project = ElementTree.parse(bootstrap / 'AcceptanceAppHost.csproj')
    assembly_names = [element.text for element in project.findall('./PropertyGroup/AssemblyName')]
    if assembly_names != [NORMAL_REPLAY_APPHOST_ASSEMBLY]:
        raise ValueError(f'acceptance bootstrap AssemblyName must be {NORMAL_REPLAY_APPHOST_ASSEMBLY}')

    sdk_pins = project.findall("./Sdk[@Name='Aspire.AppHost.Sdk']")
    pin = sdk_pins[0].get('Version', '') if len(sdk_pins) == 1 else ''
    if not pin or pin in ('.', '..') or '/' in pin or '\\' in pin:
        raise ValueError('acceptance bootstrap requires one explicit Aspire.AppHost.Sdk version')

    assets = json.loads((bootstrap / 'obj' / 'project.assets.json').read_text())
    target = assets.get('targets', {}).get('net10.0', {})
    restored_versions = []
    for entry in target:
        name, _, version = entry.partition('/')
        if name.casefold() == 'aspire.hosting.apphost':
            restored_versions.append(version)

    if restored_versions != [pin]:
        raise ValueError(f'acceptance bootstrap Aspire SDK pin {pin} does not match '
                         f'restored Aspire.Hosting.AppHost versions {restored_versions}')

    shutil.copytree(bootstrap / 'bin/Release/net10.0', root / 'host', dirs_exist_ok=True)
    shutil.copytree(packages / 'aspire.hosting.orchestration.osx-arm64' / pin / 'tools', root / 'dcp')
    shutil.copytree(packages / 'aspire.dashboard.sdk.osx-arm64' / pin / 'tools', root / 'dashboard')
    return pin


def stage_lifecycle_probe(dotnet: Path, root: Path, evidence: Path) -> dict:
    """Build the framework-only lifecycle probe offline and describe the staged outputs."""
    assembly_name = 'LifecycleProbe'
    payload_probe = root / 'payload' / f'{assembly_name}.dll'
    destinations = (
        payload_probe,
        payload_probe.with_suffix('.deps.json'),
        payload_probe.with_suffix('.runtimeconfig.json'),
    )
    for destination in destinations:
        if os.path.lexists(destination):
            raise ValueError(f'payload already contains {destination.name}')

    source_directory = root / 'probe-source'
    source_directory.mkdir()
    source_digest = stage_source_file(
        Path(__file__).with_name('lifecycle-probe') / 'Program.cs', source_directory / 'Program.cs',
    )
    project = source_directory / f'{assembly_name}.csproj'
    project.write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
        f'<OutputType>Exe</OutputType><AssemblyName>{assembly_name}</AssemblyName>'
        '<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><UseAppHost>false</UseAppHost>'
        '<TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>'
    )
    result = run_offline_build(
        dotnet, project, cache_root=root / 'probe-build',
        restore_log=evidence / 'lifecycle-probe-restore.log',
        output_log=evidence / 'lifecycle-probe-build.log',
    )
    if result.failed_stage is not None:
        raise RuntimeError('lifecycle probe ' + result.failed_stage + ' failed')

    output = source_directory / 'bin/Release/net10.0'
    for destination in destinations:
        with (output / destination.name).open('rb') as source, destination.open('xb') as target:
            shutil.copyfileobj(source, target)

    return {
        'sourcePath': 'tests/keycloak-identity-feasibility/lifecycle-probe/Program.cs',
        'sourceSha256': source_digest,
        'projectSha256': sha(project),
        'nugetConfigSha256': sha(project.with_name('NuGet.Config')),
        'assemblySha256': sha(payload_probe),
        'targetFramework': 'net10.0',
        'sdkVersion': SDK_VERSION,
        'commands': [{'stage': step.stage, 'exit': step.exit_code} for step in result.commands],
        'frameworkOnly': True,
        'packageLibraries': [],
        'emptyPrivateCache': True,
        'noPackageFeeds': True,
        'compiledOutsideCheckout': True,
    }


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument('--pure',type=Path,required=True);p.add_argument('--adapter',type=Path,required=True)
    p.add_argument('--composition-preparation',type=Path,required=True);p.add_argument('--evidence',type=Path,required=True)
    p.add_argument('--sdk', type=Path, help='Pinned .NET SDK root, required for older composition receipts')
    p.add_argument('--aspire-packages', type=Path, required=True, help='NuGet package directory containing the pinned Aspire native tools')
    a=p.parse_args();os.umask(0o077)
    composition_receipt = read_json_receipt(a.composition_preparation)
    composition = composition_receipt.value
    if not is_successful_preparation(composition):
        raise ValueError('composition preparation receipt must contain schema 1 and passed true')
    fixture_contract_bytes, fixture_contract_sha256 = read_verified_fixture_contract(
        composition, Path(__file__).with_name('SeedReceipt.cs')
    )
    a.evidence.mkdir(exist_ok=False,parents=True)
    dotnet = dotnet_host(a.sdk, composition.get('sdk'))
    aspire_packages = a.aspire_packages.resolve(strict=True)
    repo=Path(__file__).resolve().parents[2]
    sdk_pin_bytes = (repo / 'global.json').read_bytes()
    root=Path(tempfile.mkdtemp(prefix='i888-normal-prepared-',dir='/private/tmp')).resolve()
    stage_and_verify_sdk_pin(dotnet, root, sdk_pin_bytes, required_version=SDK_VERSION)
    for name in ('host', 'source'):
        (root/name).mkdir()
    bootstrap=repo/'tests/keycloak-identity-feasibility/acceptance-apphost'
    aspire_version = stage_acceptance_bootstrap(bootstrap, aspire_packages, root)
    for old in (root/'host').glob(WORKER_OUTPUT_DIRECTORY + '*'):
        if old.is_dir():shutil.rmtree(old)
    pure_sha256, adapter_sha256 = stage_candidate_packages(a.pure, a.adapter, root / 'host')
    composition_browser_manifest_verified = stage_verified_composition(composition, root)
    shutil.copyfile(root / 'host' / PURE_LIBRARY, root / 'payload' / PURE_LIBRARY)
    source_sha256 = stage_source_file(
        Path(__file__).with_name('normal-supervised-apphost') / 'Program.cs', root / 'source' / 'Program.cs'
    )
    (root / 'source' / 'SeedReceipt.cs').write_bytes(fixture_contract_bytes)
    metadata={'dcpclipath':str(root/'dcp/dcp'),'dcpextensionpaths':str(root/'dcp'),'apphostprojectpath':str(root/'source'),
              'apphostprojectname':'Normal.csproj','aspiredashboardpath':str(root/'dashboard/Aspire.Dashboard.dll')}
    (root/'source/Metadata.cs').write_text('using System.Reflection;\n'+''.join('[assembly: AssemblyMetadata('+json.dumps(k)+','+json.dumps(v)+')]\n' for k,v in metadata.items()))
    references = render_msbuild_references(
        (dll for dll in (root / 'host').glob('*.dll') if dll.name != NORMAL_REPLAY_APPHOST_DLL), copy_local=False
    )
    project=root/'source/Normal.csproj'
    project.write_text(
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType>'
        f'<AssemblyName>{NORMAL_REPLAY_APPHOST_ASSEMBLY}</AssemblyName><AssemblyVersion>0.2.0.0</AssemblyVersion>'
        '<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><GenerateDependencyFile>false</GenerateDependencyFile>'
        '<GenerateRuntimeConfigurationFiles>false</GenerateRuntimeConfigurationFiles><UseAppHost>false</UseAppHost>'
        '</PropertyGroup><ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App"/>'
        + references + '</ItemGroup></Project>'
    )
    apphost_cache = root/'apphost-build'
    result = run_offline_build(dotnet, project, cache_root=apphost_cache,
                               restore_log=a.evidence/'restore.log', output_log=a.evidence/'build.log')
    if result.failed_stage is not None:
        raise RuntimeError(result.failed_stage + ' failed')
    commands = [{'stage': step.stage, 'exit': step.exit_code} for step in result.commands]
    shutil.copyfile(root / 'source/bin/Release/net10.0' / NORMAL_REPLAY_APPHOST_DLL,
                    root / 'host' / NORMAL_REPLAY_APPHOST_DLL)
    probe_manifest = stage_lifecycle_probe(dotnet, root, a.evidence)
    (a.evidence/'lifecycle-probe-manifest.json').write_text(json.dumps(probe_manifest,indent=2)+'\n')
    receipt={'schema':1,'passed':True,'root':str(root),'sdk':str(dotnet.parent),
             'purePackageSha256':pure_sha256,'adapterPackageSha256':adapter_sha256,
             'sourceSha256':source_sha256,'fixtureContractSha256':fixture_contract_sha256,
             'commands':commands,'emptyPackageCache':True,'noPackageFeeds':True,
             'lifecycleProbe':probe_manifest,
             'compositionPreparationSha256':composition_receipt.sha256,
             'compositionBrowserManifestVerified':composition_browser_manifest_verified,
             **{kind+'Manifest':prepared_file_manifest(root/kind) for kind in NORMAL_REPLAY_CLOSURE_DIRECTORIES},
             'prerequisites':f'copied existing Aspire{aspire_version} closure,DCP,dashboard; complete package archives separately recorded in prior preparation',
             'noClaim':['installed consumer restore','clean CLI home','supported cross-platform API acceptance']}
    (a.evidence/'receipt.json').write_text(json.dumps(receipt,indent=2)+'\n');print(json.dumps({'passed':True,'root':str(root)}))

if __name__=='__main__':main()
