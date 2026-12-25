"""Offline regression cards for the #888 package smoke. No live feeds, Docker or published bytes."""

from copy import deepcopy
from io import BytesIO
import json
from pathlib import Path
import shlex
import ssl
from subprocess import CompletedProcess, TimeoutExpired
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from xml.etree import ElementTree
from zipfile import ZipFile

import package_consumer as consumer
from package_worker import (ADMIN, BROKERS, CHALLENGE, CLIENT, MAPPERS, METADATA, Endpoint, exercise_worker,
                            verify_worker)
from test_prepare_normal_supervised import write_candidate_pair
from worker_payload import (PURE_LIBRARY, WORKER_ASSEMBLY, WORKER_DEPS_FILE, WORKER_DLL, WORKER_OUTPUT_DIRECTORY,
                            WORKER_PREFIX, WORKER_RUNTIME_CONFIG, write_worker_payload)


class ConsumerTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.version = '1.2.3-preview.4'
        self.host = consumer.HOST
        self.web = consumer.WEB
        self.source = consumer.NUGET
        self.packages = self.root / 'packages'
        self.args = SimpleNamespace(dotnet=self.root / 'dotnet', version=self.version, nuget_org=True,
                                    source_commit='c' * 40,
                                    pure_sha256='a' * 64, adapter_sha256='b' * 64)
        self.receipt = dict(sources={}, packagesSha512={})

    def graph(self, name):
        first = consumer.ADAPTER if name == self.host else consumer.OIDC
        assets = {
            'packageFolders': {str(self.packages): {}},
            'project': {'restore': {'sources': {self.source: {}}, 'frameworks': {'net10.0': {}}}},
            'libraries': {}, 'targets': {'net10.0': {}},
        }
        for package in (first, consumer.PURE):
            key = f'{package}/{self.version}'
            path = self.packages / key.lower()
            path.mkdir(parents=True, exist_ok=True)
            (path / '.nupkg.metadata').write_text(json.dumps(dict(source=self.source, contentHash='test')))
            assets['libraries'][key] = dict(type='package', path=key.lower(), sha512='test')
            assets['targets']['net10.0'][key] = {'dependencies': {consumer.PURE: self.version}}
        return assets

    def test_clean_projects(self):
        """protects=independent consumers fails_when=checkout references or floating versions enter no_claim=build"""
        for name, packages in [(self.host, [consumer.ADAPTER]), (self.web, [consumer.PURE, consumer.OIDC])]:
            project = self.root / name
            project.mkdir()
            hashes = consumer.stage_project(project, name, self.version)
            files = {file.name: consumer.digest(file.read_bytes()) for file in project.iterdir()}
            self.assertEqual(files, {Path(key).name: value for key, value in hashes.items()})
            self.assertEqual(name == self.host, 'IntegratedHost.cs' in files)
            xml = ElementTree.parse(project / f'{name}.csproj')
            self.assertEqual([], xml.findall('.//ProjectReference') + xml.findall('.//Reference'))
            self.assertEqual([dict(Include=p, Version=f'[{self.version}]') for p in packages],
                             [item.attrib for item in xml.findall('.//PackageReference')])

    def test_first_use_bundle_contains_only_external_consumer_inputs(self):
        """protects=standalone tar inputs fails_when=missing source or test driver enters no_claim=SDK run"""
        guide = (consumer.HERE / 'package-consumer/README.md').read_text()
        command = guide.split('COPYFILE_DISABLE=1 tar -cf "$OUT/consumer.tar" ', 1)[1].split('\n#', 1)[0]
        bundle = shlex.split(command.replace('\\\n', ' ').replace('$FIX/', ''))
        required = {'global.json', 'package_consumer.py', 'package_worker.py', 'worker_payload.py', 'replay_environment.py'}
        for name in (self.host, self.web):
            project = self.root / name
            project.mkdir()
            required.update(path for path in consumer.stage_project(project, name, self.version) if path.endswith('.cs'))
        self.assertCountEqual(required, bundle)
        self.assertNotIn('integrated-host/IntegratedDriver.cs', bundle)

    def test_restore_policy(self):
        """protects=provenance fails_when=foreign feeds, caches, projects or wrong versions pass no_claim=publication"""
        assets = self.graph(self.host)
        key = f'{consumer.ADAPTER}/{self.version}'

        def check(data):
            return consumer.verify_graph(data, self.packages, self.source, self.host, self.version)

        self.assertEqual(2, len(check(assets)))
        for modify in (
            lambda data: data['packageFolders'].update(unexpected={}),
            lambda data: data['project']['restore']['sources'].update(local={}),
            lambda data: data['project']['restore'].update(fallbackFolders=['local']),
            lambda data: data['project']['restore']['frameworks']['net10.0'].update(projectReferences={'a': {}}),
            lambda data: data['libraries'][key].update(type='project'),
            lambda data: data['libraries'][key].update(path='../outside'),
            lambda data: data['libraries'][key].update(sha512='other'),
            lambda data: data['targets']['net10.0'].pop(key),
            lambda data: data['targets']['net10.0'][key]['dependencies'].clear(),
        ):
            changed = deepcopy(assets)
            modify(changed)
            with self.assertRaises(ValueError):
                check(changed)
        metadata = self.packages / key.lower() / '.nupkg.metadata'
        metadata.write_text(json.dumps(dict(source='local', contentHash='test')))
        with self.assertRaisesRegex(ValueError, 'provenance'):
            check(assets)

    def test_transitive_package_identity(self):
        """protects=coordinated graph fails_when=mixed versions or parent traversal pass no_claim=source identity"""
        key = 'ForgeTrust.AppSurface.Core/0.1.0'
        directory = self.packages / key.lower()
        directory.mkdir(parents=True)
        (directory / '.nupkg.metadata').write_text(json.dumps(dict(source=self.source, contentHash='test')))
        for name, error in ((key, 'coordinated version'), ('../0.1.0', 'package-only'), ('Example/..', 'package-only')):
            assets = self.graph(self.host)
            assets['libraries'][name] = dict(type='package', path=name.lower(), sha512='test')
            assets['targets']['net10.0'][name] = {}
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, error):
                consumer.verify_graph(assets, self.packages, self.source, self.host, self.version)

    def test_web_graph(self):
        """protects=web boundary fails_when=hosting packages leak to runtime no_claim=OIDC login"""
        assets = self.graph(self.web)
        self.assertEqual(2, len(consumer.verify_graph(assets, self.packages, self.source, self.web, self.version)))
        for package in ('Aspire.Hosting', 'ForgeTrust.AppSurface.Aspire', consumer.ADAPTER, 'CliFx',
                        'ForgeTrust.AppSurface.Console'):
            with self.subTest(package=package), self.assertRaisesRegex(ValueError, 'hosting|CLI'):
                consumer.verify_web_dependencies([package.lower() + '/0.0.1'])

    def test_package_identity_and_output(self):
        """protects=pair pins fails_when=wrong archive or replaced library passes no_claim=approved release"""
        self.graph(self.host)
        pure = consumer.archive(self.packages, consumer.PURE, self.version)
        adapter = consumer.archive(self.packages, consumer.ADAPTER, self.version)
        write_candidate_pair(pure, adapter, pure=b'pure')
        for wrong in ('pure_sha256', 'adapter_sha256'):
            self.args.pure_sha256 = consumer.digest(pure.read_bytes())
            self.args.adapter_sha256 = consumer.digest(adapter.read_bytes())
            setattr(self.args, wrong, '0' * 64)
            with self.subTest(wrong=wrong), self.assertRaisesRegex(ValueError, 'archive identity'):
                consumer.inspect_pair(self.packages, self.args, self.receipt)
        self.receipt['librarySha256'] = {consumer.PURE: consumer.digest(b'pure')}
        (self.root / PURE_LIBRARY).write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'output library'):
            consumer.check_output(self.root, self.web, self.receipt)

    def add_manifest(self, path, name):
        """Describe a synthetic pack from one exact source for the private SDK simulation."""
        with ZipFile(path, 'a') as package:
            package.writestr(name + '.nuspec', f'''<package xmlns="urn:nuget">
              <metadata><id>{name}</id><version>{self.version}</version>
                <repository type="git" url="https://github.com/forge-trust/AppSurface"
                  commit="{self.args.source_commit}" />
              </metadata></package>''')

    def test_exact_package_revision(self):
        """protects=source identity fails_when=wrong version, commit or nested spec qualifies no_claim=release trust"""
        path = self.root / 'fixture.nupkg'
        self.add_manifest(path, consumer.PURE)
        with ZipFile(path, 'a') as package:
            verify = consumer.verify_source
            verify(package, consumer.PURE, self.version, self.args.source_commit)
            for version, commit in ((self.version, 'd' * 40), ('1.2.4', self.args.source_commit)):
                with self.assertRaisesRegex(ValueError, 'identity mismatch'):
                    verify(package, consumer.PURE, version, commit)
            package.writestr('tools/unexpected.nuspec', '<package/>')
            with self.assertRaisesRegex(ValueError, 'ambiguous'):
                verify(package, consumer.PURE, self.version, self.args.source_commit)

    def prepare_host(self, rebuild):
        """Simulate SDK file effects in the actual private cache, including the last rebuild."""
        deps = dict(runtimeTarget={'name': 'net'}, targets={'net': {WORKER_ASSEMBLY + '/1': {}}})
        payload = {WORKER_DLL: b'worker', WORKER_DEPS_FILE: json.dumps(deps).encode(),
                   WORKER_RUNTIME_CONFIG: b'config', PURE_LIBRARY: b'pure'}
        stages = []

        def sdk(dotnet, project, env, command):
            self.packages = Path(env['NUGET_PACKAGES'])
            stages.append(command[0])
            pure = consumer.archive(self.packages, consumer.PURE, self.version)
            adapter = consumer.archive(self.packages, consumer.ADAPTER, self.version)
            installed = adapter.parent / WORKER_PREFIX
            if command[0] == 'restore':
                (project / 'obj').mkdir()
                (project / 'obj/project.assets.json').write_text(json.dumps(self.graph(self.host)))
                write_candidate_pair(pure, adapter, pure=b'pure', worker_overrides=payload)
                self.add_manifest(pure, consumer.PURE)
                self.add_manifest(adapter, consumer.ADAPTER)
                self.args.pure_sha256 = consumer.digest(pure.read_bytes())
                self.args.adapter_sha256 = consumer.digest(adapter.read_bytes())
                write_worker_payload(installed, payload)
            elif len(stages) == 4:
                self.assertFalse((installed / WORKER_RUNTIME_CONFIG).exists())
                return rebuild
            else:
                output = project / 'bin/Release/net10.0' if command[0] == 'build' else Path(command[-1])
                write_worker_payload(output / WORKER_OUTPUT_DIRECTORY, payload)
                (output / PURE_LIBRARY).write_bytes(b'pure')
                (output / f'{consumer.ADAPTER}.dll').write_bytes(b'adapter')
            return CompletedProcess(command, 0)

        with tempfile.TemporaryDirectory(dir=self.root) as root, patch.object(consumer, 'run_sdk', sdk), \
                patch('replay_environment.verify_sdk_version'):
            consumer.prepare_consumer(Path(root), self.host, self.args, b'{"sdk":{"version":"test"}}', self.receipt)
            self.assertFalse(self.packages.exists())
        self.assertEqual(['restore', 'build', 'publish', 'build'], stages)

    def test_missing_worker_control(self):
        """protects=missing worker fails_when=success or unrelated error gets credit no_claim=real SDK targets"""
        message = ('error ASKEYC022: The installed AppSurface Keycloak package is missing '
                   f'the realm-ready worker file {WORKER_RUNTIME_CONFIG}.')
        for code, output in ((0, message), (1, 'error ASKEYC022: other file')):
            with self.subTest(code=code), self.assertRaisesRegex(ValueError, 'not diagnosed'):
                self.prepare_host(CompletedProcess([], code, output))
            self.assertNotIn('missingPayload', self.receipt)
        self.prepare_host(CompletedProcess([], 1, message))
        self.assertEqual({'code': 'ASKEYC022', 'exit': 1}, self.receipt['missingPayload'])

    def test_failed_sdk_restore(self):
        """protects=safe diagnostics fails_when=errors leak output or start build no_claim=feed access"""
        failed = CompletedProcess([], 1, 'error NU1101: sensitive', 'NU1101 MSB1234')
        with patch('replay_environment.verify_sdk_version'), patch.object(consumer, 'run_sdk', return_value=failed) as sdk:
            with self.assertRaisesRegex(ValueError, 'SDK command failed'):
                consumer.prepare_consumer(self.root, self.web, self.args, b'{"sdk":{"version":"test"}}', self.receipt)
        sdk.assert_called_once()
        self.assertEqual(self.web + '-restore', self.receipt['stage'])
        self.assertEqual(1, self.receipt['sdkExit'])
        self.assertEqual(['MSB1234', 'NU1101'], self.receipt['sdkCodes'])
        self.assertNotIn('sensitive', json.dumps(self.receipt))

    def test_worker_manifest(self):
        """protects=recursive closure fails_when=runtime assets disappear or hosting leaks no_claim=real worker"""
        graph = {WORKER_ASSEMBLY + '/1': {'runtime': {WORKER_DLL: {}}, 'dependencies': {'Example': '1'}},
                 'Example/1': {'runtime': {'lib/net10.0/example.dll': {}},
                               'resources': {'lib/fr/strings.dll': {'locale': 'fr'}},
                               'runtimeTargets': {'runtimes/linux/native/file.so': {}},
                               'native': {'runtimes/any/native/_._': {}}}}
        files = {key: b'data' for key in (WORKER_DLL, 'example.dll', 'fr/strings.dll', 'runtimes/linux/native/file.so')}

        def check(payload):
            deps = dict(runtimeTarget={'name': 'net'}, targets={'net': graph})
            consumer.verify_dependencies({**payload, WORKER_DEPS_FILE: json.dumps(deps).encode()})

        check(files)
        for missing in files:
            with self.subTest(missing=missing), self.assertRaisesRegex(ValueError, 'dependency missing'):
                check({name: data for name, data in files.items() if name != missing})
        graph.pop('Example/1')
        with self.assertRaisesRegex(ValueError, 'unresolved worker dependency'):
            check(files)
        graph['Aspire.Hosting/1'] = {}
        with self.assertRaisesRegex(ValueError, 'hosting'):
            check(files)
        graph.pop(WORKER_ASSEMBLY + '/1')
        with self.assertRaisesRegex(ValueError, 'absent'):
            check(files)

    def test_worker_token_form(self):
        """protects=synthetic form contract fails_when=wrong or duplicate fields pass no_claim=real authentication"""
        server = SimpleNamespace(form_marker='loopback-12345', token='fixture-token')
        form = 'grant_type=password&client_id=admin-cli&username=fixture&password=loopback-12345'
        for label, body, expected in (
                ('exact', form, 200),
                ('missing', form.split('&password=')[0], 401),
                ('wrong marker', form.replace('12345', '54321'), 401),
                ('duplicate', form + '&password=', 401),
                ('extra', form + '&other=', 401),
                ('wrong user', form.replace('fixture', 'other'), 401),
                ('wrong client', form.replace('admin-cli', 'other'), 401),
                ('wrong grant', form.replace('grant_type=password', 'grant_type=other'), 401)):
            with self.subTest(case=label):
                statuses = []
                request = SimpleNamespace(server=server, path='/realms/master/protocol/openid-connect/token',
                                          rfile=BytesIO(body.encode()), headers={'Content-Length': str(len(body))},
                                          reply=lambda status, value: statuses.append(status))
                Endpoint.do_POST(request)
                self.assertEqual([expected], statuses)

    def test_worker_evidence(self):
        """protects=process evidence fails_when=receipt lies or sensitive output leaks no_claim=real challenge"""
        worker = self.root / 'worker'
        worker.mkdir()
        paths = [worker / WORKER_DLL, worker / PURE_LIBRARY, self.root / 'shared' / 'System.dll']
        paths[-1].parent.mkdir()
        for path in paths:
            path.touch()
        server = SimpleNamespace(accept=True, form_marker='loopback-12345', token='sensitive-token',
                                 observed=[ADMIN, CLIENT, MAPPERS, BROKERS] * 2 + [METADATA, CHALLENGE])
        envelope = dict(result=dict(Ready=True, Code='Ready', Stage='ready', Writes=0, Retries=0),
                        pureReferences=['System'], workerReferences=['System'],
                        assemblies=[dict(location=str(p)) for p in paths])
        result = CompletedProcess([], 0, b'', b'AppSurface Keycloak reconciliation: Ready/ready.\n')

        def check(**overrides):
            raw = json.dumps({**envelope, **overrides}).encode()
            return verify_worker(result, raw, worker, self.root / 'dotnet', server)

        self.assertEqual(0, check()['exit'])
        for key, value in (('Writes', False), ('Retries', 0.0), ('Retries', 1)):
            with self.subTest(key=key, value=value), self.assertRaisesRegex(ValueError, 'worker observations'):
                check(result={**envelope['result'], key: value})
        for overrides in (dict(assemblies=[]), dict(workerReferences=[]),
                          dict(assemblies=[dict(location=str(self.root))]),
                          dict(pureReferences=['Aspire.Hosting']), dict(result={'Ready': 1})):
            with self.assertRaises(ValueError):
                check(**overrides)

        def reject_leak(**overrides):
            with self.assertRaises(ValueError) as failure:
                check(**overrides)
            self.assertTrue(str(failure.exception) == 'unexpected worker channels')

        reject_leak(extra=server.form_marker)
        reject_leak(extra=server.token)
        result.stdout = server.token.encode()
        reject_leak()
        result.stdout = b''
        result.stderr += server.form_marker.encode()
        reject_leak()

    def test_worker_timeout(self):
        """protects=secure launch and cleanup fails_when=unsafe inputs or leaked listener no_claim=live server"""
        declaration = json.dumps({'Authority': 'https://localhost:12345/realms/appsurface-dev'}).encode()
        responses = [CompletedProcess([], 0), CompletedProcess([], 0, declaration, b''), TimeoutExpired('worker', 125)]
        keylog = self.root / 'session-keys'
        with patch('package_worker.LoopbackServer') as listener, patch.dict('os.environ', SSLKEYLOGFILE=str(keylog)), \
                patch.object(ssl.SSLContext, 'load_cert_chain'), \
                patch.object(ssl.SSLContext, 'wrap_socket', autospec=True) as wrap, \
                patch('threading.Thread') as thread, patch('subprocess.run', side_effect=responses) as run:
            server = listener.return_value.__enter__.return_value
            server.server_port = 12345
            with self.assertRaises(TimeoutExpired):
                exercise_worker(self.args.dotnet, self.root / self.host, self.root, {})
            context = wrap.call_args.args[0]
            self.assertEqual(ssl.PROTOCOL_TLS_SERVER, context.protocol)
            self.assertEqual(ssl.TLSVersion.TLSv1_2, context.minimum_version)
            self.assertFalse(keylog.exists())
            bindings = self.root / 'bindings.json'
            self.assertEqual(0o400, bindings.stat().st_mode & 0o777)
            # Compare without including unexpected file contents or process inputs in test failures.
            expected_bindings = {
                'BaseAddress': 'https://localhost:12345', 'AdminUsername': 'fixture', 'AdminPassword': 'loopback-12345',
            }
            self.assertTrue(json.loads(bindings.read_bytes()) == expected_bindings)
            for call in run.call_args_list:
                inputs = [*call.args[0], *call.kwargs['env'].values()]
                self.assertFalse(any(value in str(item) for item in inputs
                                     for value in (server.form_marker, server.token)))
            server.shutdown.assert_called_once()
            thread.return_value.join.assert_called_once()
            listener.return_value.__exit__.assert_called_once()

    def test_refuse_unsafe_inputs(self):
        """protects=isolation fails_when=bad hash, file feed or checkout restore passes no_claim=package safety"""
        self.args.dotnet.touch()
        self.args.nuget_org = False
        self.args.feed = self.args.dotnet
        with patch.object(consumer, 'prepare_consumer') as prepare:
            self.args.pure_sha256 = 'z' * 64
            with self.assertRaisesRegex(ValueError, 'SHA-256'):
                consumer.run(self.args, self.receipt)
            self.args.pure_sha256 = 'a' * 64
            with self.assertRaisesRegex(ValueError, 'directory'):
                consumer.run(self.args, self.receipt)
            self.args.feed = self.root
            with patch('tempfile.TemporaryDirectory') as temporary:
                temporary.return_value.__enter__.return_value = str(consumer.HERE)
                with self.assertRaisesRegex(ValueError, 'outside the source tree'):
                    consumer.run(self.args, self.receipt)
            prepare.assert_not_called()

    def test_invalid_inputs_and_occupied_evidence(self):
        """protects=bounded failure fails_when=an invalid pin starts restore or overwrites evidence no_claim=SDK"""
        evidence = self.root / 'evidence'
        argv = ['proof', '--nuget-org', '--dotnet', 'dotnet', '--version', '1.2.*', '--evidence', str(evidence),
                '--source-commit', self.args.source_commit,
                '--pure-sha256', 'a' * 64, '--adapter-sha256', 'b' * 64]
        with patch('sys.argv', argv), patch('sys.stderr'), patch('subprocess.run') as run:
            self.assertEqual(1, consumer.main())
            receipt = evidence / 'receipt.json'
            original = receipt.read_bytes()
            self.assertIs(json.loads(original)['passed'], False)
            self.assertEqual('expected one normalized coordinated version', json.loads(original)['reason'])
            self.assertNotIn(b'1.2.*', original)
            self.assertEqual(1, consumer.main())
            self.assertEqual(original, receipt.read_bytes())
            run.assert_not_called()

    def test_untrusted_error_text_is_private(self):
        """protects=safe failure reason fails_when=raw parser errors are printed or retained no_claim=SDK logs"""
        evidence = self.root / 'failure'
        argv = ['proof', '--nuget-org', '--dotnet', 'dotnet', '--version', self.version, '--evidence', str(evidence),
                '--source-commit', self.args.source_commit,
                '--pure-sha256', 'a' * 64, '--adapter-sha256', 'b' * 64]
        with patch('sys.argv', argv), patch('sys.stderr') as stderr, \
                patch.object(consumer, 'run', side_effect=ValueError('sensitive')):
            self.assertEqual(1, consumer.main())
        receipt = (evidence / 'receipt.json').read_text()
        self.assertNotIn('sensitive', receipt + str(stderr.write.call_args_list))
        self.assertEqual('ValueError', json.loads(receipt)['errorType'])
        self.assertNotIn('reason', json.loads(receipt))
