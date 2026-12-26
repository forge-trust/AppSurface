"""Independent, read-only managed-state observation for the supervised seed fixture."""

import copy
import http.client
import json
import ssl
from urllib.parse import quote, urlencode

MANAGED_GOOGLE_ENDPOINTS = ('authorizationUrl', 'tokenUrl', 'userInfoUrl', 'logoutUrl')
OWNER = 'appsurface.issue888.managed'
OWNED = 'generic-feasibility'


def unique_fields(pairs):
    """Refuse ambiguous JSON and duplicate collection identities without printing server data."""
    result = {}
    for key, value in pairs:
        if not isinstance(key, str) or not key.strip() or key in result:
            raise ValueError('missing or duplicate observation key')
        result[key] = value
    return result


def same_state(left, right):
    """Compare JSON values without Python's implicit equality between booleans and numbers."""
    return json.dumps(left, sort_keys=True, allow_nan=False) == json.dumps(right, sort_keys=True, allow_nan=False)


def require_seed_identity(receipt, *, owner, realm, client_id, issuer):
    """Reject a stale or unrelated receipt before admitting a dependent web process."""
    if not (receipt['createdOrPreserved'] is True and receipt['code'] == 'Seeded'
            and receipt['username'] == 'seeded-user' and receipt['expectedRunId'] == owner
            and receipt['realm'] == realm and receipt['clientId'] == client_id and receipt['issuer'] == issuer
            and isinstance(receipt['expectedSubject'], str) and receipt['expectedSubject'].strip()):
        raise ValueError('seed receipt identity mismatch')


def require_managed_fields(state, realm, client_id):
    """Qualify the common settings of seeded fixtures independently of the worker receipt."""
    observed = state['realm']
    client = state['client']
    if not (observed['realm'] == realm and observed['enabled'] is True
            and observed['registrationAllowed'] is False and observed['sslRequired'] == 'external'
            and client['clientId'] == client_id and client['protocol'] == 'openid-connect'
            and client['enabled'] is True and client['standardFlowEnabled'] is True
            and client['implicitFlowEnabled'] is False and client['directAccessGrantsEnabled'] is False
            and client['serviceAccountsEnabled'] is False and type(client['publicClient']) is bool
            and (client['publicClient'] or client['clientAuthenticatorType'] == 'client-secret')
            and all(isinstance(item['id'], str) and item['id'].strip() for item in (observed, client))):
        raise ValueError('incomplete or unexpected managed realm or client')
    expected_names = {'sample': {'managed-role'}, 'appsurface-dev': set(),
                      'skoolit': {'skoolit app user id', 'skoolit identity provider alias'}}[realm]
    if {name for name, item in state['mappers'].items() if item['config'][OWNER] == OWNED} != expected_names:
        raise ValueError('wrong managed mapper inventory')
    for mapper in state['mappers'].values():
        config = mapper['config']
        if config[OWNER] == OWNED and not (
                isinstance(mapper['id'], str) and mapper['id'].strip()
                and mapper['protocol'] == 'openid-connect' and config['jsonType.label'] == 'String'
                and all(config[key] == 'true'
                        for key in ('id.token.claim', 'access.token.claim', 'userinfo.token.claim'))
                and sum(config[key] is not None
                        for key in ('claim.value', 'user.attribute', 'user.session.note')) == 1):
            raise ValueError('unexpected managed mapper settings')
    for broker in state['brokers'].values():
        config = broker['config']
        if not (isinstance(broker['internalId'], str) and broker['internalId'].strip()
                and config[OWNER] == OWNED and config['syncMode'] == 'IMPORT'
                and config['defaultScope'] == 'openid profile email'
                and all(broker[key] is False for key in ('trustEmail', 'storeToken', 'linkOnly'))):
            raise ValueError('unexpected managed broker settings')


def google_issuer_state(config):
    """Classify the built-in Google issuer without copying its value or normalizing URLs."""
    if 'issuer' not in config:
        return 'omitted'
    return 'canonical' if config['issuer'] == 'https://accounts.google.com' else 'invalid'


