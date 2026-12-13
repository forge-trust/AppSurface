#!/usr/bin/env python3
"""Pack the real Keycloak adapter and verify both single-file AppHost publication layouts."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import tempfile
from zipfile import ZipFile

from replay_environment import (OfflineNuGetConfiguration, prepare_offline_nuget, sdk_pin_version,
                                stage_and_verify_sdk_pin, verify_prepared_closure, verify_sdk_version)
from worker_payload import (PURE_LIBRARY, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY, WORKER_PREFIX,
                            WORKER_RUNTIME_CONFIG, open_package_snapshot, read_worker_payload_entries,
                            require_worker_entrypoint, verify_staged_worker_payload, worker_payload_manifest,
                            write_worker_payload)


ADAPTER = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak'
CORE = 'ForgeTrust.AppSurface.Core'
CONFLICTING_WORKER = 'Fixture.Conflicting.RealmReadyWorker'
FIXTURE = Path(__file__).resolve().with_name('packed-worker-single-file')


def stage_consumer(package: ZipFile, payload: dict[str, bytes], common_files: dict[str, bytes],
                   consumer: Path) -> dict[str, str]:
    """Stage one private consumer from the common probe files and package snapshot."""
    consumer.mkdir(parents=True)
    references = consumer / 'references'
    references.mkdir()
    for relative_path, contents in common_files.items():
        (consumer / relative_path).write_bytes(contents)
    adapter = consumer / 'adapter'
    build_root = adapter / 'buildTransitive'
    build_root.mkdir(parents=True)
    for name in (f'{ADAPTER}.props', f'{ADAPTER}.targets'):
        (build_root / name).write_bytes(package.read(f'buildTransitive/{name}'))
    (references / f'{ADAPTER}.dll').write_bytes(package.read(f'lib/net10.0/{ADAPTER}.dll'))
    (references / PURE_LIBRARY).write_bytes(payload[PURE_LIBRARY])
    worker_root = adapter / WORKER_PREFIX
    worker_root.mkdir(parents=True)
    write_worker_payload(worker_root, payload)
    return worker_payload_manifest(payload)


def run_verified_sdk_step(dotnet: Path, arguments: list[str | Path], consumer: Path,
                          nuget: OfflineNuGetConfiguration) -> None:
    """Run an SDK command in the isolated consumer and verify its resulting restore state."""
    subprocess.run([dotnet, *arguments, '-m:1', '-nr:false'],
                   cwd=consumer, env=nuget.environment, check=True, timeout=60)
    nuget.verify_assets(consumer / 'obj/project.assets.json')


def probe_environment(nuget: OfflineNuGetConfiguration, *, extraction_root: Path | None = None) -> dict[str, str]:
    """Use the selected runtime and private caches for a probe without ambient host overrides."""
    overrides = {'DOTNET_ROOT(x86)', 'DOTNET_ADDITIONAL_DEPS', 'DOTNET_SHARED_STORE', 'DOTNET_STARTUP_HOOKS',
                 'DOTNET_RUNTIME_ID', 'DOTNET_ROLL_FORWARD', 'DOTNET_ROLL_FORWARD_TO_PRERELEASE',
                 'DOTNET_BUNDLE_EXTRACT_BASE_DIR'}
    environment = {key: value for key, value in nuget.environment.items()
                   if key not in overrides and not key.startswith('DOTNET_ROOT_')}
    if extraction_root is not None:
        environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = str(extraction_root)
    return environment


def prove_muxer_rejects_worker(dotnet: Path, nuget: OfflineNuGetConfiguration, consumer: Path,
                              root: Path, rid: str) -> None:
    """A real muxer must ignore a complete worker placed beside its private installation."""
    managed = root / 'muxer-control' / 'managed'
    run_verified_sdk_step(dotnet, ['build', '-c', 'Release', '--no-restore', '-o', managed,
                                   f'-p:RuntimeIdentifier={rid}', '-p:PublishSingleFile=false', '-p:UseAppHost=false'],
                          consumer, nuget)
    muxer = managed.parent / 'install'
    muxer.mkdir()
    for name in ('host', 'shared'):
        (muxer / name).symlink_to(dotnet.parent / name, target_is_directory=True)
    host = muxer / dotnet.name
    shutil.copy2(dotnet, host)
    (managed / WORKER_OUTPUT_DIRECTORY).rename(muxer / WORKER_OUTPUT_DIRECTORY)
    subprocess.run([host, managed / f'{ADAPTER}.Tests.dll', '--expect-muxer-rejection'],
                   cwd=root, env=probe_environment(nuget), check=True, timeout=15)


def prove_publish(dotnet: Path, rid: str, package: ZipFile, payload: dict[str, bytes], common_files: dict[str, bytes],
                  root: Path, *, sdk_pin: bytes, self_extract: bool) -> None:
    """Verify the SDK in the private consumer before restoring and publishing one layout offline."""
    layout = 'self-extract' if self_extract else 'bundled'
    consumer = root / 'consumer'
    expected = stage_consumer(package, payload, common_files, consumer)
    stage_and_verify_sdk_pin(dotnet, consumer, sdk_pin)
    nuget = prepare_offline_nuget(dotnet, consumer, root / 'packages')
    private_env = probe_environment(nuget, extraction_root=root / 'extracted')
    publish_settings = [f'-p:RuntimeIdentifier={rid}', f'-p:IncludeAllContentForSelfExtract={str(self_extract).lower()}']
    run_verified_sdk_step(dotnet, ['restore', '--configfile', str(nuget.config_path), *publish_settings],
                          consumer, nuget)
    published = root / 'publish'
    run_verified_sdk_step(dotnet, ['publish', '-c', 'Release', '--no-restore', '-o', published, *publish_settings],
                          consumer, nuget)
    external = published / WORKER_OUTPUT_DIRECTORY
    if (published / f'{ADAPTER}.dll').exists():
        raise ValueError(f'{layout}: expected a bundled adapter assembly')
    verify_prepared_closure(external, expected,
                            mismatch_message=f'{layout}: external worker payload differs from the packed worker')
    print(f'{layout}: default worker DLL, deps, and runtimeconfig names are present; '
          f'all {len(expected)} external files match the packed worker.', flush=True)

    cwd = root / 'unrelated-cwd'
    decoy = cwd / WORKER_OUTPUT_DIRECTORY
    decoy.mkdir(parents=True)
    for name in WORKER_ENTRYPOINT_FILES:
        (decoy / name).write_text('wrong working directory')
    executable = published / f'{ADAPTER}.Tests'
    subprocess.run([executable, layout], cwd=cwd, env=private_env, check=True, timeout=15)
    if self_extract:
        executable = executable.rename(published / dotnet.name)
        subprocess.run([executable, layout], cwd=cwd, env=private_env, check=True, timeout=15)
        print(f'{layout}: lookup also succeeded with the AppHost named {executable.name}.', flush=True)
    runtimeconfig = external / WORKER_RUNTIME_CONFIG
    relocated = root / runtimeconfig.name
    runtimeconfig.rename(relocated)
    try:
        subprocess.run([executable, layout, '--expect-missing-runtimeconfig'],
                       cwd=cwd, env=private_env, check=True, timeout=15)
    finally:
        relocated.rename(runtimeconfig)
    if not self_extract:
        prove_muxer_rejects_worker(dotnet, nuget, consumer, root, rid)


def prove_archive_layouts(dotnet: Path, rid: str, archive: Path, core: Path, worker_publish: Path,
                          root: Path, *, sdk_pin: bytes) -> None:
    """Check the publish tree and both layouts with the same package, probe inputs, and SDK pin."""
    common_files = {
        'Probe.csproj': (FIXTURE / 'Probe.csproj.template').read_bytes(),
        'Program.cs': (FIXTURE / 'Program.cs').read_bytes(),
        f'references/{CORE}.dll': core.read_bytes(),
    }
    with open_package_snapshot(archive) as (package, package_sha256):
        payload = read_worker_payload_entries(package)
        require_worker_entrypoint(payload)
        verify_staged_worker_payload(worker_publish, payload)
        print(f'All {len(payload)} worker files in package {package_sha256} match the isolated publish tree.', flush=True)
        print(f'Using Core from the adapter TargetDir: {core}', flush=True)
        prove_publish(dotnet, rid, package, payload, common_files, root / 'bundled', sdk_pin=sdk_pin, self_extract=False)
        prove_publish(dotnet, rid, package, payload, common_files, root / 'self-extract', sdk_pin=sdk_pin, self_extract=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True, help='Absolute path to the pinned SDK host')
    dotnet = parser.parse_args().dotnet.resolve(strict=True)
    repo = FIXTURE.parents[2]
    sdk_pin = (repo / 'global.json').read_bytes()
    verify_sdk_version(dotnet, repo, sdk_pin_version(sdk_pin))
    platform_id = (platform.system(), platform.machine())
    rid = {('Darwin', 'arm64'): 'osx-arm64', ('Linux', 'x86_64'): 'linux-x64',
           ('Linux', 'aarch64'): 'linux-arm64'}.get(platform_id)
    if rid is None:
        raise ValueError(f'No packed single-file smoke runtime for {platform_id}')
    env = dict(os.environ, DOTNET_ROOT=str(dotnet.parent), DOTNET_CLI_TELEMETRY_OPTOUT='1')
    with tempfile.TemporaryDirectory(prefix='i888-packed-single-file-') as temporary:
        root = Path(temporary).resolve()
        artifacts = root / 'artifacts'
        feed = root / 'feed'
        project = repo / 'Auth' / ADAPTER / f'{ADAPTER}.csproj'
        pack_properties = ['-p:Configuration=Release', f'-p:ArtifactsPath={artifacts}',
                           '-p:PackageVersion=0.0.0-packed-worker-smoke.1',
                           f'-p:AppSurfaceKeycloakRealmReadyWorkerAssemblyName={CONFLICTING_WORKER}',
                           '-p:AppSurfaceKeycloakRealmReadyWorkerPackageDirectory=tools/net10.0/any/consumer-owned',
                           '-p:UseSharedCompilation=false', '-m:1', '-nr:false']
        subprocess.run([dotnet, 'pack', project, '-o', feed, *pack_properties],
                       cwd=repo, env=env, check=True, timeout=240)
        archive, = feed.glob(f'{ADAPTER}.*.nupkg')
        target = subprocess.run([dotnet, 'msbuild', project, '-nologo',
                                 '-target:ResolveRealmReadyWorkerPublishDirectory',
                                 '-getProperty:TargetDir,RealmReadyWorkerPublishDirectory', *pack_properties],
                                cwd=repo, env=env, check=True, capture_output=True, text=True, timeout=30)
        outputs = json.loads(target.stdout)['Properties']
        core = (Path(outputs['TargetDir']) / f'{CORE}.dll').resolve(strict=True)
        worker_publish = Path(outputs['RealmReadyWorkerPublishDirectory']).resolve(strict=True)
        if not core.is_relative_to(artifacts) or not worker_publish.is_relative_to(artifacts):
            raise ValueError('The evaluated adapter output and worker publish directory must stay inside the isolated pack artifacts')
        prove_archive_layouts(dotnet, rid, archive, core, worker_publish, root, sdk_pin=sdk_pin)


if __name__ == '__main__':
    main()
