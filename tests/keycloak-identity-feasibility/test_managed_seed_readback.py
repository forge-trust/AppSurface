"""Keep managed-state readback value-free and comparison-sensitive."""

from functools import partial
import importlib.util
import json
from pathlib import Path
import unittest
from unittest.mock import patch


def load_fixture(filename):
    path = Path(__file__).with_name(filename)
    spec = importlib.util.spec_from_file_location(path.stem.replace('-', '_'), path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class FakeTlsContext:
    def __init__(self, protocol):
        self.protocol = protocol

    def load_verify_locations(self, *, cafile):
        self.cafile = cafile


class FakeResponse:
    status = 200

    def __init__(self, payload):
        self.body = json.dumps(payload).encode()

    def __enter__(self):
        return self

    def __exit__(self, exception_type, exception, traceback):
        return False

    def read(self, limit):
        return self.body[:limit]


class FakeAdminApi:
    def __init__(self, broker_states, *, realm_name='sample', profile_attributes=None):
        self.broker_states = iter(broker_states)
        self.realm_name = realm_name
        self.profile_attributes = profile_attributes

    def connect(self, host, port, *, context, timeout):
        return FakeConnection(self)

    def response(self, path):
        if path == '/realms/master/protocol/openid-connect/token':
            return FakeResponse({'access_token': 'fake-admin-token'})
        realm_path = f'/admin/realms/{self.realm_name}'
        if path == realm_path:
            return FakeResponse({'id': self.realm_name, 'realm': self.realm_name, 'enabled': True})
        if path.startswith(realm_path + '/clients?'):
            return FakeResponse([{
                'id': 'sample-client-id',
                'clientId': 'sample-web',
                'attributes': {},
                'redirectUris': [],
                'webOrigins': [],
            }])
        if path == realm_path + '/clients/sample-client-id/protocol-mappers/models':
            return FakeResponse([])
        if path == realm_path + '/identity-provider/instances':
            try:
                self.listed = next(self.broker_states)
                return FakeResponse([self.listed])
            except StopIteration:
                return FakeResponse([])
        if path == realm_path + '/identity-provider/instances/google':
            return FakeResponse(next(self.broker_states, self.listed))
        if self.profile_attributes is not None:
            if path == realm_path + '/users?exact=true&username=seeded-user':
                return FakeResponse([{
                    'id': 'seeded-user-id',
                    'username': 'seeded-user',
                    'enabled': True,
                    'attributes': {'skoolit_app_user_id': ['fixture-subject']},
                }])
            if path == realm_path + '/users/profile':
                return FakeResponse({'attributes': self.profile_attributes})
        raise AssertionError(f'unexpected fake Admin API path: {path}')


class FakeConnection:
    def __init__(self, api):
        self.api = api
        self.path = None

    def request(self, method, path, body=None, headers=None):
        self.path = path

    def getresponse(self):
        return self.api.response(self.path)

    def close(self):
        pass


class ManagedSeedReadbackTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.readback = load_fixture('managed-seed-readback.py')

    def observe_broker(self, config, *, provider='google'):
        api = FakeAdminApi([{'alias': 'google', 'providerId': provider, 'enabled': True, 'config': config}])
        with patch.object(self.readback.ssl, 'SSLContext', FakeTlsContext), patch.object(
            self.readback.http.client, 'HTTPSConnection', api.connect
        ):
            return self.readback.observe(8443, Path('fake-certificate.pem'), 'fake-admin-password')

    def test_only_exact_builtin_google_issuer_or_omission_qualifies(self):
        """protects=ordinal issuer observation fails_when=invalid inputs normalize or leak no_claim=live provider"""
        exact = 'https://accounts.google.com'
        cases = [({}, 'omitted'), ({'issuer': exact}, 'canonical')]
        cases.extend(({'issuer': value}, 'invalid') for value in (
            None, '', ' ', 'accounts.google.com', 'http://accounts.google.com', 'HTTPS://accounts.google.com',
            'https://Accounts.google.com', 'https://accounts.goog\u04cfe.com', exact + '/', exact + '.invalid',
            exact + '@example.invalid', exact + '?query', exact + ':443', ' ' + exact, exact + '\n',
            False, 0, [exact], {'value': exact},
        ))
        for index, (config, expected) in enumerate(cases):
            with self.subTest(case=index):
                state = self.observe_broker({**config, 'clientSecret': 'secret-must-not-appear'})
                projection = state['brokers']['google']['config']
                self.assertEqual(expected, projection['googleIssuerState'])
                self.assertNotIn('issuer', projection)
                self.assertNotIn('clientSecret', projection)
                self.assertNotIn('secret-must-not-appear', json.dumps(state))
                self.assertNotIn('accounts.', json.dumps(state))

    def test_google_alias_does_not_grant_other_providers_google_evidence(self):
        """protects=provider scope fails_when=alias qualifies a different provider no_claim=other provider policy"""
        for provider in ('oidc', 'Google'):
            with self.subTest(provider=provider):
                state = self.observe_broker({'issuer': 'https://accounts.google.com'}, provider=provider)
                config = state['brokers']['google']['config']
                self.assertNotIn('googleIssuerState', config)
                self.assertNotIn('managedEndpointOverridesSet', config)
                self.assertNotIn('accounts.google.com', json.dumps(state))

    def test_null_google_endpoints_block_both_replay_pauses(self):
        """protects=endpoint absence fails_when=JSON null passes as an omitted key no_claim=live Keycloak"""
        driver = load_fixture('run-normal-supervised.py')
        for state, issuer in (('omitted', {}), ('canonical', {'issuer': 'https://accounts.google.com'})):
            config = {'clientId': 'synthetic-proof-client', **issuer}
            clean = self.observe_broker(config)
            for phase in ('before', 'after'):
                driver.check_google_broker(clean['brokers'], partial(driver.record_check, []), phase=phase)
            for key in ('authorizationUrl', 'tokenUrl', 'userInfoUrl', 'logoutUrl'):
                brokers = self.observe_broker({**config, key: None})['brokers']
                projection = brokers['google']['config']
                with self.subTest(issuer=state, key=key):
                    self.assertEqual(state, projection['googleIssuerState'])
                    self.assertIs(projection['managedEndpointOverridesSet'][key], True)
                for phase in ('before', 'after'):
                    with self.subTest(issuer=state, key=key, phase=phase), self.assertRaisesRegex(
                        AssertionError, '^google-managed-endpoint-overrides-absent$'
                    ):
                        driver.check_google_broker(brokers, partial(driver.record_check, []), phase=phase)

    def test_restored_google_overrides_change_managed_comparison_without_exposing_values(self):
        """protects=managed overrides fails_when=seed restores an endpoint undetected no_claim=secret validity"""
        endpoints = ('authorizationUrl', 'tokenUrl', 'userInfoUrl', 'logoutUrl')
        self.assertEqual(endpoints, self.readback.MANAGED_GOOGLE_ENDPOINTS)
        override_values = {
            key: f'https://value-must-not-appear.invalid/{key}' for key in endpoints
        }
        baseline_config = {
            'appsurface.issue888.managed': 'generic-feasibility',
            'clientId': 'synthetic-google-client',
            'defaultScope': 'openid profile email',
            'syncMode': 'IMPORT',
        }
        before = self.observe_broker(baseline_config)
        after = self.observe_broker({**baseline_config, **override_values})

        before_overrides = before['brokers']['google']['config']['managedEndpointOverridesSet']
        after_overrides = after['brokers']['google']['config']['managedEndpointOverridesSet']
        self.assertEqual({key: False for key in endpoints}, before_overrides)
        self.assertEqual({key: True for key in endpoints}, after_overrides)

        expected = self.readback.expected_after(before, 'post-seed-clean')
        self.assertNotEqual(before, after)
        self.assertNotEqual(expected, after)

        serialized = json.dumps({'before': before, 'after': after})
        for value in override_values.values():
            self.assertNotIn(value, serialized)

    def test_skoolit_readback_projects_profile_cardinality_as_a_qualified_boolean(self):
        profile_attributes = (
            ('single-value-multivalued', {'multivalued': True}, True),
            ('single-value-single-valued', {'multivalued': False}, False),
            ('missing-multivalued', {}, None),
            ('non-boolean-multivalued', {'multivalued': 'false'}, None),
        )
        for label, cardinality, expected in profile_attributes:
            with self.subTest(label=label):
                profile_attribute = {
                    'name': 'skoolit_app_user_id',
                    'permissions': {'view': ['admin'], 'edit': ['admin']},
                    'responseOnlyMetadata': 'must-not-enter-the-projection',
                    **cardinality,
                }
                api = FakeAdminApi((), realm_name='skoolit', profile_attributes=[profile_attribute])
                with patch.object(self.readback.ssl, 'SSLContext', FakeTlsContext), patch.object(
                    self.readback.http.client, 'HTTPSConnection', api.connect
                ):
                    projection = self.readback.observe(
                        8443, Path('fake-certificate.pem'), 'fake-admin-password',
                        realm_name='skoolit', seed=True,
                    )

                seed = projection['seed']
                self.assertEqual(['fixture-subject'], seed['applicationAttribute'])
                self.assertIs(seed['applicationAttributeMultivalued'], expected)
                self.assertEqual({'view': ['admin'], 'edit': ['admin']}, seed['applicationAttributePermissions'])
                self.assertNotIn('responseOnlyMetadata', json.dumps(projection))
                self.assertNotIn('must-not-enter-the-projection', json.dumps(projection))


if __name__ == '__main__':
    unittest.main()
