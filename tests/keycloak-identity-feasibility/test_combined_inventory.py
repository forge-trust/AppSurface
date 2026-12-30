"""Controlled integrated protocol on disposable files with synthetic HTTP responses and Docker inventory.

protects=independent launch inputs, exact workload ordering, cancellation and two atomic releases
fails_when=an unreviewed or interrupted launch admits a dependent or lifts the wrong barrier
no_claim=container execution, real image, operator approval, browser, database or physical lease
"""
from copy import deepcopy
import json
from unittest.mock import patch
from zipfile import ZipFile

from candidate_replay import ADAPTER, PURE, digest, write
import combined_acceptance as acceptance
from combined_inventory import (FIXTURE_SDK_IMAGE, MIGRATION, MAPPING, POSTGRES, LaunchInventory,
                                check_packages, launch_digest)
from replay_environment import supervised_lease_directory
from test_combined_acceptance import CombinedFixture


def volume(name, destination, writable=True):
    return dict(Type='volume', Name=name, Destination=destination, RW=writable)


def state(live):
    return dict(Status='running' if live else 'exited', Pid=12 if live else 0, ExitCode=0,
                Running=live, Paused=False, Restarting=False)


class InventoryTests(CombinedFixture):
    pid = 125

    def setUp(self):
        super().setUp()
        self.archives = {}
        self.candidate['version'] = '0.1.0'
        for name in (PURE, ADAPTER):
            path = self.root / (name + '.nupkg')
            self.archives[name] = path
            with ZipFile(path, 'w') as package:
                package.writestr(name + '.nuspec', f'''<package><metadata><id>{name}</id><version>0.1.0</version>
                    <repository type="git" url="https://github.com/forge-trust/AppSurface"
                    commit="{'f' * 40}" /></metadata></package>''')
            self.candidate['packages'][name] = digest(path.read_bytes())

        self.settings = dict(Entrypoint=[self.review['entrypoint']], Env=[
            'HARBOR_PRIVACY_URL=https://legal.harbor.example/privacy/',
            'HARBOR_TERMS_URL=https://legal.harbor.example/terms/',
            'HARBOR_SUPPORT_URL=https://desk.harbor.example/support/'])
        self.review['launchDigest'] = launch_digest(self.settings, self.review['entrypoint'])
        self.review['repair'] = dict(OriginalSha256='1' * 64, PristineSha256='2' * 64, DerivedSha256='3' * 64)
        identity = self.review['identity']
        kc = deepcopy(identity['volume'])
        root = kc.pop('Root')
        self.registration = self.root / 'registration.json'
        fields = ('image', 'inputImages', 'theme', 'sourceImage', 'entrypoint', 'planDigest', 'recipeDigest', 'policyDigest', 'repair', 'launchDigest',
                  'wrapperSha256', 'templateBaselineSha256', 'updatePolicySha256', 'resolutionSha256', 'contextDigest')
        self.plan = dict(owner=self.owner, databaseCreator=self.owner, volume=dict(DaemonId='local', **kc, **root),
                         issuer=identity['issuer'], webPort=8080, **{key: self.review[key] for key in fields})
        write(self.registration, self.plan)
        self.review['databaseCreator'] = None
        self.volumes = [dict(kc, Driver='local', Scope='local', Options=None),
                        dict(self.launch['postgresInspect'], Options=None)]
        image = self.review['image']
        self.local = dict(Id=image['ManifestDigest'], Os='linux', Architecture='arm64',
                          RootFS=dict(Layers=list(image['DiffIds'])))
        self.active = supervised_lease_directory(self.root, 'local', 'controlled') / 'active.json'
        self.active.parent.mkdir()
        self.database = dict(Id='9' * 64, Name='/mixed-pg-' + self.owner, HostConfig=dict(PortBindings={}),
                             State=dict(state(True), Health=dict(Status='healthy')),
                             Config=dict(Env=['POSTGRES_DB=school_portal'], Image='postgres:16.16@' + POSTGRES),
                             Mounts=[volume('controlled-pg', '/var/lib/postgresql/data'),
                                     volume('mixed-socket-' + self.owner, '/var/run/postgresql')])
        self.install(MIGRATION)
        self.stopped = False
        self.retained = False
        self.commands = []
        self.extra_names = []
        docker = patch.object(LaunchInventory, 'docker', side_effect=self.docker)
        docker.start()
        self.addCleanup(docker.stop)

    def install(self, roles):
        self.containers = []
        records = []
        for index, role in enumerate(roles, 1):
            name = 'appsurface-owned-' + self.owner + '-' + role
            identifier = str(index) * 64
            record = dict(Id=identifier, Name=name, Role=role, Image=FIXTURE_SDK_IMAGE, ImageId='sha256:' + '4' * 64)
            config = dict(Labels={'appsurface.run': self.owner})
            mounts = []
            if role == 'keycloak':
                record.update(Image=self.local['Id'], ImageId=self.local['Id'],
                              BrandedLaunchDigest=self.review['launchDigest'])
                mounts.append(volume('controlled', '/opt/keycloak/data'))
                config.update(self.settings)
            if role in ('migration', 'subject-map'):
                config.update(Env=['PGDATABASE=school_portal'])
                mounts.append(volume('mixed-socket-' + self.owner, '/var/run/postgresql', False))
            config.update(Image=record['Image'])
            records.append(record)
            self.containers.append(dict(Id=identifier, Name='/' + name, Config=config, Image=record['ImageId'],
                                        State=state(role in ('anchor', 'keycloak', roles[-1])), Mounts=mounts))
        self.marker = dict(Schema=5, OwnerId=self.owner, DaemonId='local', VolumeName='controlled',
                           Volume=self.review['identity']['volume'], OwnerProcess=dict(Role='apphost', Pid=self.pid),
                           Postgres=self.launch['Postgres'], RunRoot=str(self.state.parent),
                           StagingComplete=True, OwnerFenceEstablished=True, LaunchUncertain=False, Containers=records)
        self.active.write_text(json.dumps(self.marker))

    def docker(self, *args):
        self.commands.append(args)
        if args == ('info', '--format', '{{.ID}}'):
            return 'local'
        if args[:4] == ('ps', '-aq', '--no-trunc', '--filter'):
            ids = [item['Id'] for item in self.containers]
            return {'label=appsurface.run=' + self.owner: '\n'.join(ids),
                    'name=^/appsurface-owned-' + self.owner + '-': '\n'.join(ids + self.extra_names),
                    'volume=controlled-pg': self.database['Id'], 'volume=controlled': self.containers[1]['Id']}[args[4]]
        if args == ('inspect', *(item['Id'] for item in self.containers), 'mixed-pg-' + self.owner):
            return json.dumps([*self.containers, self.database])
        if args == ('volume', 'inspect', 'controlled', 'controlled-pg'):
            return json.dumps(self.volumes)
        if args == ('volume', 'inspect', 'controlled-pg'):
            return json.dumps(self.volumes[1:])
        if args == ('image', 'inspect', self.local['Id']):
            return json.dumps([self.local])
        self.fail('unexpected Docker command')

    def poll(self):
        if (self.state / 'worker-read.release').exists() and len(self.containers) == len(MIGRATION):
            self.mapping()
            self.install(MAPPING)
        return 0 if self.stopped else None

    def terminate(self):
        self.stopped = True
        if not self.retained:
            self.active.unlink()
        write(self.root / 'result.json', dict(OwnerId=self.owner, ExitCode=0, Code='Completed',
                                               ActiveRetained=self.retained, StopSeconds=10))

    def wait(self, timeout):
        self.assertTrue(self.stopped)
        return 0

    def exercise(self):
        return acceptance.observe_public_host(self, case=self.root, run_root=self.root, lease_root=self.root,
                                              review=self.review, transfer=self.transfer, candidate=self.candidate,
                                              archives=self.archives, admin_password='synthetic-secret')

    def inventory(self):
        return LaunchInventory(run=self.state.parent, lease_root=self.root, registration=self.registration,
                               review=self.review, candidate=self.candidate, archives=self.archives, host_pid=self.pid)

    def test_both_real_observer_barriers(self):
        with self.exercise() as session:
            self.assertEqual(self.owner.encode(), (self.root / 'start.release').read_bytes())
            self.assertEqual(b'unchanged', (self.state / 'seed-read.release').read_bytes())
            self.assertEqual(self.launch['Postgres'], session.postgres)
            for name in ('migration-entered', 'mapping-completed'):
                receipt = (self.root / (name + '.json')).read_text()
                self.assertNotIn('synthetic-secret', receipt)
                self.assertNotIn('HARBOR', receipt)
        self.assertTrue(self.stopped)
        self.assertEqual(4, self.commands.count(('image', 'inspect', self.local['Id'])))

    def test_reject_before_any_start(self):
        self.review['inspectionSha256'] = None
        with self.assertRaisesRegex(ValueError, 'wrong image inspection'), self.exercise():
            self.fail()
        self.assertTrue(self.stopped)
        self.assertFalse((self.root / 'start.release').exists())

    def test_drift_cancels_without_release(self):
        self.database['State']['Health']['Status'] = 'unhealthy'
        with self.assertRaisesRegex(ValueError, 'database'), self.exercise():
            self.fail()
        self.assertTrue(self.stopped)
        self.assertFalse((self.state / 'worker-read.release').exists())
        self.assertFalse((self.state / 'seed-read.release').exists())

    def test_early_unlabelled_container_withholds_the_first_release(self):
        self.extra_names.append('c' * 64)
        with self.assertRaisesRegex(ValueError, 'owner census'), self.exercise():
            self.fail()
        self.assertFalse((self.state / 'worker-read.release').exists())
        self.assertTrue(self.stopped)

    def test_retained_owner_never_counts_as_stopped(self):
        self.retained = True
        with self.assertRaisesRegex(ValueError, 'unverified public stop'), self.exercise():
            pass

    def test_stop_timeout_preserves_the_original_failure(self):
        self.review['inspectionSha256'] = None
        with patch.object(self, 'wait', side_effect=TimeoutError()), self.assertRaisesRegex(
                RuntimeError, 'stop uncertain') as error, self.exercise():
            self.fail()
        self.assertIsInstance(error.exception.__cause__, ValueError)
        self.assertFalse((self.root / 'start.release').exists())

    def test_changed_database_stamp_blocks_restart_before_registration_release(self):
        self.review.update(databaseCreator='b' * 32, originalPostgres=self.launch['Postgres'])
        self.plan.update(databaseCreator='b' * 32)
        self.registration.write_text(json.dumps(self.plan))
        binding = self.launch['Postgres']['PostgresBinding'][:-32] + 'b' * 32
        self.launch['Postgres']['PostgresBinding'] = self.volumes[1]['Labels']['appsurface.postgres'] = binding
        self.volumes[1]['CreatedAt'] = 'changed'
        with self.assertRaisesRegex(ValueError, 'database identity'), self.exercise():
            self.fail()
        self.assertFalse((self.root / 'start.release').exists())

    def test_wrong_package_source_and_archive(self):
        with patch.dict(self.candidate['source'], commit='1' * 40), self.assertRaisesRegex(ValueError, 'source'):
            check_packages(self.archives, self.candidate)
        self.archives[PURE].write_bytes(b'changed')
        with self.assertRaisesRegex(ValueError, 'package changed'):
            self.inventory()()
        self.assertFalse(self.commands)

    def test_reject_ambiguous_or_incomplete_inputs(self):
        """protects=live projection fails_when=an input can be omitted no_claim=real inspection"""
        self.review['databaseCreator'] = self.owner
        acceptance.check_registration(self.review, self.plan, self.snapshot)
        for key in ('recipeDigest', 'policyDigest', 'updatePolicySha256', 'inputImages', 'theme', 'image', 'repair',
                    'sourceImage', 'resolutionSha256', 'volume', 'launchDigest',
                    'databaseCreator', 'issuer', 'contextDigest', 'templateBaselineSha256'):
            with self.subTest(key=key), patch.dict(self.plan, {key: None}), self.assertRaises(ValueError):
                acceptance.check_registration(self.review, self.plan, self.snapshot)
        with patch.dict(self.containers[1]['Config'], Env=self.settings['Env'] * 2), self.assertRaises(ValueError):
            self.inventory()()

    def test_wrong_container_or_marker(self):
        inventory = self.inventory()
        inventory()
        for target, change in (
            (self.local['RootFS'], dict(Layers=[])),
            (self.local, dict(Architecture='amd64')),
            (self.database['HostConfig'], dict(PortBindings={'5432': []})),
            (self.volumes[1], dict(Mountpoint='/other')),
            (self.containers[1]['Config'], dict(Entrypoint=['other'])),
            (self.containers[2]['State'], dict(ExitCode=9)),
            (self.containers[3]['Mounts'][0], dict(RW=True)),
            (self.containers[0]['Config'], dict(Labels={})),
            (self.database, dict(Id='8' * 64)),
        ):
            with self.subTest(change=change), patch.dict(target, change), self.assertRaises((ValueError, KeyError)):
                inventory()
        self.active.write_text(json.dumps(self.marker, indent=2))
        with self.assertRaisesRegex(ValueError, 'replaced owner'):
            inventory()
        for changes in (dict(OwnerId='b' * 32), dict(Schema=4), dict(LaunchUncertain=True)):
            self.active.write_text(json.dumps({**self.marker, **changes}))
            with self.assertRaisesRegex(ValueError, 'lease'):
                inventory()
