"""Independent observer for the public PostgreSQL, adopted realm and branded image rehearsal.

protects=exact inspected launch, original identities and two ordered read barriers
fails_when=a replacement, incomplete read or seed drift releases a dependent
no_claim=operator authorization, live execution, image trust, clean stop or release approval
"""
from __future__ import annotations

import importlib.util
import json
from contextlib import contextmanager
from copy import deepcopy
from functools import partial
from pathlib import Path
import re
import time

from candidate_replay import ADAPTER, PURE, digest, is_hash, require, write
from combined_inventory import LaunchInventory, check_packages
from replay_environment import parse_single_inspect, publish_bytes_exclusive, read_json_receipt

# Reuse the read-only Admin API client and the same Google policy as the stock replay.
_spec = importlib.util.spec_from_file_location('stock_replay', Path(__file__).with_name('run-normal-supervised.py'))
stock = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(stock)
observer = stock.readback
SYNTHETIC_HARBOR_BASELINE = 'ac0bdaa0d337ac803434ec5c44e7f3769a4d2ed267ae347a2486d168dd5b9b2e'


def oci_digest(value):
    return isinstance(value, str) and value.startswith('sha256:') and is_hash(value[7:])


def check_inspection(review, inspection, launch):
    """Compare pinned #991 WriteAsync bytes and #1009 launch observations. This cannot authorize launch."""
    record = inspection.value
    require(inspection.sha256 == review['inspectionSha256']
            and record['schema'] == 'appsurface-keycloak-observed-image-v1'
            and record['mode'] == 'Security' and record['inspectorVersion'] == 'docker-29-oci-v1'
            and record['transformerVersion'] == 'managed-zip-v1', 'wrong image inspection')
    for key in ('planDigest', 'recipeDigest', 'policyDigest', 'templateBaselineSha256'):
        require(is_hash(review[key]) and record[key] == review[key], 'wrong image input')
    for key in ('updatePolicySha256', 'resolutionSha256', 'contextDigest', 'wrapperSha256'):
        require(is_hash(review[key]) and launch[key] == review[key], 'wrong launch input')
    require(review['templateBaselineSha256'] != SYNTHETIC_HARBOR_BASELINE, 'synthetic template')
    image = record['image']
    source = review['sourceImage']
    require(image == review['image'] and source == launch['sourceImage']
            and image['Platform'] == source['Platform'] == 'linux/arm64'
            and source['DiffIds'] and image['DiffIds'] and all(oci_digest(value) for value in (
                source['Index'], source['PlatformManifest'], source['ConfigDigest'], *source['DiffIds'],
                image['ManifestDigest'], image['ConfigDigest'], *image['DiffIds'])), 'wrong platform or image')
    expected = dict(Role='source', IndexDigest=source['Index'], ManifestDigest=source['PlatformManifest'],
                    ConfigDigest=source['ConfigDigest'], Platform=source['Platform'])
    require([item for item in record['inputImages'] if item['Role'] == 'source'] == [expected]
            and record['inputImages'] == review['inputImages']
            and [item['Role'] for item in record['inputImages']] == ['source', 'frontend', 'runtime']
            and all(item['Platform'] == 'linux/arm64' and all(oci_digest(item[field]) for field in
                    ('IndexDigest', 'ManifestDigest', 'ConfigDigest')) for item in record['inputImages']),
            'substituted image input')
    checks = observer.unique_fields((item['Id'], item) for item in record['checks'])
    require(all(item['Outcome'] == 'passed' and item['Expected'] and item['Expected'] == item['Observed']
                for item in checks.values()), 'failed image checks')
    for key, value in (('runtime:immutable-handoff', image['ManifestDigest']),
                       ('runtime:config', image['ConfigDigest']), ('runtime:platform', image['Platform']),
                       ('template:reviewed-upstream-baseline', review['templateBaselineSha256']),
                       ('file:' + review['entrypoint'].lstrip('/'), 'sha256:' + review['wrapperSha256'])):
        require(checks[key]['Observed'] == value, 'missing launch check')
    require({'runtime:corretto-modules', 'runtime:installed-inventory'} <= checks.keys()
            and launch['planDigest'] == record['planDigest'], 'image differs from launch')


