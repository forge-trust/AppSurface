"""Controlled evidence only. No checkout mutation, external packages, images, providers or live journeys."""
from copy import deepcopy
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import candidate_replay as replay
import first_use
from replay_environment import read_json_receipt
from worker_payload import PURE_LIBRARY, WORKER_ENTRYPOINT_FILES, WORKER_OUTPUT_DIRECTORY


class CandidateTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.commit = 'a' * 40
        self.output = self.root / 'bundle'
        self.args = SimpleNamespace(commit=self.commit, output=self.output, consumer=self.root / 'consumer.json',
                                    composition=self.root / 'composition.json', preparation=self.root / 'normal.json')
        version = '1.0.0'
        pair = {replay.PURE: '1' * 64, replay.ADAPTER: '2' * 64}
        archives = {name + '.' + version + '.nupkg': sha for name, sha in pair.items()}
        packages = {'PackageConsumer': {name + '/' + version: sha for name, sha in pair.items()},
                    'SupervisedWeb': {replay.PURE + '/' + version: pair[replay.PURE]}}
        worker = {name: replay.digest(name.encode())
                  for name in (*WORKER_ENTRYPOINT_FILES, PURE_LIBRARY, 'fr/test.dll')}
        host = {WORKER_OUTPUT_DIRECTORY + '/' + name: sha for name, sha in worker.items()}
        host.update({PURE_LIBRARY: worker[PURE_LIBRARY], replay.ADAPTER + '.dll': '4' * 64})

        def source(name):
            return replay.digest((replay.HERE / name).read_bytes())

        files = ('package_consumer.py', 'package_worker.py', 'worker_payload.py', 'replay_environment.py',
                 'package-consumer/Program.cs', 'integrated-host/IntegratedHost.cs', 'supervised-web/Program.cs',
                 'SupervisedFixtureTransport.cs', 'SeedReceipt.cs')
        sources = {name: source(name) for name in files}
        sources['global.json'] = source('../../global.json')
        consumer = dict(schema=1, passed=True, source='local-rehearsal', sourceCommit=self.commit, version=version,
                        sdk=replay.SDK_VERSION, stage='complete', scope='synthetic-loopback', emptyRuntimeCache=True,
                        missingPayload=dict(code='ASKEYC022', exit=1), sources=sources,
                        workerCases=[dict(code='Ready', exit=0), dict(code='ChallengeRejected', exit=20)],
                        archiveSha256=pair, workerSha256=worker, packagesSha256=packages, packagesSha512=packages,
                        librarySha256={name: host[name + '.dll'] for name in pair})
        replay.write(self.args.consumer, consumer)
        common = dict(schema=1, passed=True, emptyPackageCache=True, noPackageFeeds=True,
                      browserManifest={'supervised-browser.mjs': source('supervised-browser.mjs')})
        workload_sources = {name: source(name) for name in ('SeedReceipt.cs', 'SupervisedFixtureTransport.cs')}
        workload_sources.update({name: source(name + '/Program.cs') for name in ('supervised-web', 'supervised-seed')})
        replay.write(self.args.composition, dict(**common, packages=archives, workerClosure=worker, codeManifest=worker,
                                                sourceHashes=workload_sources,
                                                browserScriptSha256=source('supervised-browser.mjs')))
        normal = dict(**common, compositionPreparationSha256=read_json_receipt(self.args.composition).sha256,
                      compositionBrowserManifestVerified=True, fixtureContractSha256=source('SeedReceipt.cs'),
                      sourceSha256=source('normal-supervised-apphost/Program.cs'),
                      lifecycleProbe=dict(sourceSha256=source('lifecycle-probe/Program.cs')),
                      hostManifest=host, payloadManifest=worker, purePackageSha256=pair[replay.PURE],
                      adapterPackageSha256=pair[replay.ADAPTER])
        replay.write(self.args.preparation, normal)

    def freeze(self):
        with patch.object(replay, 'source_identity', return_value=dict(commit=self.commit, tree='b' * 40)), \
                patch('builtins.print'):
            replay.freeze(self.args)
        return read_json_receipt(self.output / 'candidate.json')

    def test_freeze_and_external_inventory(self):
        """protects=immutable handoff fails_when=driver or preparation replacement passes no_claim=real package"""
        snapshot = self.freeze()
        self.assertEqual(snapshot.value, replay.verify_bundle(self.output, snapshot.sha256))
        with self.assertRaisesRegex(ValueError, 'wrong candidate'):
            replay.verify_bundle(self.output, '0' * 64)
        for path in ('drivers/managed-seed-readback.py', 'preparation.json'):
            original = (self.output / path).read_bytes()
            (self.output / path).write_bytes(original + b' ')
            with self.assertRaises(ValueError):
                replay.verify_bundle(self.output, snapshot.sha256)
            (self.output / path).write_bytes(original)

    def test_mixed_evidence_fails_before_staging(self):
        """protects=provenance chain fails_when=old source, partial worker or mixed evidence freezes no_claim=release"""
        for target, field, value in (
            ('consumer', 'sourceCommit', 'f' * 40), ('consumer', 'source', 'nuget.org'),
            ('consumer', 'workerCases', []), ('consumer', 'workerSha256', {}),
            ('preparation', 'adapterPackageSha256', '9' * 64), ('preparation', 'sourceSha256', '7' * 64),
            ('preparation', 'payloadManifest', {}), ('preparation', 'compositionBrowserManifestVerified', False),
            ('preparation', 'compositionPreparationSha256', '6' * 64),
        ):
            path = getattr(self.args, target)
            original = path.read_bytes()
            path.write_text(json.dumps({**json.loads(original), field: value}))
            with self.subTest(field=field), self.assertRaises(ValueError):
                self.freeze()
            self.assertFalse(self.output.exists())
            path.write_bytes(original)

    def test_source_identity(self):
        """protects=reviewed commit fails_when=dirty checkout or stale revision passes no_claim=release signoff"""
        with patch('subprocess.check_output', side_effect=[self.commit, '', 'f' * 40]):
            self.assertEqual('f' * 40, replay.source_identity(self.commit)['tree'])
        for replies in (['f' * 40], [self.commit, ' M file']):
            with patch('subprocess.check_output', side_effect=replies), self.assertRaises(ValueError):
                replay.source_identity(self.commit)

    @staticmethod
    def stock_outputs(folder, group, candidate, images):
        folder.mkdir()
        cases = []
        for index, scenario in enumerate(replay.CASES[group]):
            name = scenario + '-' + str(index)
            case = dict(scenario=name, preclean=None)
            if scenario in replay.BROWSER_CASES or group in replay.CONTROLS:
                case['seedReceiptSha256'] = '7' * 64
                case['preclean'] = dict(leaseHeld=True, activeHeld=True,
                                        stopped=[dict(role=role, imageId=sha) for role, sha in images.items()])
                if group != 'baseline':
                    path = (scenario + '-' if group in replay.GROUPS else '') + 'managed-readback.json'
                    replay.write(folder / path, dict(seedReceiptSha256=case['seedReceiptSha256']))
                    case['managedSha256'] = read_json_receipt(folder / path).sha256
                if scenario in replay.BROWSER_CASES:
                    case['browserHarness'] = {}
                    browser = folder / (name + '-browser')
                    browser.mkdir()
                    checks = ('authorize-client-callback-code-pkce-s256',
                              'real-code-exchange-authenticates-expected-subject',
                              'exact-code-callback-observed-with-state', 'exact-signed-out-callback-observed',
                              'logout-clears-authenticated-state', 'post-logout-keycloak-form-requires-login')
                    replay.write(browser / 'receipt.json', dict(status='passed', resourcesClosed=True,
                                                               engine='Chromium',
                                                               assertions=[dict(name=c, passed=True) for c in checks]))
                    case['browserHarness']['receiptSha256'] = read_json_receipt(browser / 'receipt.json').sha256
            cases.append(case)
        for artifact in ('legacy-bootstrap', 'theme-container'):
            replay.write(folder / (artifact + '.json'), {})
        replay.write(folder / 'receipt.json', dict(schema=1, passed=True,
                                                  preparationSha256=candidate['preparationSha256'],
                                                  fixture=group if group in replay.GROUPS else None, daemon='test',
                                                  assertions=[dict(passed=True)], cases=cases))

    def test_contenders_finish_before_their_incumbent_and_public_input_fails_during_staging(self):
        """protects=stock ordering fails_when=contender or prelaunch proof misclassified no_claim=real process"""
        candidate = self.freeze().value
        folder = self.output / 'run'
        images = {'keycloak': 'sha256:' + 'a' * 64, 'worker': 'sha256:' + 'b' * 64}
        self.stock_outputs(folder, 'legacy-uid1000', candidate, images)
        receipt = read_json_receipt(folder / 'receipt.json').value
        for case, name in zip(receipt['cases'], ('legacy-missing-0', 'legacy-explicit-contender-1',
                                                'legacy-repeat-1', 'legacy-moved-3',
                                                'legacy-repeat-contender-4', 'legacy-explicit-4')):
            if case['scenario'] in ('legacy-repeat-2', 'legacy-explicit-5'):
                (folder / (case['scenario'] + '-browser')).rename(folder / (name + '-browser'))
            case['scenario'] = name
        (folder / 'receipt.json').write_text(json.dumps(receipt))
        replay.collect('legacy-uid1000', folder, candidate, images)
        staging = dict(scenario='public-secret-4', preclean=dict(leaseHeld=True, activeHeld=True, stopped=[]))
        replay.collect_case('baseline', folder, staging, images, {})
        staging['preclean']['stopped'].append(dict(role='worker', imageId=images['worker']))
        with self.assertRaises(ValueError):
            replay.collect_case('baseline', folder, staging, images, {})

    def test_five_groups_baseline_and_controls(self):
        """protects=inventory fails_when=missing groups or a changed sidecar qualifies no_claim=live execution"""
        snapshot = self.freeze()
        images = dict(keycloak='sha256:' + '1' * 64, worker='sha256:' + '2' * 64)
        args = SimpleNamespace(pin=snapshot.sha256, docker_endpoint=None)

        def execute(command, **kwargs):
            group = args.group
            self.assertEqual(command[command.index('--evidence') + 2:], replay.arguments(group))
            self.stock_outputs(self.output / group / 'run', group, snapshot.value, images)
            return SimpleNamespace(returncode=0)

        with patch.object(replay, 'HERE', self.output / 'drivers'), patch('subprocess.run', side_effect=execute), \
                patch('replay_environment.docker_endpoint', return_value='fixture'), \
                patch.object(replay, 'inspect_images', return_value=images):
            for args.group in replay.MATRIX:
                with self.assertRaises(FileNotFoundError):
                    replay.inventory(args)
                replay.run_group(args)
                folder = self.output / args.group
                (folder / 'cleanup').mkdir()
                replay.write(folder / 'cleanup/receipt.json', dict(
                    schema=1, kind='stopped-normal-fixture-cleanup', passed=True, retainedMarkerUnchanged=True,
                    activeMarkerRetained=False, workloadsStarted=False, workloadsStopped=False,
                    originalReceiptSha256=read_json_receipt(folder / 'run/receipt.json').sha256))
            replay.inventory(args)
            self.assertEqual(set(replay.MATRIX),
                             set(read_json_receipt(self.output / 'inventory.json').value['attempts']))
            cleanup = self.output / 'cold/cleanup/receipt.json'
            original = cleanup.read_bytes()
            cleanup.write_bytes((self.output / 'neutral/cleanup/receipt.json').read_bytes())
            with self.assertRaisesRegex(ValueError, 'missing stopped cleanup proof'):
                replay.inventory(args)
            cleanup.write_bytes(original)
            managed = self.output / 'skoolit/run/skoolit-google-managed-readback.json'
            managed.write_bytes(managed.read_bytes() + b' ')
            with self.assertRaisesRegex(ValueError, 'wrong seed receipt'):
                replay.inventory(args)

    def test_unrelated_evidence(self):
        """protects=runtime continuity fails_when=changed image or omitted case matches no_claim=daemon ownership"""
        candidate = self.freeze().value
        folder = self.output / 'run'
        images = {'keycloak': 'sha256:' + 'a' * 64, 'worker': 'sha256:' + 'b' * 64}
        self.stock_outputs(folder, 'neutral', candidate, images)
        original = read_json_receipt(folder / 'receipt.json').value
        for mutation in (lambda r: r['cases'].pop(), lambda r: r['cases'][0].pop('browserHarness'),
                         lambda r: r['cases'][0]['preclean']['stopped'].pop(), lambda r: r.update(passed=1)):
            result = deepcopy(original)
            mutation(result)
            (folder / 'receipt.json').write_text(json.dumps(result))
            with self.assertRaises(ValueError):
                replay.collect('neutral', folder, candidate, images)

    def test_first_use_rejects_clock_reset_and_keeps_original_observations(self):
        """protects=clock continuity fails_when=reset shortens the record no_claim=human timing"""
        with patch.object(first_use.time, 'monotonic_ns', side_effect=[2_000_000_000, 5_000_000_000, 1]):
            first_use.mark(self.output, 'read', context=dict(reader='agent'))
            self.assertEqual(3, first_use.mark(self.output, 'configure'))
            with self.assertRaisesRegex(ValueError, 'clock moved backwards'):
                first_use.mark(self.output, 'restore')
        self.assertEqual(2, len(list(self.output.iterdir())))
        self.assertIn('wallSeconds', read_json_receipt(self.output / '000001.json').value)

    def test_first_use_includes_retries(self):
        """protects=full first use fails_when=missing phases, rewrites or excluded retries pass no_claim=real login"""
        context = dict(reader='human', cache='mixed', network='online', separateToolingSeconds=20)
        with self.assertRaises(ValueError):
            first_use.mark(self.output, 'start')
        first_use.mark(self.output, 'read', context=context)
        with self.assertRaises(FileExistsError):
            first_use.mark(self.output, 'read', context=context)
        with self.assertRaises(ValueError):
            first_use.mark(self.output, 'understood-login')
        for phase in ('configure', 'restore', 'mistake', 'retry', 'pull', 'start', 'understood-login'):
            first_use.mark(self.output, phase)
        items = [read_json_receipt(path).value for path in sorted(self.output.iterdir())]
        self.assertEqual(context, items[0]['context'])
        self.assertEqual(['mistake', 'retry'], [item['event'] for item in items[3:5]])
        self.assertGreaterEqual(items[-1]['elapsedSeconds'], items[4]['elapsedSeconds'])
        with self.assertRaises(ValueError):
            first_use.mark(self.output, 'retry')
