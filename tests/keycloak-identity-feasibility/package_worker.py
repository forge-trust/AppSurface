"""Pinned loopback fixture for the installed worker's public-client reconciliation path.

protects=the actual executable, challenge check, receipt and safe failure contract
fails_when=managed readback is skipped, a rejected challenge passes, or resolution escapes the package
no_claim=Keycloak compatibility, a confidential token exchange, or the supported Docker profile
"""

from __future__ import annotations

from http.server import BaseHTTPRequestHandler, HTTPServer
import json
from pathlib import Path
import secrets
import ssl
import subprocess
import threading
from urllib.parse import parse_qs, urlsplit

from worker_payload import PURE_LIBRARY, WORKER_DLL, WORKER_OUTPUT_DIRECTORY


REALM = '/realms/appsurface-dev'
ADMIN = '/admin' + REALM
CLIENT = ADMIN + '/clients?clientId=appsurface-web'
MAPPERS = ADMIN + '/clients/fixture-client/protocol-mappers/models'
BROKERS = ADMIN + '/identity-provider/instances'
METADATA = REALM + '/.well-known/openid-configuration'
CHALLENGE = REALM + '/protocol/openid-connect/auth'
CALLBACK = 'http://localhost:5059/signin-appsurface-oidc'
LOGOUT = 'http://localhost:5059/signout-callback-appsurface-oidc'


class SmokeFailure(ValueError):
    """A fixed diagnostic safe for the public receipt. Never include input values or nested error text."""


class LoopbackServer(HTTPServer):
    """Bound idle connections, including handshakes, so server shutdown can complete on a failed launch."""

    def get_request(self):
        connection, address = super().get_request()
        connection.settimeout(5)
        return connection, address


class Endpoint(BaseHTTPRequestHandler):
    """Serve only the synthetic, already converged realm. Never log headers, request bodies or query strings."""

    def log_message(self, *args):
        pass

    def reply(self, status, value):
        data = json.dumps(value).encode()
        self.send_response(status)
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_POST(self):
        if self.path != '/realms/master/protocol/openid-connect/token':
            return self.reply(403, {})
        body = self.rfile.read(int(self.headers['Content-Length'])).decode()
        if parse_qs(body, keep_blank_values=True) != {
                'grant_type': ['password'], 'client_id': ['admin-cli'],
                'username': ['fixture'], 'password': [self.server.form_marker]}:
            return self.reply(401, {})
        return self.reply(200, {'access_token': self.server.token})

    def do_GET(self):
        if self.path.startswith('/admin/') and self.headers.get('Authorization') != 'Bearer ' + self.server.token:
            return self.reply(401, {})
        request = urlsplit(self.path)
        if request.path == CHALLENGE:
            query = parse_qs(request.query)
            if (query.get('client_id') != ['appsurface-web'] or query.get('redirect_uri') != [CALLBACK]
                    or query.get('response_type') != ['code'] or query.get('code_challenge_method') != ['S256']
                    or not query.get('code_challenge')):
                return self.reply(400, {})
            self.server.observed.append(CHALLENGE)
            return self.reply(200, 'kc-form-login' if self.server.accept else 'invalid_client')
        if self.path not in self.server.responses:
            return self.reply(404, {})
        self.server.observed.append(self.path)
        return self.reply(200, self.server.responses[self.path])


def responses(origin: str) -> dict:
    """Independent expected state for the public, loopback-only default declaration."""
    return {
        ADMIN: dict(id='fixture-realm', realm='appsurface-dev', enabled=True,
                    registrationAllowed=False, sslRequired='external'),
        CLIENT: [dict(id='fixture-client', clientId='appsurface-web', enabled=True, publicClient=True,
                      protocol='openid-connect', standardFlowEnabled=True, implicitFlowEnabled=False,
                      directAccessGrantsEnabled=False, serviceAccountsEnabled=False, redirectUris=[CALLBACK],
                      webOrigins=['http://localhost:5059'], attributes={'post.logout.redirect.uris': LOGOUT})],
        MAPPERS: [], BROKERS: [], METADATA: {'issuer': origin + REALM},
    }


