#!/usr/bin/env python3
"""Check the real web fixture's credential-reference byte boundary without Docker."""

import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import tempfile

from replay_environment import (SUPERVISED_FIXTURE_SHARED_SOURCES, fixture_identity_rejection_cases,
                                is_successful_preparation,
                                publish_offline_fixture, read_json_receipt, render_msbuild_project,
                                render_msbuild_references, require_fixture_rejection, stage_and_verify_sdk_pin,
                                stage_source_file)
from worker_payload import composition_reference_hashes


def stage_composition_references(composition: dict, destination: Path) -> list[Path]:
    """Stage only the package inputs recorded by a successful composition preparation."""
    if not is_successful_preparation(composition):
        raise ValueError('composition preparation receipt must contain schema 1 and passed true')
    assembly_directory = Path(composition['root']) / 'code'
    references = composition_reference_hashes(composition['extractedAssemblies'], composition['workerClosure'])
    destination.mkdir()
    staged = []
    for name, digest in references.items():
        contents = (assembly_directory / name).read_bytes()
        if hashlib.sha256(contents).hexdigest() != digest:
            raise ValueError(f'prepared composition reference changed: {name}')
        path = destination / name
        path.write_bytes(contents)
        staged.append(path)
    return staged


def verify_reference_boundary(dotnet: Path, composition: dict, root: Path) -> None:
    fixtures = Path(__file__).resolve().parent
    web_assembly = 'SupervisedWeb.dll'
    stage_source_file(fixtures / 'supervised-web' / 'Program.cs', root / 'Program.cs')
    for name in SUPERVISED_FIXTURE_SHARED_SOURCES:
        stage_source_file(fixtures / name, root / name)
    references = render_msbuild_references(stage_composition_references(composition, root / 'assemblies'))
    template = fixtures / 'supervised-web' / 'Fixture.csproj.template'
    project = root / 'SupervisedWeb.csproj'
    project.write_text(render_msbuild_project(template, references=references))
    sdk_pin_bytes = (fixtures.parents[1] / 'global.json').read_bytes()
    stage_and_verify_sdk_pin(dotnet, root, sdk_pin_bytes)
    published = publish_offline_fixture(dotnet, project, fixture_name='web fixture')

    config, seed, reference = (root / name for name in ('config.json', 'seed.json', 'reference.json'))
    authority = 'https://localhost:18443/realms/sample'
    run_id = '0123456789abcdef0123456789abcdef'
    web_configuration = {
        'authority': authority, 'clientId': 'sample-web', 'realm': 'sample', 'expectedRunId': run_id,
        'keycloakHost': 'localhost', 'keycloakPort': 18443, 'certificatePath': str(root / 'unused.pem'),
        'referencePath': str(reference), 'clientMode': 'Confidential', 'seedReceiptPath': str(seed),
        'webBaseAddress': 'http://localhost:18080/', 'listenUrl': 'http://0.0.0.0:18080/',
    }
    web_seed_receipt = {
        'createdOrPreserved': True, 'expectedSubject': 'fixture-subject', 'code': 'Seeded', 'expectedRunId': run_id,
        'username': 'seeded-user', 'clientId': 'sample-web', 'realm': 'sample', 'issuer': authority,
        'roles': ['viewer'], 'expectedAppSubject': None,
    }
    config.write_text(json.dumps(web_configuration))
    seed.write_text(json.dumps(web_seed_receipt))

    limit = 16 * 1024
    malformed = b'{' + b' ' * (limit - 1)
    cases = (
        ('empty', b'', 'InvalidDataException'),
        ('exact-limit', malformed, 'JsonException'),
        ('over-limit', malformed + b' ', 'InvalidDataException'),
    )
    for name, contents, error_type in cases:
        reference.write_bytes(contents)
        result = subprocess.run([dotnet, published / web_assembly, config],
                                cwd=root, capture_output=True, text=True, timeout=30)
        require_fixture_rejection(name, result, exit_code=2, stage='credential-reference', error_type=error_type)
    print(f'Passed {len(cases)} supervised web credential-reference cases.')

    local_alias = 'https://127.0.0.1:18443/realms/sample'
    neutral_issuer = 'https://localhost:18443/realms/appsurface-dev'
    skoolit_issuer = 'https://auth-dev.getskoolit.com/realms/skoolit'
    receipt_field_names = {
        'authority': 'issuer', 'expectedRunId': 'expectedRunId', 'clientId': 'clientId', 'realm': 'realm',
    }
    shared_rejections = (
        (name, overrides,
         {receipt_key: overrides[key] for key, receipt_key in receipt_field_names.items() if key in overrides},
         'configuration', 'InvalidDataException')
        for name, overrides in fixture_identity_rejection_cases()
    )
    identity_cases = (
        ('local-alias', {'authority': local_alias}, {'issuer': local_alias},
         'credential-reference', 'InvalidDataException'),
        ('neutral-public-callbacks', {
            'authority': neutral_issuer, 'clientId': 'appsurface-web', 'realm': 'appsurface-dev',
            'clientMode': 'Public', 'referencePath': None,
            'callbackPath': '/signin-appsurface-oidc', 'signedOutCallbackPath': '/signout-callback-appsurface-oidc',
        }, {
            'clientId': 'appsurface-web', 'realm': 'appsurface-dev', 'issuer': neutral_issuer,
        }, 'certificate-pin', 'FileNotFoundException'),
        ('skoolit-tunnel-issuer', {
            'authority': skoolit_issuer, 'clientId': 'skoolit-web', 'realm': 'skoolit',
            'publicWebOrigin': 'https://app-dev.getskoolit.com',
        }, {
            'clientId': 'skoolit-web', 'realm': 'skoolit', 'issuer': skoolit_issuer,
            'expectedAppSubject': 'skoolit-proof-app-user',
        }, 'credential-reference', 'InvalidDataException'),
        ('wrong-issuer', {
            'authority': skoolit_issuer, 'publicWebOrigin': 'https://app-dev.getskoolit.com',
        }, {}, 'configuration', 'InvalidDataException'),
        *shared_rejections,
    )
    for name, config_overrides, receipt_overrides, expected_stage, error_type in identity_cases:
        identity_configuration = {**web_configuration, **config_overrides}
        identity_receipt = {**web_seed_receipt, **receipt_overrides}
        config.write_text(json.dumps(identity_configuration))
        seed.write_text(json.dumps(identity_receipt))
        reference.write_bytes(b'')
        result = subprocess.run([dotnet, published / web_assembly, config],
                                cwd=root, capture_output=True, text=True, timeout=30)
        require_fixture_rejection(name, result, exit_code=2, stage=expected_stage, error_type=error_type)
    print(f'Passed {len(identity_cases)} supervised web issuer and fixture identity cases.')


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', type=Path, required=True)
    parser.add_argument('--composition-preparation', type=Path, required=True, help='Successful composition preparation receipt')
    args = parser.parse_args()
    composition = read_json_receipt(args.composition_preparation).value
    with tempfile.TemporaryDirectory(prefix='appsurface-web-reference-') as directory:
        verify_reference_boundary(args.dotnet.resolve(strict=True), composition, Path(directory).resolve())


if __name__ == '__main__':
    main()