def check_image(review, inspection, launch):
    """Compare an actual container observation after matching the original plan and inspection."""
    check_inspection(review, inspection, launch)
    require(is_hash(review['launchDigest']) and launch['launchDigest'] == review['launchDigest']
            and launch['ImageId'] == launch['Image'] == review['image']['ManifestDigest'], 'wrong launch')


def check_registration(review, registration, inspection):
    """Withhold startup if the public host registered a different image, volume, database or issuer."""
    check_inspection(review, inspection, registration)
    identity = review['identity']
    volume = identity['volume']
    expected = dict(DaemonId=identity['daemon'], Name=volume['Name'], CreatedAt=volume['CreatedAt'],
                    Mountpoint=volume['Mountpoint'], **volume['Root'])
    require(observer.same_state(registration['volume'], expected)
            and registration['issuer'] == identity['issuer'] == f"https://localhost:{review['keycloakPort']}/realms/skoolit"
            and registration['webPort'] == review['webPort']
            and registration['databaseCreator'] == review['databaseCreator']
            and isinstance(review['databaseCreator'], str) and re.fullmatch('[0-9a-f]{32}', review['databaseCreator'])
            and review['theme'] == 'harbor' and is_hash(review['launchDigest'])
            and all(registration[key] == review[key] for key in
                    ('image', 'inputImages', 'theme', 'recipeDigest', 'policyDigest', 'templateBaselineSha256', 'entrypoint',
                     'repair', 'launchDigest')),
            'unreviewed registration')
    repair = registration['repair']
    require(set(repair) == {'OriginalSha256', 'PristineSha256', 'DerivedSha256'}
            and all(is_hash(value) for value in repair.values()) and len(set(repair.values())) == 3,
            'incomplete repair')


def valid_subject_ids(ids):
    """Require all six immutable addresses with distinct mapper IDs on review and live readback."""
    return (set(ids) == {'realm', 'client', 'attribute', 'note', 'broker', 'subject'}
            and all(isinstance(value, str) and re.fullmatch('[a-zA-Z0-9_-]{1,128}', value) for value in ids.values())
            and ids['attribute'] != ids['note'])


def verify_transfer(review, transfer):
    """Require a reviewed stopped handoff from the operator. A disposable stock fixture cannot supply it."""
    require(transfer['backupSha256'] != transfer['restoreProofSha256']
            and all(is_hash(transfer[key]) and transfer[key] == review[key]
                    for key in ('backupSha256', 'restoreProofSha256', 'adoptionPlanSha256')),
            'missing backup, isolated restore or adoption plan')
    require(transfer['collision'] == 'UnmanagedCollision' and transfer['preflight'] == 'AdoptionPreflightPassed'
            and all(type(transfer[key]) is int and transfer[key] == 0
                    for key in ('incompatibleWrites', 'preflightWrites'))
            and transfer['adoption'] == 'Ready' and transfer['stopped'] is True
            and transfer['providerAssurance'] == 'ConfigurationObservedProviderUnverified'
            and is_hash(transfer['managedSha256']) and transfer['managedSha256'] == review['adoptedDeclarationSha256'],
            'unverified adoption')
    volume = review['identity']['volume']
    root = volume['Root']
    ids = review['identity']['ids']
    require(all(isinstance(value, str) and value.strip()
                for value in (review['identity']['daemon'], volume['CreatedAt'], volume['Name']))
            and volume['Mountpoint'].startswith('/')
            and all(type(root[key]) is int and lower <= root[key] < upper for key, lower, upper in (
                ('DeviceMajor', 0, 2**32), ('DeviceMinor', 0, 2**32), ('Inode', 1, 2**64),
                ('BirthSeconds', 1, 2**63), ('BirthNanoseconds', 0, 10**9)))
            and valid_subject_ids(ids)
            and review['identity']['applicationSubject'] == 'skoolit-proof-app-user'
            and is_hash(review['identity']['unrelatedStateSha256']), 'incomplete reviewed identity')
    require(observer.same_state(transfer['before'], review['identity'])
            and observer.same_state(transfer['after'], review['identity']), 'adoption changed identity')


