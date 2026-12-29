"""Synthetic rehearsal of the two public mixed-workload barriers. No image or credential acquisition."""
from copy import deepcopy
from functools import partial
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import combined_acceptance as combined
from candidate_replay import ADAPTER, PURE, digest, write
from replay_environment import JsonReceiptSnapshot, read_json_receipt
from test_managed_seed_readback import FakeAdminApi, FakeResponse, FakeTlsContext


class AdoptedRealm(FakeAdminApi):
    """Answer the real observer's direct, list, profile, client, mapper and user requests."""

    def __init__(self):
        self.google = dict(alias='google', providerId='google', internalId='broker', enabled=True, trustEmail=False,
                           storeToken=False, linkOnly=False,
                           config={'appsurface.issue888.managed': 'generic-feasibility',
                           'clientId': 'synthetic-proof-client', 'issuer': 'https://accounts.google.com',
                           'syncMode': 'IMPORT', 'defaultScope': 'openid profile email', 'clientSecret': 'masked'})
        super().__init__([self.google] * 4, realm_name='skoolit', profile_attributes=[
            dict(name='skoolit_app_user_id', permissions=dict(view=['admin'], edit=['admin']), multivalued=False)])
        self.direct = self.google
        self.scaffold = []
        self.realm = dict(id='realm', realm='skoolit', enabled=True, sslRequired='external',
                          registrationAllowed=False, loginTheme='harbor')
        origins = [f'http://{host}:{port}' for host in ('localhost', '127.0.0.1') for port in (8080, 5000, 5055)]
        origins.append('https://app-dev.getskoolit.com')
        self.client = dict(id='client', clientId='skoolit-web', publicClient=False, enabled=True,
                           protocol='openid-connect',
                           clientAuthenticatorType='client-secret', standardFlowEnabled=True, implicitFlowEnabled=False,
                           directAccessGrantsEnabled=False, serviceAccountsEnabled=False, webOrigins=origins,
                           redirectUris=[origin + '/signin-oidc' for origin in origins],
                           attributes={'post.logout.redirect.uris': '##'.join(
                               o + '/signout-callback-oidc' for o in origins)})
        common = {'appsurface.issue888.managed': 'generic-feasibility', 'jsonType.label': 'String',
                  'id.token.claim': 'true', 'access.token.claim': 'true', 'userinfo.token.claim': 'true'}
        self.mappers = [
            dict(name='skoolit app user id', id='attribute', protocol='openid-connect',
                 protocolMapper='oidc-usermodel-attribute-mapper',
                 config={**common, 'user.attribute': 'skoolit_app_user_id', 'claim.name': 'appsurface.subject_id'}),
            dict(name='skoolit identity provider alias', id='note', protocol='openid-connect',
                 protocolMapper='oidc-usersessionmodel-note-mapper',
                 config={**common, 'user.session.note': 'identity_provider', 'claim.name': 'identity_provider'})]

    def response(self, path):
        if path == '/admin/realms/' + self.realm_name:
            return FakeResponse(self.realm)
        if path.endswith('/clients?clientId=' + self.client['clientId']):
            return FakeResponse([self.client])
        if path.endswith('/clients/client/protocol-mappers/models'):
            return FakeResponse(self.mappers)
        if path.endswith(('/users?exact=true&username=admin', '/users?exact=true&username=viewer')):
            return FakeResponse(self.scaffold)
        if path.endswith('/identity-provider/instances/google'):
            return FakeResponse(self.direct)
        result = super().response(path)
        if path.endswith('/users?exact=true&username=seeded-user'):
            return FakeResponse([{**json.loads(result.body)[0], 'attributes': {
                'skoolit_app_user_id': ['skoolit-proof-app-user']}}])
        return result