def verify_worker(result, raw: bytes, worker: Path, dotnet: Path, server) -> dict:
    """Check both process channels and actual assembly origins before reducing the receipt."""
    code, stage, status = ('Ready', 'ready', 0) if server.accept else ('ChallengeRejected', 'metadata-challenge', 20)
    if (result.returncode != status or result.stdout
            or result.stderr != f'AppSurface Keycloak reconciliation: {code}/{stage}.\n'.encode()
            or any(value.encode() in raw for value in (server.form_marker, server.token))):
        raise SmokeFailure('unexpected worker channels')
    envelope = json.loads(raw)
    outcome = envelope['result']
    if (outcome['Ready'] is not server.accept or outcome['Code'] != code or outcome['Stage'] != stage
            or any(type(outcome[key]) is not int or outcome[key] != 0 for key in ('Writes', 'Retries'))
            or server.observed != [ADMIN, CLIENT, MAPPERS, BROKERS] * 2 + [METADATA, CHALLENGE]):
        raise SmokeFailure('unexpected worker observations')
    for field in ('pureReferences', 'workerReferences'):
        names = envelope[field]
        if not isinstance(names, list) or not names or any(not n.strip() or 'aspire.hosting' in n.lower() for n in names):
            raise SmokeFailure('invalid worker reference inventory')
    loaded = set()
    for item in envelope['assemblies']:
        path = Path(item['location']).resolve(strict=True)
        if path.is_relative_to(worker):
            loaded.add(path.name)
        elif not path.is_relative_to(dotnet.parent / 'shared'):
            raise SmokeFailure('unexpected worker assembly location')
    if not {WORKER_DLL, PURE_LIBRARY} <= loaded:
        raise SmokeFailure('packaged worker and pure library must both be loaded')
    return dict(code=code, stage=stage, exit=status, loaded=sorted(loaded))


def exercise_worker(dotnet: Path, host: Path, cwd: Path, env: dict[str, str]) -> list[dict]:
    """Run consumer and installed worker without build inputs, inherited credentials or real services."""
    worker = host / WORKER_OUTPUT_DIRECTORY
    cert = cwd / 'cert.pem'
    key = cwd / 'key.pem'
    subprocess.run(['/usr/bin/openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                    '-subj', '/CN=localhost', '-addext', 'subjectAltName=DNS:localhost', '-keyout', key, '-out', cert],
                   env=env, cwd=cwd, capture_output=True, check=True, timeout=15, stdin=subprocess.DEVNULL)
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.minimum_version = ssl.TLSVersion.TLSv1_2
    tls.load_cert_chain(cert, key)
    with LoopbackServer(('127.0.0.1', 0), Endpoint) as server:
        server.socket = tls.wrap_socket(server.socket, server_side=True, do_handshake_on_connect=False)
        origin = f'https://localhost:{server.server_port}'
        server.responses = responses(origin)
        # The worker requires a nonempty field in a regular file. Exercise form encoding
        # with a public marker derived solely from the listener, never a credential.
        server.form_marker = f'loopback-{server.server_port}'
        server.token = secrets.token_hex(24)
        declaration = subprocess.run([dotnet, host / (host.name + '.dll')], cwd=cwd, capture_output=True,
                                     env=dict(env, FIXTURE_PORT=str(server.server_port)), timeout=30,
                                     stdin=subprocess.DEVNULL, check=True)
        if declaration.stderr or json.loads(declaration.stdout)['Authority'] != origin + REALM:
            raise SmokeFailure('unexpected sample projection')
        desired = cwd / 'desired.json'
        desired.write_bytes(declaration.stdout)
        bindings = cwd / 'bindings.json'
        bindings.write_text(json.dumps(dict(BaseAddress=origin, AdminUsername='fixture',
                                            AdminPassword=server.form_marker)))
        bindings.chmod(0o400)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        try:
            cases = []
            for server.accept in (True, False):
                server.observed = []
                receipt = cwd / f'worker-{len(cases)}.json'
                result = subprocess.run([dotnet, worker / WORKER_DLL, '--appsurface-keycloak-reconcile',
                                         desired, bindings, receipt], cwd=cwd, capture_output=True,
                                        env=dict(env, APPSURFACE_KEYCLOAK_CA_CERTIFICATE_FILE=str(cert)),
                                        timeout=125, stdin=subprocess.DEVNULL)
                cases.append(verify_worker(result, receipt.read_bytes(), worker, dotnet, server))
            return cases
        finally:
            server.shutdown()
            thread.join()