def postgres_identity(volume, observed, keycloak, creator):
    """Check the original database stamp against Docker both before reuse and during the two barriers."""
    expected = keycloak + '-pg'
    binding = f'v1:{keycloak}:{expected}:school_portal:{creator}'
    require(volume['Name'] == expected and observed['Options'] in (None, {})
            and volume['CreatedAt'] and volume['Mountpoint'].startswith('/')
            and volume['Driver'] == volume['Scope'] == 'local' and re.fullmatch('[0-9a-f]{32}', creator)
            and observed['Labels']['appsurface.postgres'] == volume['PostgresBinding'] == binding
            and all(observed[key] == volume[key] for key in ('Name', 'CreatedAt', 'Mountpoint', 'Driver', 'Scope')),
            'unverified database identity')
    return deepcopy(volume)


def subject_identity(state):
    """Preserve the original IDs, including both mapper addresses and the broker's immutable internal ID."""
    result = dict(realm=state['realm']['id'], client=state['client']['id'],
                  attribute=state['mappers']['skoolit app user id']['id'],
                  note=state['mappers']['skoolit identity provider alias']['id'],
                  broker=state['brokers']['google']['internalId'], subject=state['seed']['id'])
    require(valid_subject_ids(result), 'ambiguous identity')
    return result


class CombinedObserver:
    """Hold only the two finite workload barriers. The host retains cancellation, shutdown and cleanup."""

    def __init__(self, root, owner, review, transfer, inspection, *, candidate, observe_launch):
        """Bind one owner to immutable reviewed inputs and an independent live inventory callback."""
        require(re.fullmatch('[0-9a-f]{32}', owner), 'invalid owner')
        require(review['sourceCommit'] == candidate['source']['commit'] == transfer['sourceCommit']
                and re.fullmatch('[a-f0-9]{40}', review['sourceCommit']), 'wrong operator revision')
        self.packages = deepcopy(candidate['packages'])
        require(self.packages.keys() == {PURE, ADAPTER} and all(is_hash(sha) for sha in self.packages.values()),
                'incomplete package pins')
        verify_transfer(review, transfer)
        self.owner = owner
        self.run = Path(root) / owner
        self.state = self.run / 'state'
        self.review = deepcopy(review)
        self.inspection = deepcopy(inspection)
        self.observe_launch = observe_launch
        self.baseline = None
        self.worker = None
        self.postgres = self.review.get('originalPostgres')
        require(self.postgres is not None or owner == review['databaseCreator'], 'missing original database identity')

    def check_phase(self, after_seed):
        """Require exact owner bytes, finite workload order, database identity and no early web intent."""
        launch = self.observe_launch()
        identity = self.review['identity']
        require(launch['sourceCommit'] == self.review['sourceCommit'] and launch['packages'] == self.packages,
                'wrong candidate')
        require(launch['owner'] == self.owner and launch['webAbsent'] is True
                and launch['databaseHealthy'] is True and launch['databaseName'] == 'school_portal'
                and launch['daemon'] == identity['daemon']
                and observer.same_state(launch['volume'], identity['volume']), 'wrong owner, volume or workload')
        require(launch['Schema'] == 5, 'wrong marker schema')
        postgres = postgres_identity(launch['Postgres'], launch['postgresInspect'],
                                     identity['volume']['Name'], self.review['databaseCreator'])
        require(self.postgres is None or observer.same_state(self.postgres, postgres), 'database volume changed')
        self.postgres = postgres
        check_image(self.review, self.inspection, launch)
        for name in ('migration-entered', 'migration-completed', 'mapping-completed'):
            path = self.state / name
            if name == 'migration-entered' or after_seed:
                require(not path.is_symlink() and path.read_bytes() == self.owner.encode(), 'stale checkpoint')
            else:
                require(not path.exists(), 'migration bypassed observer')
        require(not (self.state / 'seed-read.release').exists(), 'web already released')
        if after_seed:
            release = self.state / 'worker-read.release'
            require(launch['seedAbsent'] is False and not release.is_symlink() and release.read_bytes() == b'unchanged', 'missing first barrier')
        else:
            require(launch['seedAbsent'] is True and not (self.state / 'seed-result.json').exists()
                    and not (self.state / 'worker-read.release').exists(), 'early identity seed')

    def checkpoint(self, stage, admin_password):
        """Call on migration-entered then mapping-completed. An exception must cancel the host and retain evidence."""
        require(stage in ('migration-entered', 'mapping-completed'), 'unknown stage')
        after_seed = stage == 'mapping-completed'
        require(after_seed == (self.baseline is not None), 'out of order')
        deadline = time.monotonic() + 25
        self.check_phase(after_seed)
        worker = read_json_receipt(self.state / 'worker-result.json')
        result = worker.value['result']
        identity = self.review['identity']
        ids = identity['ids']
        declaration = self.review.get('workerDeclarationSha256', self.review['adoptedDeclarationSha256'])
        require(result['Ready'] is True and result['Code'] == 'Ready'
                and type(result['UnknownWrites']) is int and result['UnknownWrites'] == 0
                and result['ProviderAssurance'] == 'ConfigurationObservedProviderUnverified'
                and is_hash(declaration) and result['ManagedDigest'] == declaration and result['RealmId'] == ids['realm']
                and result['ClientInternalId'] == ids['client'], 'unverified worker')
        state = observer.observe(self.review['keycloakPort'], self.run / 'public/server.crt', admin_password,
                                 realm_name='skoolit', client_id='skoolit-web', managed=True, seed=True)
        require(subject_identity(state) == ids and state['realm']['loginTheme'] == self.review['theme']
                and state['seed']['applicationAttribute'] == [identity['applicationSubject']]
                and state['seed']['enabled'] is True, 'changed adopted identity or theme')
        checks = []
        check = partial(stock.record_check, checks)
        fixture = stock.FixtureIdentity('skoolit', 'skoolit-web', '/signin-oidc', '/signout-callback-oidc', False)
        stock.assert_acceptance_declaration(state, identity=fixture, web_port=self.review['webPort'],
                                            scenario='skoolit-google', expectation=stock.CaseExpectation(), check=check)
        receipt = dict(owner=self.owner, stage=stage, workerSha256=worker.sha256, postgres=deepcopy(self.postgres),
                       sourceCommit=self.review['sourceCommit'], packages=deepcopy(self.packages),
                       inspectionSha256=self.inspection.sha256, launchDigest=self.review['launchDigest'],
                       adoptionPlanSha256=self.review['adoptionPlanSha256'], workerDeclarationSha256=declaration,
                       managedSha256=digest(json.dumps(state, sort_keys=True).encode()), checks=checks)
        if after_seed:
            require(self.worker == worker.sha256 and observer.same_state(self.baseline, state), 'managed drift')
            seed = read_json_receipt(self.state / 'seed-result.json')
            observer.require_seed_identity(seed.value, owner=self.owner, realm=fixture.realm,
                                           client_id=fixture.client_id, issuer=identity['issuer'])
            managed = self.baseline.copy()
            managed.pop('seed')
            stock.verify_post_seed_readback(managed, state, seed, scenario='skoolit-google', drift=False,
                                            acceptance_realm='skoolit', check=check)
            receipt['seedReceiptSha256'] = seed.sha256
        self.check_phase(after_seed)
        require(read_json_receipt(self.state / 'worker-result.json').sha256 == worker.sha256,
                'worker receipt changed during observation')
        if after_seed:
            require(read_json_receipt(self.state / 'seed-result.json').sha256 == receipt['seedReceiptSha256'],
                    'seed receipt changed during observation')
        require(time.monotonic() < deadline, 'late observation')
        release = 'seed-read.release' if after_seed else 'worker-read.release'
        publish_bytes_exclusive(self.state / release, b'unchanged')
        self.baseline = state
        self.worker = worker.sha256
        return receipt


