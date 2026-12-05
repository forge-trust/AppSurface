#!/usr/bin/env python3
"""Pack the real Keycloak adapter and verify both single-file AppHost publication layouts."""

import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import tempfile
from zipfile import ZipFile

from replay_environment import prepare_offline_nuget, prepared_file_manifest, verify_sdk_version
from worker_payload import (PURE_LIBRARY, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY, WORKER_PREFIX,
                            WORKER_RUNTIME_CONFIG, open_package_snapshot, read_worker_payload_entries,
                            require_worker_entrypoint, verify_staged_worker_payload, worker_payload_manifest,
                            write_worker_payload)


ADAPTER = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak'
CORE = 'ForgeTrust.AppSurface.Core'
CONFLICTING_WORKER = 'Fixture.Conflicting.RealmReadyWorker'
FIXTURE = Path(__file__).resolve().with_name('packed-worker-single-file')


def stage_consumer(package: ZipFile, payload: dict[str, bytes], core: Path, consumer: Path) -> dict[str, str]:
    """Stage the shipped publish target and validated worker payload from one package snapshot."""
    consumer.mkdir(parents=True)
    shutil.copyfile(FIXTURE / 'Probe.csproj.template', consumer / 'Probe.csproj')
    shutil.copyfile(FIXTURE / 'Program.cs', consumer / 'Program.cs')
    references = consumer / 'references'
    references.mkdir()
    adapter = consumer / 'adapter'
    build_root = adapter / 'buildTransitive'
    build_root.mkdir(parents=True)
    for name in (f'{ADAPTER}.props', f'{ADAPTER}.targets'):
        (build_root / name).write_bytes(package.read(f'buildTransitive/{name}'))
    (references / f'{ADAPTER}.dll').write_bytes(package.read(f'lib/net10.0/{ADAPTER}.dll'))
    (references / PURE_LIBRARY).write_bytes(payload[PURE_LIBRARY])
    shutil.copyfile(core, references / core.name)
    worker_root = adapter / WORKER_PREFIX
    worker_root.mkdir(parents=True)
    write_worker_payload(worker_root, payload)
    return worker_payload_manifest(payload)


def prove_muxer_rejects_worker(dotnet: Path, env: dict[str, str], consumer: Path,
                              root: Path, rid: str) -> None:
    """A real muxer must ignore a complete worker placed beside its private installation."""
    managed = root / 'muxer-control' / 'managed'
    subprocess.run([dotnet, 'build', '-c', 'Release', '--no-restore', '-o', managed,
                    f'-p:RuntimeIdentifier={rid}', '-p:PublishSingleFile=false', '-p:UseAppHost=false', '-m:1', '-nr:false'],
                   cwd=consumer, env=env, check=True, timeout=60)
    muxer = managed.parent / 'install'
    muxer.mkdir()
    for name in ('host', 'shared'):
        (muxer / name).symlink_to(dotnet.parent / name, target_is_directory=True)
    host = muxer / dotnet.name
    shutil.copy2(dotnet, host)
    (managed / WORKER_OUTPUT_DIRECTORY).rename(muxer / WORKER_OUTPUT_DIRECTORY)
    subprocess.run([host, managed / f'{ADAPTER}.Tests.dll', '--expect-muxer-rejection'],
                   cwd=root, env=env, check=True, timeout=15)


def prove_publish(dotnet: Path, rid: str, package: ZipFile, payload: dict[str, bytes], core: Path,
                  root: Path, *, self_extract: bool) -> None:
    """Restore offline, publish one layout, and exercise the real adapter's success and failure paths."""
    layout = 'self-extract' if self_extract else 'bundled'
    consumer = root / 'consumer'
    expected = stage_consumer(package, payload, core, consumer)
    nuget = prepare_offline_nuget(dotnet, consumer, root / 'packages')
    private_env = dict(nuget.environment, DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(root / 'extracted'))
    publish_settings = [f'-p:RuntimeIdentifier={rid}', f'-p:IncludeAllContentForSelfExtract={str(self_extract).lower()}',
                        '-m:1', '-nr:false']
    subprocess.run([dotnet, 'restore', '--configfile', str(nuget.config_path), *publish_settings],
                   cwd=consumer, env=private_env, check=True, timeout=60)
    nuget.verify_assets(consumer / 'obj/project.assets.json')
    published = root / 'publish'
    subprocess.run([dotnet, 'publish', '-c', 'Release', '--no-restore', '-o', published, *publish_settings],
                   cwd=consumer, env=private_env, check=True, timeout=60)
    external = published / WORKER_OUTPUT_DIRECTORY
    if (published / f'{ADAPTER}.dll').exists() or prepared_file_manifest(external) != expected:
        raise ValueError(f'{layout}: expected a bundled adapter and the exact external worker payload')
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
        prove_muxer_rejects_worker(dotnet, private_env, consumer, root, rid)


def prove_archive_layouts(dotnet: Path, rid: str, archive: Path, core: Path, worker_publish: Path,
                          root: Path) -> None:
    """Check the publish tree and both single-file layouts against the same package bytes."""
    with open_package_snapshot(archive) as (package, package_sha256):
        payload = read_worker_payload_entries(package)
        require_worker_entrypoint(payload)
        verify_staged_worker_payload(worker_publish, payload)
        print(f'All {len(payload)} worker files in package {package_sha256} match the isolated publish tree.', flush=True)
        print(f'Using Core from the adapter TargetDir: {core}', flush=True)
        prove_publish(dotnet, rid, package, payload, core, root / 'bundled', self_extract=False)
        prove_publish(dotnet, rid, package, payload, core, root / 'self-extract', self_extract=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True, help='Absolute path to the pinned SDK host')
    dotnet = parser.parse_args().dotnet.resolve(strict=True)
    repo = FIXTURE.parents[2]
    verify_sdk_version(dotnet, repo)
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
        prove_archive_layouts(dotnet, rid, archive, core, worker_publish, root)


if __name__ == '__main__':
    main()
