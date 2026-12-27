"""Check the mixed replay's evidence boundaries without a daemon, database or browser."""
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

import replay


class ReplayTests(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.owner = 'a' * 32

    def proof(self):
        with patch.object(replay.tempfile, 'mkdtemp', return_value=self.root), \
                patch.object(replay, 'ports', return_value=(1234, 5678)), \
                patch.object(replay, 'docker', side_effect=['synthetic-daemon', '']), patch('builtins.print'):
            return replay.Proof()

    def test_failure_controls_and_positive_witness_use_the_instrumented_host(self):
        proof = self.proof()
        with patch.object(replay.subprocess, 'Popen') as launch:
            for name in [*replay.CONTROLS, 'observed', 'uncertain']:
                proof.launch(name)
                self.assertEqual(['dotnet', replay.INSTRUMENTED], launch.call_args.args[0])
            for name in ('fresh', 'restart', 'loss', 'recovered'):
                proof.launch(name)
                self.assertEqual(['dotnet', replay.HOST], launch.call_args.args[0])

    def test_owner_waits_for_publication_and_rejects_partial_records(self):
        pending = self.root / 'owner.pending'
        published = self.root / 'owner'
        pending.write_bytes(b'abc')
        child = Mock()
        child.poll.return_value = None

        def publish(_):
            pending.write_bytes(self.owner.encode('ascii'))
            pending.rename(published)

        with patch.object(replay.time, 'sleep', side_effect=publish):
            self.assertEqual(self.owner, replay.read_owner(child, self.root))
        child.poll.assert_called_once()
        for invalid in (b'', b'abc', self.owner.encode('ascii') + b'\n'):
            published.write_bytes(invalid)
            with self.assertRaisesRegex(RuntimeError, 'invalid owner'):
                replay.read_owner(child, self.root)

    def test_intent_survives_web_removal_and_requires_the_current_migration_witness(self):
        for name in [*replay.CONTROLS, 'observed']:
            with self.subTest(name=name):
                case = self.root / name
                case.mkdir()
                receipt = case / 'launch-intents.json'
                migration = ['migration-intent']
                with_web = [*migration, 'real-web-intent']
                expected = with_web if name == 'observed' else migration
                receipt.write_text(json.dumps(dict(OwnerId=self.owner, Intents=expected)))
                replay.verify_launch_intents(case, self.owner)
                for intents in ([], migration if name == 'observed' else with_web):
                    receipt.write_text(json.dumps(dict(OwnerId=self.owner, Intents=intents)))
                    with self.assertRaisesRegex(RuntimeError, 'intent'):
                        replay.verify_launch_intents(case, self.owner)
                receipt.write_text(json.dumps(dict(OwnerId='b' * 32, Intents=expected)))
                with self.assertRaisesRegex(RuntimeError, 'intent'):
                    replay.verify_launch_intents(case, self.owner)

    def test_timeout_allows_observation_and_shutdown_but_enforces_the_same_stop_limit(self):
        case = self.root / 'timeout'
        case.mkdir()
        (case / 'host.log').touch()
        child = Mock()
        child.wait.return_value = 1
        proof = self.proof()
        with patch('builtins.print'), patch.object(replay, 'docker', side_effect=AssertionError('unexpected Docker request')):
            result = dict(OwnerId=self.owner, Code='ASKEYC032', ExitCode=1, ActiveRetained=False, StopSeconds=29)
            (case / 'result.json').write_text(json.dumps(result))
            proof.finish(child, case, 'ASKEYC032')
            self.assertGreaterEqual(child.wait.call_args.kwargs['timeout'], 40 + 30)
            result['StopSeconds'] = 30
            (case / 'result.json').write_text(json.dumps(result))
            with self.assertRaisesRegex(RuntimeError, 'shutdown exceeded'):
                proof.finish(child, case, 'ASKEYC032')


if __name__ == '__main__':
    unittest.main()
