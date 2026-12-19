#!/usr/bin/env python3
"""Pack the adapter in isolation and verify worker upgrades in an offline NuGet consumer."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
from zipfile import ZipFile, ZipInfo

from replay_environment import (prepare_offline_nuget, run_consumer_sdk_step, stage_and_verify_sdk_pin,
                                verify_prepared_closure)
from worker_payload import (WORKER_DLL, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY, WORKER_PREFIX,
                            WORKER_RUNTIME_CONFIG, open_package_snapshot, worker_payload_manifest)


PACKAGE = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak'
CORE = 'ForgeTrust.AppSurface.Core'
CONFLICTING_WORKER = 'Fixture.Conflicting.RealmReadyWorker'
FIXTURE_ARCHIVE_TIME = (2024, 1, 1, 0, 0, 0)


def read_adapter_build_files(package: ZipFile) -> dict[str, bytes]:
    """Read the required transitive build assets from the open adapter archive."""
    return {name: package.read(f'buildTransitive/{name}')
            for name in (f'{PACKAGE}.props', f'{PACKAGE}.targets', 'RealmReadyWorkerPayload.targets')}


def write_package(feed: Path, version: str, build_files: dict[str, bytes], files: dict[str, bytes]) -> None:
    """Put a fixture worker release in the local NuGet feed with the real package target."""
    with ZipFile(feed / f'{PACKAGE}.{version}.nupkg', 'w') as archive:
        archive.writestr(ZipInfo(f'{PACKAGE}.nuspec', FIXTURE_ARCHIVE_TIME),
                         f'<package><metadata><id>{PACKAGE}</id><version>{version}</version>'
                         '<authors>AppSurface</authors><description>Worker output fixture</description>'
                         '</metadata></package>')
        for name, contents in build_files.items():
            archive.writestr(ZipInfo(f'buildTransitive/{name}', FIXTURE_ARCHIVE_TIME), contents)
        for name, contents in files.items():
            archive.writestr(ZipInfo(WORKER_PREFIX + name, FIXTURE_ARCHIVE_TIME), contents)


def verify_worker_files(output: Path, files: dict[str, bytes]) -> None:
    """Require every expected file and SHA-256 without accepting extra files."""
    verify_prepared_closure(output, worker_payload_manifest(files),
                            mismatch_message=f'Worker output does not match the current package: {output}')


def verify_upgrade(dotnet: Path, build_files: dict[str, bytes], *, sdk_pin: bytes) -> None:
    """Exercise upgrades using the caller's packed build assets and exact SDK pin."""
    entrypoints = dict.fromkeys(WORKER_ENTRYPOINT_FILES, b'{}')
    releases = {
        '1.0.0': {**entrypoints, WORKER_DLL: b'old worker', 'runtimes/shared.dll': b'old dependency',
                  'runtimes/obsolete.dll': b'old version only'},
        '2.0.0': {**entrypoints, WORKER_DLL: b'new worker', 'runtimes/shared.dll': b'new dependency',
                  'runtimes/added.dll': b'new version only'},
    }
    replacement_files = (WORKER_DLL, 'runtimes/shared.dll')
    for name in replacement_files:
        previous = releases['1.0.0'].get(name)
        current = releases['2.0.0'].get(name)
        if previous is None or current is None or previous == current or len(previous) != len(current):
            raise ValueError(f'Fixture must replace {name} with different bytes of the same length')

    with tempfile.TemporaryDirectory(prefix='i888-worker-consumer-') as temporary:
        root = Path(temporary).resolve()
        feed = root / 'feed'
        feed.mkdir()
        consumer = root / 'consumer'
        consumer.mkdir()
        stage_and_verify_sdk_pin(dotnet, consumer, sdk_pin)
        nuget = prepare_offline_nuget(dotnet, consumer, root / 'packages', feed=feed)

        def run(*args: str, expected_error: str | None = None) -> None:
            result = run_consumer_sdk_step(dotnet, args, consumer, nuget, capture_output=True)
            if expected_error is not None:
                if result.returncode == 0 or expected_error not in result.stdout:
                    raise RuntimeError(f'Expected {expected_error} from {args[0]}. Output:\n{result.stdout}')
            elif result.returncode:
                raise RuntimeError(result.stdout)

        project = consumer / 'Consumer.csproj'
        (consumer / 'Consumer.cs').write_text('public sealed class ConsumerFixture {}')
        output = consumer / 'bin' / 'Release' / 'net10.0'
        built = output / WORKER_OUTPUT_DIRECTORY
        published = output / 'publish' / WORKER_OUTPUT_DIRECTORY
        sibling_name = 'consumer-owned'
        siblings = (built.parent / sibling_name, published.parent / sibling_name)
        sibling_files = {'keep.txt': b'consumer-owned sibling'}
        for sibling in siblings:
            sibling.mkdir(parents=True)
            (sibling / 'keep.txt').write_bytes(sibling_files['keep.txt'])
        layout_property = 'AppSurfaceKeycloakRealmReadyWorkerOutputDirectory'
        worker_directory_override = f'-p:{layout_property}={sibling_name}'
        assembly_property = 'AppSurfaceKeycloakRealmReadyWorkerAssemblyName'
        worker_assembly_override = f'-p:{assembly_property}=Fixture.CommandLineWorker'
        package_directory_override = '-p:AppSurfaceKeycloakRealmReadyWorkerPackageDirectory=tools/net10.0/any/consumer-owned'
        original_timestamps = {}

        for version, files in releases.items():
            write_package(feed, version, build_files, files)
            project.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework>'
                               '<UseSharedCompilation>false</UseSharedCompilation>'
                               f'<{layout_property}>{sibling_name}</{layout_property}>'
                               f'<{assembly_property}>Fixture.ProjectWorker</{assembly_property}>'
                               '</PropertyGroup><ItemGroup>'
                               f'<PackageReference Include="{PACKAGE}" Version="[{version}]" />'
                               '</ItemGroup></Project>')
            run('restore', '--configfile', str(nuget.config_path))
            extracted = nuget.packages / PACKAGE.lower() / version / WORKER_PREFIX
            timestamps = {name: (extracted / name).stat().st_mtime_ns for name in replacement_files}
            if version == '1.0.0':
                original_timestamps = timestamps
            elif timestamps != original_timestamps:
                raise ValueError('NuGet did not extract the replacement files with identical timestamps')
            run('build', '-c', 'Release', '--no-restore', worker_directory_override,
                worker_assembly_override, package_directory_override)
            verify_worker_files(built, files)
            verify_worker_files(siblings[0], sibling_files)
            # Publish exercises the project assignment without a global assembly override.
            run('publish', '-c', 'Release', '--no-build', '--no-restore', worker_directory_override,
                package_directory_override)
            verify_worker_files(published, files)
            for sibling in siblings:
                verify_worker_files(sibling, sibling_files)
            print(f'{version} built and published the exact worker payload from the offline feed.', flush=True)
            if version == '1.0.0':
                # Previous package targets did not register their copied output with MSBuild.
                (built / 'legacy-untracked.dll').write_bytes(b'left by a previous package')

        print('NuGet extracted both versions of the changed worker files with identical timestamps.')

        # Incomplete payloads must fail before replacing either existing worker output.
        current_release = releases['2.0.0']
        runtimeconfig = nuget.packages / PACKAGE.lower() / '2.0.0' / WORKER_PREFIX / WORKER_RUNTIME_CONFIG
        relocated = runtimeconfig.rename(root / runtimeconfig.name)
        expected_error = ('error ASKEYC022: The installed AppSurface Keycloak package is missing '
                          f'the realm-ready worker file {runtimeconfig.name}.')
        try:
            run('build', '-c', 'Release', '--no-restore', worker_directory_override, expected_error=expected_error)
            run('publish', '-c', 'Release', '--no-build', '--no-restore', worker_directory_override,
                expected_error=expected_error)
            verify_worker_files(built, current_release)
            verify_worker_files(published, current_release)
        finally:
            relocated.rename(runtimeconfig)
        print('Build and publish rejected a missing worker runtime configuration and preserved both outputs.')

        run('clean', '-c', 'Release', worker_directory_override)
        if built.exists():
            verify_worker_files(built, {})
        for sibling in siblings:
            verify_worker_files(sibling, sibling_files)
        print('SDK Clean removed the copied worker files. Both consumer-owned sibling directories stayed intact.')