def observe(port, certificate, admin_password, *, realm_name='sample', client_id='sample-web', seed=False,
            legacy_users=False, managed=False):
    """Read a pinned local fixture. Legacy bootstrap and mixed proof callers may inspect unmanaged state."""
    # Use only the generated fixture leaf as trust, with hostname verification and no redirects or proxy.
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.load_verify_locations(cafile=str(certificate))
    connection = http.client.HTTPSConnection('localhost', port, context=context, timeout=3)

    def request(path, *, form=None, token=None):
        headers = {}
        if form is not None:
            headers['Content-Type'] = 'application/x-www-form-urlencoded'
        if token is not None:
            headers['Authorization'] = 'Bearer ' + token
        connection.request('POST' if form is not None else 'GET', path, form, headers)
        with connection.getresponse() as response:
            if response.status != 200:
                raise RuntimeError('fixture Admin API observation failed')
            body = response.read(1_048_577)
            if len(body) > 1_048_576:
                raise RuntimeError('fixture Admin API response exceeds observation limit')
            return json.loads(body, object_pairs_hook=unique_fields)

    try:
        token = request('/realms/master/protocol/openid-connect/token', form=urlencode({
            'grant_type': 'password', 'client_id': 'admin-cli',
            'username': 'proof-admin', 'password': admin_password,
        }))['access_token']
        root = '/admin/realms/' + quote(realm_name, safe='')

        def read(path):
            return request(root + path, token=token)

        realm = read('')
        client, = read('/clients?' + urlencode({'clientId': client_id}))
        client_path = '/clients/' + quote(client['id'], safe='')
        mappers = read(client_path + '/protocol-mappers/models')
        brokers = read('/identity-provider/instances')

        def fields(value, keys):
            return {key: value.get(key) for key in keys.split()}

        client_fields = fields(client, 'id clientId publicClient enabled protocol clientAuthenticatorType '
                                       'standardFlowEnabled implicitFlowEnabled directAccessGrantsEnabled serviceAccountsEnabled')
        client_fields.update(redirectUris=sorted(client['redirectUris']), webOrigins=sorted(client['webOrigins']),
                             logout=client['attributes'].get('post.logout.redirect.uris'))

        def project_broker(broker):
            config = broker['config']
            broker_config = fields(config, 'appsurface.issue888.managed clientId defaultScope syncMode')
            if broker['providerId'] == 'google':
                broker_config['googleIssuerState'] = google_issuer_state(config)
                broker_config['managedEndpointOverridesSet'] = {
                    key: key in config for key in MANAGED_GOOGLE_ENDPOINTS
                }
            return {
                **fields(broker, 'internalId alias providerId enabled trustEmail storeToken linkOnly'),
                'config': broker_config,
            }

        projection = {
            'realm': fields(realm, 'id realm enabled registrationAllowed sslRequired loginTheme'),
            'client': client_fields,
            'mappers': unique_fields((mapper['name'], {
                **fields(mapper, 'id name protocol protocolMapper'),
                'config': fields(mapper['config'], 'appsurface.issue888.managed claim.name claim.value jsonType.label '
                                                  'id.token.claim access.token.claim userinfo.token.claim '
                                                  'user.attribute user.session.note'),
            }) for mapper in mappers),
            'brokers': unique_fields((broker['alias'], project_broker(broker)) for broker in brokers),
        }
        google = projection['brokers'].get('google')
        if google is not None:
            direct = project_broker(read('/identity-provider/instances/google'))
            if not same_state(google, direct):
                raise ValueError('direct and listed Google broker disagree')
            if google['providerId'] == 'google':
                google['directIssuerState'] = direct['config']['googleIssuerState']
        if managed:
            require_managed_fields(projection, realm_name, client_id)
            if not legacy_users:
                for name in ('admin', 'viewer'):
                    if read('/users?' + urlencode({'exact': 'true', 'username': name})) != []:
                        raise ValueError('unexpected scaffold user')
                projection['scaffoldUsers'] = []
        if legacy_users:
            projection['legacyUsers'] = {}
            for name in ('admin', 'viewer'):
                user, = read('/users?' + urlencode({'exact': 'true', 'username': name}))
                projection['legacyUsers'][name] = fields(user, 'id username enabled')
        if seed:
            user, = read('/users?exact=true&username=seeded-user')
            projection['seed'] = fields(user, 'id username enabled')
            if realm_name == 'skoolit':
                attribute, = [attribute for attribute in read('/users/profile')['attributes']
                              if attribute['name'] == 'skoolit_app_user_id']
                projection['seed']['applicationAttribute'] = user['attributes']['skoolit_app_user_id']
                projection['seed']['applicationAttributePermissions'] = attribute['permissions']
                multivalued = attribute.get('multivalued')
                projection['seed']['applicationAttributeMultivalued'] = (
                    multivalued if isinstance(multivalued, bool) else None
                )
        return projection
    finally:
        connection.close()


def expected_after(before, scenario):
    result = copy.deepcopy(before)
    if scenario == 'drift-client':
        result['client']['redirectUris'] = ['http://127.0.0.1:19999/adversarial-callback']
    elif scenario == 'drift-mapper':
        result['mappers']['managed-role']['config']['claim.value'] = 'adversarial'
    elif scenario == 'drift-broker':
        result['brokers']['google']['enabled'] = False
    return result
