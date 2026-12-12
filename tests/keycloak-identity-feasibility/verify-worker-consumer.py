#!/usr/bin/env python3
"""Verify in-place worker package upgrades and SDK Clean in an offline NuGet consumer."""

from __future__ import annotations

import argparse
from pathlib import Path
import subprocess
import tempfile
from zipfile import ZipFile, ZipInfo

from replay_environment import prepare_offline_nuget, stage_and_verify_sdk_pin, verify_prepared_closure
from worker_payload import (WORKER_DLL, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY, WORKER_PREFIX,
                            WORKER_RUNTIME_CONFIG, worker_payload_manifest)


PACKAGE = 'ForgeTrust.AppSurface.Auth.Aspire.Keycloak'
FIXTURE_ARCHIVE_TIME = (2024, 1, 1, 0, 0, 0)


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


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True, help='Absolute path to the pinned SDK host')
    dotnet = parser.parse_args().dotnet.resolve(strict=True)
    repo = Path(__file__).resolve().parents[2]
    sdk_pin = (repo / 'global.json').read_bytes()
    build_root = repo / 'Auth' / PACKAGE / 'buildTransitive'
    build_files = {name: (build_root / name).read_bytes() for name in (f'{PACKAGE}.props', f'{PACKAGE}.targets')}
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
            result = subprocess.run([dotnet, *args, '-m:1', '-nr:false'], cwd=consumer, env=nuget.environment,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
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
            nuget.verify_assets(consumer / 'obj/project.assets.json')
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


if __name__ == '__main__':
    main()