def adapter_pack_inputs(dotnet: Path, repo: Path, root: Path) -> tuple[Path, list[str], dict[str, str]]:
    """Bind packing and output discovery to the same project and isolated properties."""
    env = dict(os.environ, DOTNET_ROOT=str(dotnet.parent), DOTNET_CLI_TELEMETRY_OPTOUT='1')
    artifacts = root / 'artifacts'
    project = repo / 'Auth' / PACKAGE / f'{PACKAGE}.csproj'
    pack_properties = ['-p:Configuration=Release', f'-p:ArtifactsPath={artifacts}',
                       f'-p:AppSurfaceKeycloakWorkerBuildRoot={artifacts / "worker"}',
                       '-p:PackageVersion=0.0.0-packed-worker-smoke.1',
                       f'-p:AppSurfaceKeycloakRealmReadyWorkerAssemblyName={CONFLICTING_WORKER}',
                       '-p:AppSurfaceKeycloakRealmReadyWorkerPackageDirectory=tools/net10.0/any/consumer-owned',
                       '-p:UseSharedCompilation=false', '-m:1', '-nr:false']
    return project, pack_properties, env


def pack_adapter(dotnet: Path, repo: Path, root: Path) -> Path:
    """Produce one adapter archive in the private feed."""
    project, pack_properties, env = adapter_pack_inputs(dotnet, repo, root)
    feed = root / 'feed'
    subprocess.run([dotnet, 'pack', project, '-o', feed, *pack_properties],
                   cwd=repo, env=env, check=True, timeout=240)
    archive, = feed.glob(f'{PACKAGE}.*.nupkg')
    return archive


