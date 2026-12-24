"""Credential and failure boundaries for the stock, local-only realm adoption driver."""

import importlib.util
import json
import os
from pathlib import Path
import secrets
import socket
import ssl
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch


spec = importlib.util.spec_from_file_location('realm_adoption', Path(__file__).with_name('run-realm-adoption.py'))
driver = importlib.util.module_from_spec(spec)
spec.loader.exec_module(driver)


class AdoptionDriverTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)

    @unittest.skipUnless(sys.platform == 'darwin', 'The stock driver uses macOS LibreSSL.')
    def test_preparation_leaves_only_the_public_pin(self):
        inputs, key = driver.prepare_inputs(self.root)
        pin = self.root / 'server.crt'
        self.assertEqual([pin], list(self.root.iterdir()))
        self.assertTrue(key.startswith(b'-----BEGIN ') and b'PRIVATE KEY' in key)
        public = pin.read_bytes()
        self.assertTrue(public.startswith(b'-----BEGIN CERTIFICATE-----'))
        self.assertFalse(b'PRIVATE KEY' in public)
        self.assertFalse(any(value.encode() in public for name, value in inputs.items() if name != 'port'))

    @unittest.skipUnless(sys.platform in ('darwin', 'linux'), 'Requires Unix sockets.')
    def test_phase_receives_inputs_only_on_the_private_socket(self):
        inputs = {'userPassword': secrets.token_hex(32)}
        endpoint = self.root / 'in.sock'
        with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as client, patch.object(subprocess, 'Popen') as launch:
            client.settimeout(2)
            process = launch.return_value.__enter__.return_value
            process.poll.side_effect = [None, 0]
            process.wait.return_value = 0

            def connect():
                self.assertTrue(endpoint.is_socket())
                client.connect(os.path.relpath(endpoint))
                return process

            launch.return_value.__enter__.side_effect = connect
            self.assertEqual(0, driver.run_test(self.root, inputs, {}))
            with client.makefile('rb') as stream:
                self.assertTrue(json.load(stream) == inputs)
            self.assertFalse(endpoint.exists())
            self.assertFalse(inputs['userPassword'] in str(launch.call_args))
            self.assertEqual(subprocess.DEVNULL, launch.call_args.kwargs['stdout'])
            self.assertEqual(subprocess.DEVNULL, launch.call_args.kwargs['stderr'])

    @unittest.skipUnless(sys.platform in ('darwin', 'linux'), 'Requires Unix sockets.')
    def test_discovery_exit_without_a_reader_is_not_success(self):
        with patch.object(subprocess, 'Popen') as launch:
            launch.return_value.__enter__.return_value.poll.return_value = 0
            with self.assertRaisesRegex(RuntimeError, 'did not request'):
                driver.run_test(self.root, {}, {})

    def fixture(self):
        info = dict(ID='daemon', OSType='linux', OperatingSystem='Docker Desktop', Architecture='arm64')
        image = dict(Os='linux', Architecture='arm64', Config={'User': '1000'}, Id='image')
        with patch.object(driver.DockerFixture, 'cli', side_effect=[
                Mock(stdout=json.dumps(info)), Mock(stdout=json.dumps([image]))]):
            fixture = driver.DockerFixture(self.root, 8443)
        fixture.container = 'a' * 64
        fixture.volume_identity = (fixture.volume, 'created', '/data')
        fixture.require_volume = Mock()
        fixture.save()
        fixture.certificate.write_bytes(b'public pin')
        return fixture

    def test_changed_private_mount_blocks_delivery_before_attach(self):
        fixture = self.fixture()
        host = dict(Privileged=False, RestartPolicy={'Name': 'no'}, CapDrop=['ALL'], LogConfig={'Type': 'none'},
                    PortBindings={'8443/tcp': [{'HostIp': '127.0.0.1', 'HostPort': '8443'}]},
                    Tmpfs={'/tmp': driver.TMPFS})
        config = dict(Image=driver.IMAGE, Labels={driver.OWNER_LABEL: fixture.owner}, User='1000',
                      OpenStdin=True, Tty=False, Entrypoint=['/bin/bash'], Cmd=fixture.command)
        item = dict(Id=fixture.container, Name='/' + fixture.name, Image=fixture.image_id, HostConfig=host,
                    Config=config, State={}, Mounts=[dict(Type='volume', Name=fixture.volume, Source='/data',
                                                        Destination=driver.DATA, RW=True)])
        fixture.cli = lambda *_args, **_kwargs: Mock(stdout=json.dumps([item]))
        self.assertEqual({}, fixture.inspect_container())
        for target, field, unsafe in [(host, 'Tmpfs', {}), (config, 'Tty', True), (config, 'Cmd', ['other']),
                                      (host, 'LogConfig', {'Type': 'json-file'}), (config, 'User', '0')]:
            with self.subTest(field=field), patch.dict(target, {field: unsafe}), \
                    patch.object(subprocess, 'Popen') as launch:
                with self.assertRaisesRegex(RuntimeError, 'profile changed'):
                    fixture.start(b'key')
                launch.assert_not_called()

    def test_start_retries_transient_failures_but_stops_on_a_bad_pin(self):
        fixture = self.fixture()
        fixture.inspect_container = Mock(return_value=dict(Status='created', Running=False, Paused=False,
                                                            Restarting=False, Pid=0))
        password = secrets.token_hex(32)
        key = secrets.token_hex(32).encode()
        with patch.object(subprocess, 'Popen') as launch, patch.object(ssl, 'SSLContext'), \
                patch.object(driver.http.client, 'HTTPSConnection') as connect, \
                patch.object(driver.time, 'sleep') as sleep:
            launch.return_value.poll.return_value = None
            pipe = launch.return_value.stdin.__enter__.return_value
            connect.return_value.request.side_effect = [ConnectionRefusedError(), ssl.SSLCertVerificationError()]
            with self.assertRaisesRegex(RuntimeError, 'certificate verification'):
                fixture.start(key, password)
            self.assertTrue(pipe.write.call_args.args[0] == b'\0'.join([password.encode(), key, b'public pin', b'']))
            self.assertFalse(password in str(launch.call_args))
            self.assertEqual(subprocess.DEVNULL, launch.call_args.kwargs['stderr'])
            sleep.assert_called_once_with(0.5)
            self.assertEqual(2, connect.return_value.close.call_count)
