#!/usr/bin/env python3
"""Check the real web fixture's credential-reference byte boundary without Docker."""

import argparse
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

from replay_environment import render_msbuild_references, run_offline_build, stage_source_file, verify_sdk_version


def verify_reference_boundary(dotnet: Path, assembly_directory: Path, root: Path) -> None:
    fixtures = Path(__file__).resolve().parent
    stage_source_file(fixtures / 'supervised-web' / 'Program.cs', root / 'Program.cs')
    stage_source_file(fixtures / 'SeedReceipt.cs', root / 'SeedReceipt.cs')
    reference_directory = root / 'assemblies'
    reference_directory.mkdir()
    for assembly in assembly_directory.glob('*.dll'):
        shutil.copyfile(assembly, reference_directory / assembly.name)

    references = render_msbuild_references(reference_directory.glob('*.dll'))
    project = root / 'SupervisedWeb.csproj'
    project.write_text(f'''<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <UseAppHost>false</UseAppHost>
  </PropertyGroup>
  <ItemGroup>{references}</ItemGroup>
</Project>
''')
    verify_sdk_version(dotnet, root)
    published = root / 'publish'
    logs = (root / 'restore.log', root / 'publish.log')
    build = run_offline_build(dotnet, project, cache_root=root / 'cache', logs=logs, publish_to=published)
    if build.failed_stage is not None:
        diagnostics = '\n'.join(log.read_text() for log in logs if log.exists())
        raise RuntimeError(f'web fixture {build.failed_stage} failed:\n{diagnostics}')

    config, seed, reference = (root / name for name in ('config.json', 'seed.json', 'reference.json'))
    authority = 'https://localhost:18443/realms/sample'
    run_id = '0123456789abcdef0123456789abcdef'
    config.write_text(json.dumps({
        'authority': authority, 'clientId': 'sample-web', 'realm': 'sample', 'expectedRunId': run_id,
        'keycloakHost': 'localhost', 'keycloakPort': 18443, 'certificatePath': str(root / 'unused.pem'),
        'referencePath': str(reference), 'clientMode': 'Confidential', 'seedReceiptPath': str(seed),
        'webBaseAddress': 'http://localhost:18080/', 'listenUrl': 'http://0.0.0.0:18080/',
    }))
    seed.write_text(json.dumps({
        'createdOrPreserved': True, 'expectedSubject': 'fixture-subject', 'code': 'Seeded', 'expectedRunId': run_id,
        'username': 'seeded-user', 'clientId': 'sample-web', 'realm': 'sample', 'issuer': authority,
        'roles': ['viewer'], 'expectedAppSubject': None,
    }))

    limit = 16 * 1024
    malformed = b'{' + b' ' * (limit - 1)
    cases = (
        ('empty', b'', 'InvalidDataException'),
        ('exact-limit', malformed, 'JsonException'),
        ('over-limit', malformed + b' ', 'InvalidDataException'),
    )
    for name, contents, error_type in cases:
        reference.write_bytes(contents)
        result = subprocess.run([dotnet, published / 'SupervisedWeb.dll', config],
                                cwd=root, capture_output=True, text=True, timeout=30)
        expected = {'status': 'failed', 'stage': 'credential-reference', 'errorType': error_type}
        if result.returncode != 2 or result.stdout or json.loads(result.stderr) != expected:
            raise RuntimeError(f'{name}: expected {expected}, got exit {result.returncode}: {result.stderr}')
    print(f'Passed {len(cases)} supervised web credential-reference cases.')


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True)
    parser.add_argument('--assembly-directory', type=Path, required=True, help='Prepared composition code directory')
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='appsurface-web-reference-') as directory:
        verify_reference_boundary(args.dotnet.resolve(strict=True), args.assembly_directory.resolve(strict=True),
                                  Path(directory).resolve())


if __name__ == '__main__':
    main()
