"""Quick, build-free checks for the packed worker dispatch proof."""

import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import worker_dispatch_proof as smoke
from worker_payload import WORKER_RUNTIME_CONFIG


def synthetic_payload():
    """Make a small dependency manifest with the same shapes as a .NET publish."""
    names = (smoke.WORKER_ASSEMBLY, *smoke.REQUIRED_WORKER_ASSEMBLIES)
    target = {f'{name}/1.0.0': {'runtime': {f'{name}.dll': {}}} for name in names}
    deps = {'runtimeTarget': {'name': 'test-target'}, 'targets': {'test-target': target},
            'libraries': {key: {} for key in target}}
    return {**{f'{name}.dll': b'synthetic assembly' for name in names},
            smoke.WORKER_DEPS_FILE: json.dumps(deps).encode(), WORKER_RUNTIME_CONFIG: b'{}'}


class PackedWorkerDispatchTests(unittest.TestCase):
    def test_dependency_graph_allows_only_the_workers_own_aspire_name(self):
        payload = synthetic_payload()
        smoke.verify_worker_dependencies(payload)
        for location in ('libraries', 'target', 'dependency', 'file'):
            with self.subTest(location=location):
                candidate = dict(payload)
                deps = json.loads(candidate[smoke.WORKER_DEPS_FILE])
                target = deps['targets']['test-target']
                if location == 'libraries':
                    deps['libraries']['Aspire.Hosting/1.0.0'] = {}
                elif location == 'target':
                    target['ForgeTrust.AppSurface.Auth.Aspire.Keycloak/1.0.0'] = {}
                elif location == 'dependency':
                    target[f'{smoke.WORKER_ASSEMBLY}/1.0.0']['dependencies'] = {'Aspire.Hosting': '1.0.0'}
                else:
                    candidate['runtimes/Aspire.Hosting.dll'] = b'forbidden'
                candidate[smoke.WORKER_DEPS_FILE] = json.dumps(deps).encode()
                with self.assertRaisesRegex(ValueError, 'Aspire dependency'):
                    smoke.verify_worker_dependencies(candidate)

    def test_dependency_requires_manifest_runtime_assets_and_files(self):
        for name in smoke.REQUIRED_WORKER_ASSEMBLIES:
            for missing in ('target', 'library', 'runtime', 'file'):
                with self.subTest(name=name, missing=missing):
                    payload = synthetic_payload()
                    deps = json.loads(payload[smoke.WORKER_DEPS_FILE])
                    key = f'{name}/1.0.0'
                    target = deps['targets']['test-target']
                    if missing == 'target':
                        del target[key]
                    elif missing == 'library':
                        del deps['libraries'][key]
                    elif missing == 'runtime':
                        target[key]['runtime'] = {}
                    else:
                        del payload[f'{name}.dll']
                    payload[smoke.WORKER_DEPS_FILE] = json.dumps(deps).encode()
                    with self.assertRaisesRegex(ValueError, name):
                        smoke.verify_worker_dependencies(payload)

    def test_missing_transitive_runtime_files_fail_even_when_unused_by_dispatch(self):
        for group in ('runtime', 'runtimeTargets'):
            with self.subTest(group=group):
                payload = synthetic_payload()
                deps = json.loads(payload[smoke.WORKER_DEPS_FILE])
                deps['targets']['test-target']['SupportingLibrary/1.0.0'] = {group: {'runtimes/test/missing.dll': {}}}
                payload[smoke.WORKER_DEPS_FILE] = json.dumps(deps).encode()
                with self.assertRaisesRegex(ValueError, 'missing.dll'):
                    smoke.verify_worker_dependencies(payload)

    def test_loaded_assemblies_must_come_from_worker_directory(self):
        worker = Path('/synthetic/worker')
        receipt = {
            'result': {'Ready': False, 'Code': 'InvalidConfiguration', 'Stage': 'validation'},
            'workerReferences': list(smoke.REQUIRED_WORKER_ASSEMBLIES),
            'assemblies': [{'name': name, 'location': str(worker / f'{name}.dll')}
                           for name in smoke.REQUIRED_WORKER_ASSEMBLIES],
        }
        smoke.verify_loaded_worker(receipt, worker)
        receipt['assemblies'][0]['location'] = '/other/ForgeTrust.AppSurface.Console.dll'
        with self.assertRaisesRegex(ValueError, smoke.CONSOLE_ASSEMBLY):
            smoke.verify_loaded_worker(receipt, worker)

    def test_probe_rejects_non_machine_output(self):
        with tempfile.TemporaryDirectory() as temporary, patch.object(
            smoke.subprocess, 'run', return_value=subprocess.CompletedProcess([], 1, b'unexpected', b'')):
            with self.assertRaisesRegex(ValueError, 'stdout='):
                smoke.prove_worker_dispatch(Path('/synthetic/dotnet'), synthetic_payload(),
                                            Path(temporary).resolve() / 'proof')


if __name__ == '__main__':
    unittest.main()