def wait_for_record(child, path, seconds):
    """A terminated host, stale link or missed checkpoint cannot release the next workload."""
    deadline = time.monotonic() + seconds
    while not path.exists():
        require(child.poll() is None and time.monotonic() < deadline, 'host stopped or checkpoint timeout')
        time.sleep(0.05)
    require(child.poll() is None and not path.is_symlink() and path.is_file(), 'invalid host record')


@contextmanager
def observe_public_host(child, *, case, run_root, lease_root, review, transfer, candidate, archives, admin_password):
    """Attach to the dedicated IntegratedDriver child and yield for browser work after both reads.

    The caller owns its child and private inputs. This scope requests a normal stop on exit. Never
    terminate an independently discovered process or try recovery or cleanup on the caller's behalf.
    """
    def stop_child():
        if child.poll() is None:
            child.terminate()
        return child.wait(timeout=35)

    try:
        registration = case / 'registration.json'
        wait_for_record(child, registration, 240)
        inspection = read_json_receipt(case / 'inspection.json')
        plan = read_json_receipt(registration)
        owner = plan.value['owner']
        review = deepcopy(review)
        # Only a fresh database request may learn its original creator from this new registration.
        fresh = review['databaseCreator'] is None
        require(fresh == ('originalPostgres' not in review), 'missing original database stamp')
        if fresh:
            review['databaseCreator'] = owner
        check_registration(review, plan.value, inspection)
        check_packages(archives, candidate)
        inventory = LaunchInventory(run=run_root / owner, lease_root=lease_root, registration=registration,
                                    review=review, candidate=candidate, archives=archives, host_pid=child.pid)
        require(inventory.plan == plan, 'registration changed before startup')
        session = CombinedObserver(run_root, owner, review, transfer, inspection, candidate=candidate,
                                   observe_launch=inventory)
        if not fresh:
            inventory.deadline = time.monotonic() + 5
            original = review['originalPostgres']
            current = parse_single_inspect(inventory.docker('volume', 'inspect', inventory.volume + '-pg'))
            postgres_identity(original, current, inventory.volume, review['databaseCreator'])
        publish_bytes_exclusive(case / 'start.release', owner.encode('ascii'))
        for stage in ('migration-entered', 'mapping-completed'):
            wait_for_record(child, session.state / stage, 240)
            receipt = session.checkpoint(stage, admin_password)
            write(case / (stage + '.json'), receipt)
        yield session
        require(child.poll() is None, 'host ended before requested stop')
    except BaseException as failure:
        try:
            stop_child()
        except Exception:
            raise RuntimeError('Host stop uncertain after failed observation. Retain ownership.') from failure
        raise
    status = stop_child()
    result = read_json_receipt(case / 'result.json').value
    require(result['OwnerId'] == owner and type(result['ExitCode']) is int and status == result['ExitCode'] == 0
            and result['Code'] == 'Completed' and result['ActiveRetained'] is False
            and type(result['StopSeconds']) in (int, float) and 0 <= result['StopSeconds'] <= 30
            and not inventory.active.exists() and not inventory.active.is_symlink(),
            'unverified public stop')
