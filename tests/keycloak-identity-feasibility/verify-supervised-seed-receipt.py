#!/usr/bin/env python3
"""Exercise the supervised seed's worker receipt gate without starting Keycloak."""

import argparse
import json
from pathlib import Path
import subprocess
import tempfile

from replay_environment import run_offline_build, stage_source_file, verify_sdk_version


def verify_worker_receipt(dotnet: Path, root: Path) -> None:
    fixtures = Path(__file__).resolve().parent
    stage_source_file(fixtures.parents[1] / 'global.json', root / 'global.json')
    verify_sdk_version(dotnet, root)
    stage_source_file(fixtures / 'supervised-seed' / 'Program.cs', root / 'Program.cs')
    stage_source_file(fixtures / 'SeedReceipt.cs', root / 'SeedReceipt.cs')
    project = root / 'SupervisedSeed.csproj'
    project.write_text('''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <UseAppHost>false</UseAppHost>
  </PropertyGroup>
</Project>
''')
    published = root / 'publish'
    logs = (root / 'restore.log', root / 'publish.log')
    build = run_offline_build(dotnet, project, cache_root=root / 'cache', logs=logs, publish_to=published)
    if build.failed_stage is not None:
        diagnostics = '\n'.join(log.read_text() for log in logs if log.exists())
        raise RuntimeError(f'seed fixture {build.failed_stage} failed:\n{diagnostics}')

    config, private_input, worker = (root / name for name in ('config.json', 'private.json', 'worker.json'))
    authority = 'https://localhost:18443/realms/sample'
    run_id = '0123456789abcdef0123456789abcdef'
    config.write_text(json.dumps({
        'authority': authority, 'adminAuthority': authority, 'clientId': 'sample-web', 'realm': 'sample',
        'expectedRunId': run_id, 'keycloakHost': 'localhost', 'keycloakPort': 18443,
        'certificatePath': str(root / 'unused.pem'), 'workerReceiptPath': str(worker), 'seedMode': 'fail',
    }))
    private_input.write_text(json.dumps({
        'adminUsername': 'fixture-admin', 'adminPassword': 'fixture-password', 'userPassword': 'fixture-user-password',
    }))
    expected_receipt = {
        'createdOrPreserved': False, 'expectedSubject': None, 'code': 'InjectedRequiredSeedFailure',
        'expectedRunId': run_id, 'username': 'seeded-user', 'clientId': 'sample-web', 'realm': 'sample',
        'issuer': authority, 'roles': [], 'expectedAppSubject': None,
    }
    cases = (
        ('canonical', {'result': {'Ready': True}}, True),
        ('top-level-only', {'Ready': True}, False),
        ('contradictory', {'Ready': True, 'result': {'Ready': False}}, False),
        ('missing-ready', {'result': {}}, False),
        ('string-ready', {'result': {'Ready': 'true'}}, False),
        ('wrong-result-type', {'result': True}, False),
        ('wrong-envelope-type', [], False),
    )
    for name, envelope, ready in cases:
        worker.write_text(json.dumps(envelope))
        receipt = root / f'{name}.json'
        result = subprocess.run([dotnet, published / 'SupervisedSeed.dll', config, private_input, receipt],
                                cwd=root, capture_output=True, text=True, timeout=30)
        if ready:
            if (result.returncode != 31 or not receipt.is_file()
                    or json.loads(receipt.read_text()) != expected_receipt):
                raise RuntimeError(f'{name}: expected the injected seed failure, got {result.returncode}: {result.stderr}')
        elif (result.returncode != 32 or receipt.exists()
              or json.loads(result.stderr).get('stage') != 'required-worker-readiness'):
            raise RuntimeError(f'{name}: expected rejection at worker readiness, got {result.returncode}: {result.stderr}')
    print(f'Passed {len(cases)} supervised seed worker receipt cases.')


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='appsurface-seed-receipt-') as directory:
        verify_worker_receipt(args.dotnet.resolve(strict=True), Path(directory).resolve())


if __name__ == '__main__':
    main()