def image_records():
    """Shape a synthetic inspection using the casing of VerifiedKeycloakImageEvidence.WriteAsync."""
    sha = digest(b'synthetic data')
    manifest = 'sha256:' + digest(b'manifest')
    config = 'sha256:' + digest(b'config')
    source = dict(Platform='linux/arm64', Index=manifest, PlatformManifest=manifest,
                  ConfigDigest=config, DiffIds=[config])
    inputs = [dict(Role=role, Platform=source['Platform'], IndexDigest=manifest,
                   ManifestDigest=manifest, ConfigDigest=config) for role in ('source', 'frontend', 'runtime')]
    image = dict(ManifestDigest=manifest, ConfigDigest=config, Platform='linux/arm64', DiffIds=[config])
    checks = {'runtime:immutable-handoff': manifest, 'runtime:config': config, 'runtime:platform': 'linux/arm64',
              'template:reviewed-upstream-baseline': sha, 'file:opt/wrapper': 'sha256:' + sha,
              'runtime:corretto-modules': sha, 'runtime:installed-inventory': sha}
    shared = dict(image=image, inputImages=inputs, planDigest=sha, recipeDigest=sha, policyDigest=sha,
                  templateBaselineSha256=sha)
    inspection = dict(**shared, schema='appsurface-keycloak-observed-image-v1', mode='Security',
                      inspectorVersion='docker-29-oci-v1', transformerVersion='managed-zip-v1',
                      checks=[dict(Id=key, Expected=value, Observed=value, Outcome='passed')
                              for key, value in checks.items()])
    launch = dict(updatePolicySha256=sha, resolutionSha256=sha, contextDigest=sha, launchDigest=sha, wrapperSha256=sha)
    review = dict(**shared, **launch, sourceImage=source, entrypoint='/opt/wrapper')
    return review, inspection, dict(**launch, sourceImage=deepcopy(source),
                                    ImageId=manifest, Image=manifest, planDigest=sha)


