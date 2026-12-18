#!/usr/bin/env python3
"""Exercise the supervised seed's worker receipt gate without starting Keycloak."""

import argparse
import json
from pathlib import Path
import subprocess
import tempfile
from typing import Optional

from replay_environment import (SUPERVISED_FIXTURE_SHARED_SOURCES, fixture_identity_rejection_cases,
                                publish_offline_fixture, render_msbuild_project,
                                require_fixture_rejection, stage_and_verify_sdk_pin, stage_source_file)


def verify_worker_receipt(dotnet: Path, root: Path) -> None:
    fixtures = Path(__file__).resolve().parent
    sdk_pin_bytes = (fixtures.parents[1] / 'global.json').read_bytes()
    stage_and_verify_sdk_pin(dotnet, root, sdk_pin_bytes)
    stage_source_file(fixtures / 'supervised-seed' / 'Program.cs', root / 'Program.cs')
    for name in SUPERVISED_FIXTURE_SHARED_SOURCES:
        stage_source_file(fixtures / name, root / name)
    template = fixtures / 'supervised-seed' / 'Fixture.csproj.template'
    project = root / 'SupervisedSeed.csproj'
    project.write_text(render_msbuild_project(template, references=''))
    published = publish_offline_fixture(dotnet, project, fixture_name='seed fixture')

    config, private_input, worker = (root / name for name in ('config.json', 'private.json', 'worker.json'))
    authority = 'https://localhost:18443/realms/sample'
    run_id = '0123456789abcdef0123456789abcdef'
    seed_configuration = {
        'authority': authority, 'adminAuthority': authority, 'clientId': 'sample-web', 'realm': 'sample',
        'expectedRunId': run_id, 'keycloakHost': 'localhost', 'keycloakPort': 18443,
        'certificatePath': str(root / 'unused.pem'), 'workerReceiptPath': str(worker), 'seedMode': 'fail',
    }
    config.write_text(json.dumps(seed_configuration))
    private_input.write_text(json.dumps({
        'adminUsername': 'fixture-admin', 'adminPassword': 'fixture-password', 'userPassword': 'fixture-user-password',
    }))
    expected_receipt = {
        'createdOrPreserved': False, 'expectedSubject': None, 'code': 'InjectedRequiredSeedFailure',
        'expectedRunId': run_id, 'username': 'seeded-user', 'clientId': 'sample-web', 'realm': 'sample',
        'issuer': authority, 'roles': [], 'expectedAppSubject': None,
    }

    def run_case(name: str, expected: Optional[dict], *, rejection_stage: str) -> None:
        receipt = root / f'{name}.json'
        result = subprocess.run([dotnet, published / 'SupervisedSeed.dll', config, private_input, receipt],
                                cwd=root, capture_output=True, text=True, timeout=30)
        if expected is None:
            if receipt.exists():
                raise RuntimeError(f'{name}: rejection at {rejection_stage} produced a seed receipt')
            require_fixture_rejection(name, result, exit_code=32, stage=rejection_stage,
                                      error_type='InvalidDataException')
        elif (result.returncode != 31 or not receipt.is_file()
              or json.loads(receipt.read_text()) != expected):
            raise RuntimeError(f'{name}: expected the injected seed failure receipt, '
                               f'got exit {result.returncode}: {result.stderr}')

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
        run_case(name, expected_receipt if ready else None, rejection_stage='required-worker-readiness')
    print(f'Passed {len(cases)} supervised seed worker receipt cases.')

    worker.write_text(json.dumps({'result': {'Ready': True}}))
    local_alias = 'https://127.0.0.1:18443/realms/sample'
    skoolit_issuer = 'https://auth-dev.getskoolit.com/realms/skoolit'
    skoolit_admin_authority = 'https://localhost:18443/realms/skoolit'
    identity_cases = (
        ('local-alias', {'authority': local_alias}, True),
        ('skoolit-tunnel-issuer', {
            'authority': skoolit_issuer, 'adminAuthority': skoolit_admin_authority,
            'clientId': 'skoolit-web', 'realm': 'skoolit',
        }, True),
        ('wrong-issuer', {'authority': 'https://auth-dev.getskoolit.com/realms/sample'}, False),
        *((name, overrides, False) for name, overrides in fixture_identity_rejection_cases()),
    )
    for name, overrides, accepted in identity_cases:
        identity_configuration = {**seed_configuration, **overrides}
        if 'authority' in overrides and 'adminAuthority' not in overrides:
            port, realm = identity_configuration['keycloakPort'], identity_configuration['realm']
            identity_configuration['adminAuthority'] = f'https://localhost:{port}/realms/{realm}'
        config.write_text(json.dumps(identity_configuration))
        expected = None
        if accepted:
            expected = {
                **expected_receipt,
                'clientId': identity_configuration['clientId'],
                'realm': identity_configuration['realm'],
                'issuer': identity_configuration['authority'],
            }
        run_case(name, expected, rejection_stage='configuration')
    print(f'Passed {len(identity_cases)} supervised seed issuer and fixture identity cases.')


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix='appsurface-seed-receipt-') as directory:
        verify_worker_receipt(args.dotnet.resolve(strict=True), Path(directory).resolve())


if __name__ == '__main__':
    main()