def resolve_adapter_outputs(dotnet: Path, repo: Path, root: Path) -> tuple[Path, Path]:
    """Locate the Core DLL and worker publish tree belonging to the isolated pack."""
    project, pack_properties, env = adapter_pack_inputs(dotnet, repo, root)
    artifacts = root / 'artifacts'
    target = subprocess.run([dotnet, 'msbuild', project, '-nologo',
                             '-target:ResolveRealmReadyWorkerPublishDirectory',
                             '-getProperty:TargetDir,RealmReadyWorkerPublishDirectory', *pack_properties],
                            cwd=repo, env=env, check=True, capture_output=True, text=True, timeout=30)
    outputs = json.loads(target.stdout)['Properties']
    core = (Path(outputs['TargetDir']) / f'{CORE}.dll').resolve(strict=True)
    worker_publish = Path(outputs['RealmReadyWorkerPublishDirectory']).resolve(strict=True)
    if not core.is_relative_to(artifacts) or not worker_publish.is_relative_to(artifacts):
        raise ValueError('The evaluated adapter output and worker publish directory must stay inside the isolated pack artifacts')
    return core, worker_publish


def main() -> None:
    """Run the standalone upgrade proof against a freshly packed adapter."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True, help='Absolute path to the pinned SDK host')
    dotnet = parser.parse_args().dotnet.resolve(strict=True)
    repo = Path(__file__).resolve().parents[2]
    sdk_pin = (repo / 'global.json').read_bytes()
    with tempfile.TemporaryDirectory(prefix='i888-worker-upgrade-') as temporary:
        root = Path(temporary).resolve()
        sdk_check = root / 'sdk-check'
        sdk_check.mkdir()
        stage_and_verify_sdk_pin(dotnet, sdk_check, sdk_pin)
        archive = pack_adapter(dotnet, repo, root)
        with open_package_snapshot(archive) as (package, _):
            build_files = read_adapter_build_files(package)
        verify_upgrade(dotnet, build_files, sdk_pin=sdk_pin)