class CombinedFixture(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.owner = 'a' * 32
        self.state = self.root / self.owner / 'state'
        self.state.mkdir(parents=True)
        self.receipt = dict(createdOrPreserved=True, expectedSubject='seeded-user-id', username='seeded-user',
                            expectedRunId=self.owner, realm='skoolit', clientId='skoolit-web', code='Seeded',
                            issuer='https://localhost:8443/realms/skoolit', expectedAppSubject='skoolit-proof-app-user')
        identity = dict(daemon='local', unrelatedStateSha256='f' * 64, applicationSubject='skoolit-proof-app-user',
                        volume=dict(Name='controlled', CreatedAt='initial', Root=dict(Inode=123, DeviceMajor=1, DeviceMinor=2,
                                    BirthSeconds=123, BirthNanoseconds=10), Mountpoint='/kc'),
                        ids=dict(realm='realm', client='client', attribute='attribute', note='note',
                                 broker='broker', subject='seeded-user-id'), issuer=self.receipt['issuer'])
        self.review, inspection, self.launch = image_records()
        write(self.root / 'inspection.json', inspection)
        self.snapshot = read_json_receipt(self.root / 'inspection.json')
        artifacts = dict(backupSha256='a' * 64, restoreProofSha256='b' * 64, adoptionPlanSha256='c' * 64)
        self.review.update(**artifacts, identity=identity, inspectionSha256=self.snapshot.sha256, theme='harbor',
                           webPort=8080, keycloakPort=8443, databaseCreator=self.owner,
                           adoptedDeclarationSha256='d' * 64)
        self.transfer = dict(**artifacts, collision='UnmanagedCollision', incompatibleWrites=0, preflightWrites=0,
                             preflight='AdoptionPreflightPassed', adoption='Ready', stopped=True,
                             managedSha256='d' * 64, providerAssurance='ConfigurationObservedProviderUnverified',
                             before=deepcopy(identity), after=deepcopy(identity))
        volume = dict(Name='controlled-pg', CreatedAt='initial', Driver='local', Scope='local', Mountpoint='/pg')
        binding = 'v1:controlled:controlled-pg:school_portal:' + self.owner
        self.launch.update(owner=self.owner, webAbsent=True, seedAbsent=True, databaseHealthy=True,
                           databaseName='school_portal', Schema=5, Postgres=dict(**volume, PostgresBinding=binding),
                           postgresInspect=dict(**volume, Options=None, Labels={'appsurface.postgres': binding}),
                           daemon='local', volume=deepcopy(identity['volume']))
        self.review['sourceCommit'] = self.launch['sourceCommit'] = self.transfer['sourceCommit'] = 'f' * 40
        self.launch['packages'] = {PURE: '1' * 64, ADAPTER: '2' * 64}
        self.candidate = dict(source={'commit': 'f' * 40}, packages=deepcopy(self.launch['packages']))
        self.realm = AdoptedRealm()
        for mock in (patch.object(combined.observer.ssl, 'SSLContext', FakeTlsContext),
                     patch.object(combined.observer.http.client, 'HTTPSConnection', self.realm.connect)):
            mock.start()
            self.addCleanup(mock.stop)
        self.session = self.observer()
        write(self.state / 'worker-result.json', dict(
            result=dict(Ready=True, Code='Ready', UnknownWrites=0, RealmId='realm', ClientInternalId='client',
                        ManagedDigest='d' * 64, ProviderAssurance='ConfigurationObservedProviderUnverified')))
        (self.state / 'migration-entered').write_bytes(self.owner.encode())

    def observer(self):
        return combined.CombinedObserver(self.root, self.owner, self.review, self.transfer, self.snapshot,
                                         candidate=self.candidate, observe_launch=lambda: self.launch)

    def mapping(self):
        self.launch['seedAbsent'] = False
        for name in ('migration-completed', 'mapping-completed'):
            (self.state / name).write_bytes(self.owner.encode())
        write(self.state / 'seed-result.json', self.receipt)


class CombinedTests(CombinedFixture):
    def test_committed_mapping_releases_only_after_second_read(self):
        """protects=ordered barriers fails_when=wrong bytes, credentials or subject escape no_claim=real PostgreSQL"""
        first = self.session.checkpoint('migration-entered', 'fake')
        self.assertEqual(b'unchanged', (self.state / 'worker-read.release').read_bytes())
        self.assertFalse((self.state / 'seed-read.release').exists())
        self.mapping()
        last = self.session.checkpoint('mapping-completed', 'fake')
        self.assertEqual(b'unchanged', (self.state / 'seed-read.release').read_bytes())
        self.assertEqual(first['managedSha256'], last['managedSha256'])
        self.assertEqual(digest((self.state / 'seed-result.json').read_bytes()), last['seedReceiptSha256'])
        for value in ('fake', 'masked', 'accounts.google.com'):
            self.assertNotIn(value, json.dumps([first, last]))

    def test_neutral_managed_read_requires_no_owned_mapper(self):
        """protects=public defaults fails_when=an unexpected owned mapper qualifies no_claim=live neutral startup"""
        self.realm.realm_name = self.realm.realm['realm'] = 'appsurface-dev'
        self.realm.client.update(clientId='appsurface-web', publicClient=True)
        self.realm.broker_states = iter(())
        read = partial(combined.observer.observe, 8443, self.root / 'certificate', 'fake', managed=True,
                       realm_name='appsurface-dev', client_id='appsurface-web')
        with self.assertRaisesRegex(ValueError, 'wrong managed mapper inventory'):
            read()
        self.realm.mappers = []
        state = read()
        self.assertEqual({}, state['brokers'])
        self.assertEqual([], state['scaffoldUsers'])

    def test_sample_managed_reads_detect_only_the_injected_change(self):
        """protects=sample controls fails_when=the observer masks or rejects planned drift no_claim=live drift"""
        self.realm.realm_name = self.realm.realm['realm'] = 'sample'
        self.realm.client.update(clientId='sample-web', redirectUris=['http://localhost:8080/signin-oidc'])
        mapper = self.realm.mappers[0]
        mapper.update(name='managed-role', protocolMapper='oidc-hardcoded-claim-mapper')
        config = mapper['config']
        del config['user.attribute']
        config.update({'claim.name': 'fixture_role', 'claim.value': 'viewer'})
        self.realm.mappers = [mapper]
        self.realm.broker_states = iter([self.realm.google] * 5)
        read = partial(combined.observer.observe, 8443, self.root / 'certificate', 'fake', managed=True)
        before = read()
        for name, target, change in (
            ('post-seed-clean', self.realm.client, {}),
            ('drift-mapper', config, {'claim.value': 'adversarial'}),
            ('drift-client', self.realm.client, {'redirectUris': ['http://127.0.0.1:19999/adversarial-callback']}),
            ('drift-broker', self.realm.google, {'enabled': False}),
        ):
            with self.subTest(scenario=name), patch.dict(target, change):
                checks = []
                combined.stock.verify_post_seed_readback(
                    before, read(), JsonReceiptSnapshot({'code': 'FixtureDriftWritten' if change else 'Seeded'},
                                                        '1' * 64), scenario=name, drift=bool(change),
                    acceptance_realm=None, check=partial(combined.stock.record_check, checks))
                self.assertEqual('single-declared-change' if change else 'managed-state-unchanged', checks[-1]['name'])

    def test_unverified_adoption_cannot_be_reused(self):
        """protects=original volume fails_when=partial transfer or new IDs accepted no_claim=real adoption"""
        for update in (dict(preflightWrites=1), dict(stopped=False), dict(backupSha256=None), dict(managedSha256='f' * 64),
                       dict(after={**self.transfer['after'], 'daemon': 'replacement'})):
            with patch.dict(self.transfer, update), self.assertRaises(ValueError):
                self.observer()

    def test_matching_but_invalid_operator_inputs_never_release_startup(self):
        """protects=review invariants fails_when=matching invalid receipts pass no_claim=real lease or restore"""
        identity = self.review['identity']
        for key, value in (('Inode', True), ('Inode', 0), ('BirthSeconds', 0), ('BirthNanoseconds', -1),
                           ('BirthNanoseconds', 10**9), ('DeviceMajor', 2**32), ('DeviceMinor', -1)):
            with self.subTest(key=key, value=value), patch.dict(identity['volume']['Root'], {key: value}), \
                    patch.dict(self.transfer, before=identity, after=identity), self.assertRaisesRegex(ValueError, 'identity'):
                self.observer()
        for key, value in (('note', identity['ids']['attribute']), ('subject', '../subject'), ('broker', '')):
            with self.subTest(key=key), patch.dict(identity['ids'], {key: value}), \
                    patch.dict(self.transfer, before=identity, after=identity), self.assertRaisesRegex(ValueError, 'identity'):
                self.observer()
        identical = dict(restoreProofSha256=self.review['backupSha256'])
        with patch.dict(self.review, identical), patch.dict(self.transfer, identical), self.assertRaisesRegex(ValueError, 'restore'):
            self.observer()

    def test_worker_requires_the_reviewed_declaration_and_google_observation(self):
        path = self.state / 'worker-result.json'
        worker = json.loads(path.read_bytes())
        for change in (dict(ManagedDigest='f' * 64), dict(ProviderAssurance='NotRequested'), dict(UnknownWrites=1)):
            with self.subTest(change=change), patch.dict(worker['result'], change):
                path.write_text(json.dumps(worker))
                with self.assertRaisesRegex(ValueError, 'unverified worker'):
                    self.session.checkpoint('migration-entered', 'fake')
                self.assertFalse((self.state / 'worker-read.release').exists())
        worker['result']['ManagedDigest'] = 'f' * 64
        path.write_text(json.dumps(worker))
        self.review['workerDeclarationSha256'] = 'f' * 64
        receipt = self.observer().checkpoint('migration-entered', 'fake')
        self.assertEqual('f' * 64, receipt['workerDeclarationSha256'])

    def test_reject_unrelated_launch(self):
        """protects=exact inspected launch fails_when=swapped image, DB or volume passes no_claim=image trust"""
        for key in ('sourceCommit', 'packages', 'sourceImage', 'planDigest', 'ImageId', 'Image', 'launchDigest',
                    'contextDigest', 'resolutionSha256',
                    'daemon', 'volume', 'Schema', 'databaseName', 'owner', 'webAbsent'):
            with self.subTest(key=key), patch.dict(self.launch, {key: 'different'}), self.assertRaises(ValueError):
                self.session.checkpoint('migration-entered', 'fake')
        self.assertFalse((self.state / 'worker-read.release').exists())

    def test_receipt_changes_during_observation(self):
        """protects=two exact reads fails_when=replacement during the final census passes no_claim=ownership"""
        def replace_on_second_census(name):
            calls = iter((False, True))

            def inventory():
                if next(calls):
                    (self.state / name).write_text('{}')
                return self.launch

            return patch.object(self.session, 'observe_launch', inventory)

        worker = self.state / 'worker-result.json'
        original = worker.read_bytes()
        with replace_on_second_census(worker.name), self.assertRaisesRegex(ValueError, 'worker receipt changed'):
            self.session.checkpoint('migration-entered', 'fake')
        self.assertFalse((self.state / 'worker-read.release').exists())
        worker.write_bytes(original)
        self.session.checkpoint('migration-entered', 'fake')
        self.mapping()
        with replace_on_second_census('seed-result.json'), self.assertRaisesRegex(ValueError, 'seed receipt changed'):
            self.session.checkpoint('mapping-completed', 'fake')
        self.assertFalse((self.state / 'seed-read.release').exists())

    def test_replacement_postgres_cannot_inherit_the_label(self):
        """protects=physical DB continuity fails_when=changed creation time or label passes no_claim=SQL lookup"""
        self.session.checkpoint('migration-entered', 'fake')
        self.mapping()
        labels = self.launch['postgresInspect']['Labels']
        with patch.dict(labels, {'appsurface.postgres': 'changed'}), self.assertRaises(ValueError):
            self.session.checkpoint('mapping-completed', 'fake')
        for name in ('Postgres', 'postgresInspect'):
            self.launch[name]['CreatedAt'] = 'later'
        with self.assertRaisesRegex(ValueError, 'volume changed'):
            self.session.checkpoint('mapping-completed', 'fake')
        self.assertFalse((self.state / 'seed-read.release').exists())

    def test_unqualified_image_receipts(self):
        """protects=native evidence boundary fails_when=wrong platform or failed check passes no_claim=native run"""
        for key, value in (('schema', 'v2'), ('mode', 'ThemeOnly'), ('image', {'Platform': 'linux/amd64'}),
                           ('checks', [dict(Id='test', Outcome='failed')]), ('inputImages', [])):
            with patch.dict(self.snapshot.value, {key: value}), self.assertRaises(ValueError):
                combined.check_image(self.review, self.snapshot, self.launch)
        with patch.dict(self.review, {'inspectionSha256': '0' * 64}), self.assertRaises(ValueError):
            combined.check_image(self.review, self.snapshot, self.launch)

    def test_incomplete_or_ambiguous_observations(self):
        """protects=pre-seed state fails_when=stable invalid or incomplete settings pass no_claim=live broker"""
        def invalid(change):
            self.realm.broker_states = iter([self.realm.google])
            with change, self.assertRaises(ValueError):
                self.session.checkpoint('migration-entered', 'fake')
            self.assertFalse((self.state / 'worker-read.release').exists())

        invalid(patch.object(self.realm, 'scaffold', [{'username': 'admin'}]))
        invalid(patch.object(self.realm, 'mappers', self.realm.mappers * 2))
        invalid(patch.dict(self.realm.client, implicitFlowEnabled=0))
        invalid(patch.dict(self.realm.mappers[0]['config'], {'id.token.claim': 'false'}))
        invalid(patch.dict(self.realm.google, trustEmail=True))
        invalid(patch.object(self.realm, 'direct', {**self.realm.google, 'config': {'issuer': 'not retained'}}))

    def test_wrong_checkpoint_or_early_web(self):
        """protects=atomic releases fails_when=stale or intervening startup passes no_claim=workload cancellation"""
        marker = self.state / 'migration-entered'
        marker.write_text(self.owner + '\n')
        with self.assertRaises(ValueError):
            self.session.checkpoint('migration-entered', 'fake')
        marker.write_text(self.owner)
        with patch.object(self.session, 'observe_launch', side_effect=[
                self.launch, {**self.launch, 'webAbsent': False}]):
            with self.assertRaises(ValueError):
                self.session.checkpoint('migration-entered', 'fake')
        self.assertFalse((self.state / 'worker-read.release').exists())

    def test_seed_drift_withholds_web(self):
        """protects=post-seed identity fails_when=legal issuer state changes undetected no_claim=real Google"""
        self.session.checkpoint('migration-entered', 'fake')
        self.mapping()
        del self.realm.google['config']['issuer']
        with self.assertRaisesRegex(ValueError, 'managed drift'):
            self.session.checkpoint('mapping-completed', 'fake')
        self.assertFalse((self.state / 'seed-read.release').exists())

    def test_stale_seed_withholds_web(self):
        """protects=run identity fails_when=old receipt releases web no_claim=application signoff"""
        self.session.checkpoint('migration-entered', 'fake')
        self.receipt['expectedRunId'] = 'b' * 32
        self.mapping()
        with self.assertRaisesRegex(ValueError, 'identity mismatch'):
            self.session.checkpoint('mapping-completed', 'fake')
        self.assertFalse((self.state / 'seed-read.release').exists())
