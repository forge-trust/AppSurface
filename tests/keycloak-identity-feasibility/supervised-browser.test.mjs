import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { copyFile, mkdir, mkdtemp, readFile, rm, symlink, writeFile } from 'node:fs/promises';
import http from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { rootCertificates } from 'node:tls';
import { test } from 'node:test';

const driver = new URL('./supervised-browser.mjs', import.meta.url);
const sampleAuthority = 'https://localhost:8443/realms/sample';
const tunnelWebOrigin = 'https://app-dev.getskoolit.com';
const neutralFields = {
    Authority: 'https://localhost:8443/realms/appsurface-dev',
    ClientId: 'appsurface-web',
    ClientMode: 'Public',
    CallbackPath: '/signin-appsurface-oidc',
    SignedOutCallbackPath: '/signout-callback-appsurface-oidc'
};
const skoolitFields = {
    Authority: 'https://127.0.0.1:8443/realms/skoolit',
    ClientId: 'skoolit-web',
    ClientMode: 'Confidential'
};

async function prepareDriver(t, playwrightSource, publicFields = {}) {
    const root = await mkdtemp(path.join(tmpdir(), 'supervised-browser-test-'));
    t.after(() => rm(root, { recursive: true, force: true }));
    const script = path.join(root, 'supervised-browser.mjs');
    const playwright = path.join(root, 'node_modules', 'playwright');
    const certificate = path.join(root, 'certificate.pem');
    const publicInput = path.join(root, 'public.json');
    const privateInput = path.join(root, 'private.json');
    const evidence = path.join(root, 'evidence');
    await mkdir(playwright, { recursive: true });
    await mkdir(evidence, { mode: 0o700 });
    await Promise.all([
        copyFile(driver, script),
        writeFile(path.join(playwright, 'package.json'), '{"version":"0.0.0","main":"index.cjs"}'),
        writeFile(path.join(playwright, 'index.cjs'), playwrightSource),
        writeFile(certificate, rootCertificates[0]),
        writeFile(publicInput, JSON.stringify({
            WebBaseAddress: 'http://localhost:5000/',
            Authority: sampleAuthority,
            CallbackPath: '/signin-oidc',
            SignedOutCallbackPath: '/signout-callback-oidc',
            ClientId: 'sample-web',
            ExpectedSubject: 'fixture-subject',
            CertificatePath: certificate,
            ...publicFields
        })),
        writeFile(privateInput, '{"Username":"fixture-user","UserPassword":"fixture-only"}', { mode: 0o600 })
    ]);
    return {
        args: ['--unhandled-rejections=strict', script, publicInput, privateInput, script, evidence],
        publicInput,
        receipt: path.join(evidence, 'receipt.json')
    };
}

const inputCases = [
    ['sample defaults to its authority port and confidential mode', {}, true],
    ['sample accepts lower-case authority with an implicit port', { Authority: undefined, authority: sampleAuthority }, true],
    ['sample accepts lower-case authority with an explicit port', { Authority: undefined, authority: sampleAuthority, KeycloakPort: 8443 }, true],
    ['port field is case-insensitive', { keycloakport: 8443 }, true],
    ['mismatched lower-case port is rejected', { keycloakport: 9443 }, false],
    ['string port is rejected', { KeycloakPort: '8443' }, false],
    ['duplicate port fields are rejected', { KeycloakPort: 8443, keycloakport: 8443 }, false],
    ['duplicate authority fields are rejected', { authority: sampleAuthority }, false],
    ['duplicate optional string fields are rejected', { ClientMode: 'Confidential', clientmode: 'Confidential' }, false],
    ['malformed authority is rejected during input validation', { Authority: 'invalid' }, false],
    ['neutral loopback tuple is accepted', neutralFields, true],
    ['Skoolit loopback tuple is accepted', skoolitFields, true],
    ['crossed realm and client are rejected', { ...neutralFields, ClientId: skoolitFields.ClientId }, false],
    ['neutral requires its declared client mode', { ...neutralFields, ClientMode: undefined }, false],
    ['neutral requires its declared login callback', { ...neutralFields, CallbackPath: '/signin-oidc' }, false],
    ['neutral requires its declared logout callback', { ...neutralFields, SignedOutCallbackPath: '/signout-callback-oidc' }, false],
    ['neutral tunnel tuple is accepted', {
        ...neutralFields, Authority: 'https://auth-dev.getskoolit.com/realms/appsurface-dev',
        KeycloakPort: 8443, PublicWebOrigin: tunnelWebOrigin
    }, true],
    ['Skoolit tunnel tuple is accepted with a lower-case workload port', {
        ...skoolitFields, Authority: 'https://auth-dev.getskoolit.com/realms/skoolit',
        keycloakport: 8443, PublicWebOrigin: tunnelWebOrigin
    }, true],
    ['sample cannot use the tunnel', {
        Authority: 'https://auth-dev.getskoolit.com/realms/sample',
        KeycloakPort: 8443, PublicWebOrigin: tunnelWebOrigin
    }, false],
    ['tunnel requires the paired web origin', {
        ...skoolitFields, Authority: 'https://auth-dev.getskoolit.com/realms/skoolit', KeycloakPort: 8443
    }, false],
    ['tunnel requires an explicit workload port', {
        ...skoolitFields, Authority: 'https://auth-dev.getskoolit.com/realms/skoolit', PublicWebOrigin: tunnelWebOrigin
    }, false],
    ['loopback authority cannot use the tunnel web origin', { ...skoolitFields, PublicWebOrigin: tunnelWebOrigin }, false]
];

async function assertInputValidation(fixture, accepted) {
    const child = spawn(process.execPath, fixture.args, { signal: AbortSignal.timeout(8000), stdio: 'ignore' });
    assert.deepEqual(await once(child, 'close'), [1, null]);
    const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
    assert.equal(receipt.stage, 'input-validation');
    assert.equal(receipt.errorType, accepted ? 'PlaywrightClosureUnavailable' : 'InvalidInput');
}

for (const [name, fields, accepted] of inputCases) {
    test(`input validation: ${name}`, { timeout: 15_000 }, async t => {
        // An incomplete Playwright closure stops the driver after input validation and before any socket opens.
        const fixture = await prepareDriver(t, 'module.exports = {};', fields);
        await assertInputValidation(fixture, accepted);
    });
}

for (const [name, override, linked, accepted] of [
    ['explicit edit for the staged stylesheet', {}, false, true],
    ['unknown brand', { Brand: 'other' }, false, false],
    ['harbor brand is allowlisted', { Brand: 'harbor' }, false, true],
    ['ambiguous brand', { Brand: 'orchard', brand: 'orchard' }, false, false],
    ['ambiguous harbor brand', { Brand: 'harbor', brand: 'harbor' }, false, false],
    ['missing edited marker', { EditedMarker: undefined }, false, false],
    ['matching markers', { EditedMarker: 'before-edit' }, false, false],
    ['marker with comment delimiters', { EditedMarker: 'after*/body' }, false, false],
    ['symlinked stylesheet', {}, true, false]
]) {
    test(`theme input validation: ${name}`, { timeout: 15_000 }, async t => {
        const fixture = await prepareDriver(t, 'module.exports = {};', {
            ...skoolitFields, Authority: 'https://auth-dev.getskoolit.com/realms/skoolit',
            KeycloakPort: 8443, PublicWebOrigin: tunnelWebOrigin
        });
        const theme = path.join(path.dirname(fixture.publicInput), 'theme');
        await mkdir(theme, { mode: 0o700 });
        const resources = path.join(theme, 'login', 'resources', 'css');
        await mkdir(resources, { recursive: true });
        const cssPath = path.join(resources, 'acceptance.css');
        if (linked) {
            const target = path.join(theme, 'other.css');
            await writeFile(target, '/* before-edit */\n');
            await symlink(target, cssPath);
        } else {
            await writeFile(cssPath, '/* before-edit */\n');
        }

        const config = JSON.parse(await readFile(fixture.publicInput, 'utf8'));
        config.ThemeEdit = { CssPath: cssPath, InitialMarker: 'before-edit', EditedMarker: 'after-edit', ...override };
        await writeFile(fixture.publicInput, JSON.stringify(config));
        await assertInputValidation(fixture, accepted);
        assert.equal(await readFile(cssPath, 'utf8'), '/* before-edit */\n');
    });
}

// Resolve the pending launch only after the driver gets SIGTERM. Use a fake
// child so the test can check close and signal ordering without Chromium.
const fakePlaywright = String.raw`
const { EventEmitter } = require('node:events');
const child = new EventEmitter();
child.pid = 12345;
child.exitCode = child.signalCode = null;
child.kill = signal => {
    process.stderr.write(signal + '\n');
    child.signalCode = signal;
    child.emit('exit');
};
const server = {
    process: () => child,
    async close() {
        process.stderr.write('close\n');
        if (process.env.FIXTURE_REJECT_CLOSE === '1') throw new Error('fixture failure');
        child.exitCode = 0;
        child.emit('exit');
    }
};
module.exports.chromium = {
    launchServer: () => new Promise(resolve => {
        process.once('SIGTERM', () => setImmediate(() => resolve(server)));
        process.stdout.write('launch-pending\n');
    })
};
`;

const delayedListenerPlaywright = String.raw`
const { Server } = require('node:net');
const { Server: TlsServer } = require('node:https');
const listen = Server.prototype.listen;
Server.prototype.listen = function (...args) {
    const role = this instanceof TlsServer ? 'tls' : 'proxy';
    process.stderr.write(role + ':pending\n');
    this.once('listening', () => process.stderr.write(role + ':listening\n'));
    this.once('close', () => process.stderr.write(role + ':closed\n'));
    const keepAlive = setInterval(() => {}, 1000);
    process.once('SIGTERM', () => {
        clearInterval(keepAlive);
        setTimeout(() => listen.apply(this, args), Number(process.env.FIXTURE_BIND_DELAY_MS));
    });
    setImmediate(() => process.kill(process.pid, 'SIGTERM'));
    return this;
};
module.exports.chromium = {
    launchServer() { process.stderr.write('unexpected browser launch\n'); throw new Error('fixture failure'); }
};
`;

for (const { name, role, delay, observedClosed, fields } of [
    { name: 'delayed proxy bind', role: 'proxy', delay: 40, observedClosed: true, fields: {} },
    { name: 'delayed tunnel TLS bind', role: 'tls', delay: 40, observedClosed: true, fields: {
        ...neutralFields, Authority: 'https://auth-dev.getskoolit.com/realms/appsurface-dev',
        KeycloakPort: 8443, PublicWebOrigin: tunnelWebOrigin
    } },
    { name: 'proxy bind beyond the network close window', role: 'proxy', delay: 1800, observedClosed: false, fields: {} },
]) {
    test(`aborted startup closes a ${name}`, { timeout: 12_000 }, async t => {
        const fixture = await prepareDriver(t, delayedListenerPlaywright, fields);
        const child = spawn(process.execPath, fixture.args, {
            env: { ...process.env, FIXTURE_BIND_DELAY_MS: String(delay) },
            signal: AbortSignal.timeout(9_000), stdio: ['ignore', 'ignore', 'pipe']
        });
        let events = '';
        child.stderr.setEncoding('utf8').on('data', chunk => { events += chunk; });
        assert.deepEqual(await once(child, 'close'), [1, null], events);
        const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
        assert.equal(events.trim(), `${role}:pending\n${role}:listening\n${role}:closed`);
        assert.equal(receipt.stage, 'local-restricted-proxy');
        assert.equal(receipt.errorType, 'Cancelled');
        assert.deepEqual(receipt.browserProcesses, []);
        assert.equal(receipt.resourcesClosed, observedClosed);
        assert.deepEqual(receipt.closure, { proxyClosed: observedClosed, trackedSockets: 0 });
    });
}

const forwardingPlaywright = String.raw`
const { EventEmitter } = require('node:events');
const http = require('node:http');
const https = require('node:https');
const tls = require('node:tls');
const { PassThrough, Readable } = require('node:stream');
const request = http.request;
const forwarded = [];
const socket = new EventEmitter();
socket.destroy = () => {
    process.stderr.write('upstream closed\n');
    socket.emit('close');
};

// Assign the same upstream socket to each forwarded request.
http.request = (options, callback) => {
    const outgoing = new PassThrough();
    const observation = { ...options, body: '' };
    outgoing.setTimeout = timeout => { observation.timeout = timeout; };
    outgoing.setEncoding('utf8').on('data', chunk => { observation.body += chunk; });
    outgoing.once('finish', () => {
        forwarded.push(observation);
        outgoing.emit('socket', socket);
        const reply = Readable.from(['fixture']);
        reply.statusCode = 200;
        reply.headers = {};
        callback(reply);
    });
    return outgoing;
};

function openTunnel(proxy, host) {
    return new Promise((resolve, reject) => {
        const tunnel = request({ ...proxy, method: 'CONNECT', path: host, headers: { Host: host }, agent: false });
        tunnel.once('connect', (response, connection, head) => {
            if (response.statusCode !== 200) {
                connection.destroy();
                reject(new Error('proxy tunnel failed'));
                return;
            }
            if (head.length) connection.unshift(head);
            resolve(connection);
        });
        tunnel.once('error', reject);
        tunnel.end();
    });
}

module.exports.chromium = {
    async launchServer({ proxy }) {
        const { hostname, port } = new URL(proxy.server);
        const proxyAddress = { hostname, port };
        const web = new URL(process.env.FIXTURE_WEB_ORIGIN);
        const useTunnel = web.protocol === 'https:';
        const agent = useTunnel ? new https.Agent({ keepAlive: true, maxSockets: 1 }) : false;
        let tunnelCertificate = null;
        if (useTunnel) {
            const connection = await openTunnel(proxyAddress, web.host);
            // The harness generates the TLS leaf for this local fixture at startup.
            agent.createConnection = () => {
                const peer = tls.connect({ socket: connection, servername: web.hostname, rejectUnauthorized: false });
                peer.once('secureConnect', () => {
                    const certificate = peer.getPeerCertificate();
                    tunnelCertificate = { commonName: certificate.subject.CN, subjectAltName: certificate.subjectaltname };
                });
                return peer;
            };
        }
        const send = useTunnel ? https.request : request;
        const address = useTunnel ? { hostname: web.hostname } : proxyAddress;
        try {
            for (let round = 0; round < 3; round++) {
                const originPath = '/fixture?round=' + round;
                await new Promise((resolve, reject) => {
                    const incoming = send({
                        ...address, path: useTunnel ? originPath : web.origin + originPath, method: 'POST', agent,
                        headers: { Host: web.host, 'Proxy-Authorization': 'fixture-only', 'X-Forwarded-Host': 'fixture.test' }
                    }, response => {
                        let body = '';
                        response.setEncoding('utf8').on('data', chunk => { body += chunk; });
                        response.once('error', reject);
                        response.once('end', () => {
                            if (response.statusCode === 200 && body === 'fixture') resolve();
                            else reject(new Error('proxy request failed'));
                        });
                    });
                    incoming.once('error', reject);
                    incoming.end('round ' + round);
                });
            }
        } finally {
            if (useTunnel) agent.destroy();
        }
        process.stderr.write(JSON.stringify({
            forwarded, handlers: [socket.listenerCount('error'), socket.listenerCount('close')], tunnelCertificate
        }) + '\n');
        socket.destroy();
        throw new Error('fixture stops before launching Chromium');
    }
};
`;

for (const [transport, origin, publicFields] of [
    ['HTTP', 'http://localhost:5000', {}],
    ['CONNECT', tunnelWebOrigin, {
        ...neutralFields, Authority: 'https://auth-dev.getskoolit.com/realms/appsurface-dev',
        KeycloakPort: 8443, PublicWebOrigin: tunnelWebOrigin
    }]
]) {
    test('proxy forwarding over ' + transport + ' tracks a reused upstream socket once', { timeout: 10_000 }, async t => {
        const fixture = await prepareDriver(t, forwardingPlaywright, publicFields);
        const child = spawn(process.execPath, fixture.args, {
            env: { ...process.env, FIXTURE_WEB_ORIGIN: origin },
            signal: AbortSignal.timeout(8_000), stdio: ['ignore', 'ignore', 'pipe']
        });
        let events = '';
        child.stderr.setEncoding('utf8').on('data', chunk => { events += chunk; });
        assert.deepEqual(await once(child, 'close'), [1, null], events);
        const [observation, ...closureEvents] = events.trimEnd().split('\n');
        assert.deepEqual(closureEvents, ['upstream closed'], events);
        const { forwarded, handlers, tunnelCertificate } = JSON.parse(observation);
        const expectedHostname = new URL(origin).hostname;
        assert.deepEqual(tunnelCertificate, transport === 'CONNECT'
            ? { commonName: expectedHostname, subjectAltName: 'DNS:' + expectedHostname }
            : null);
        assert.deepEqual(handlers, [1, 1]);
        assert.equal(forwarded.length, 3);
        for (const [round, { hostname, port, path, method, timeout, body, headers }] of forwarded.entries()) {
            assert.equal(hostname, '127.0.0.1');
            assert.equal(port, 5000);
            assert.equal(path, '/fixture?round=' + round);
            assert.equal(method, 'POST');
            assert.equal(timeout, 7000);
            assert.equal(body, 'round ' + round);
            assert.equal(headers['proxy-authorization'], undefined);
            assert.equal(headers['x-forwarded-host'], transport === 'CONNECT' ? undefined : 'fixture.test');
        }
        const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
        assert.equal(receipt.errorType, 'OperationFailed');
        assert.equal(receipt.localRoutes.length, transport === 'CONNECT' ? 1 : 3);
        for (const route of receipt.localRoutes) {
            assert.equal(route.origin, origin);
            assert.equal(route.transport, transport);
            assert.equal(route.workloadPort, 5000);
        }
        assert.equal(receipt.resourcesClosed, true);
        assert.deepEqual(receipt.closure, { proxyClosed: true, trackedSockets: 0 });
    });
}

for (const rejectClose of [false, true]) {
    test(`late browser launch closes once (close rejects: ${rejectClose})`, { timeout: 20_000 }, async t => {
        const fixture = await prepareDriver(t, fakePlaywright);
        const child = spawn(process.execPath, fixture.args, {
            env: { ...process.env, FIXTURE_REJECT_CLOSE: rejectClose ? '1' : '0' },
            signal: AbortSignal.timeout(15_000),
            stdio: ['ignore', 'pipe', 'pipe']
        });
        let output = '';
        let signalled = false;
        let terminationAt;
        child.stdout.setEncoding('utf8').on('data', chunk => {
            output += chunk;
            if (!signalled && output.includes('launch-pending\n')) {
                signalled = true;
                terminationAt = performance.now();
                child.kill('SIGTERM');
            }
        });
        let actions = '';
        child.stderr.setEncoding('utf8').on('data', chunk => { actions += chunk; });
        assert.deepEqual(await once(child, 'close'), [1, null]);
        const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
        assert.ok(signalled, `launch signal was not sent; stdout: ${output}; stderr: ${actions}; receipt: ${JSON.stringify(receipt)}`);
        assert.ok(performance.now() - terminationAt < 7000, 'driver exits before the leaked 9-second cleanup timeout');
        assert.equal(actions.trim(), rejectClose ? 'close\nSIGTERM' : 'close');
        assert.equal(receipt.status, 'failed');
        assert.equal(receipt.errorType, 'Cancelled');
        assert.equal(receipt.resourcesClosed, true);
        assert.deepEqual(receipt.browserProcesses, [{ role: 'untrusted-certificate-control', pid: 12345, terminal: true }]);
    });
}

test('a pending launch leaves time to escalate and close the proxy within the cleanup budget',
    { timeout: 15_000 }, async t => {
        const fixture = await prepareDriver(t, String.raw`
const { EventEmitter } = require('node:events');
const child = new EventEmitter();
child.pid = 12345;
child.exitCode = child.signalCode = null;
child.kill = signal => {
    process.stderr.write(signal + '\n');
    if (signal === 'SIGKILL') {
        child.signalCode = signal;
        child.emit('exit');
    }
};
let launches = 0;
module.exports.chromium = {
    async launchServer() {
        if (++launches === 1) {
            return {
                process: () => child,
                close: async () => { process.stderr.write('close\n'); },
                wsEndpoint: () => 'fixture-endpoint'
            };
        }
        process.stdout.write('second-launch-pending\n');
        setImmediate(() => process.kill(process.pid, 'SIGTERM'));
        return new Promise(() => {});
    },
    async connect() {
        return {
            close: async () => {},
            newContext: async () => ({
                route: async () => {},
                close: async () => {},
                newPage: async () => ({
                    goto: async () => { throw new Error('ERR_CERT_AUTHORITY_INVALID'); }
                })
            })
        };
    }
};
`);
        const child = spawn(process.execPath, fixture.args, {
            signal: AbortSignal.timeout(13_000), stdio: ['ignore', 'pipe', 'pipe']
        });
        let output = '';
        let pendingAt;
        child.stdout.setEncoding('utf8').on('data', chunk => {
            output += chunk;
            if (pendingAt === undefined && output.includes('second-launch-pending\n')) pendingAt = performance.now();
        });
        let actions = '';
        child.stderr.setEncoding('utf8').on('data', chunk => { actions += chunk; });

        assert.deepEqual(await once(child, 'close'), [1, null]);
        const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
        assert.notEqual(pendingAt, undefined, `second launch did not start: ${output}`);
        assert.ok(performance.now() - pendingAt < 9000, 'process fallback stays inside the nine-second cleanup budget');
        assert.equal(actions.trim(), 'close\nSIGTERM\nSIGKILL');
        assert.equal(receipt.errorType, 'Cancelled');
        assert.equal(receipt.resourcesClosed, false);
        assert.deepEqual(receipt.closure, { proxyClosed: true, trackedSockets: 0 });
        assert.deepEqual(receipt.browserProcesses, [{ role: 'untrusted-certificate-control', pid: 12345, terminal: true }]);
    });

test('an unavailable process handle leaves its browser server unverified and still closes it', { timeout: 15_000 }, async t => {
    const fixture = await prepareDriver(t, String.raw`
module.exports.chromium = {
    launchServer: async () => ({
        process: () => null,
        close: async () => { process.stderr.write('server closed\n'); }
    })
};
`);
    const child = spawn(process.execPath, fixture.args, {
        signal: AbortSignal.timeout(10_000), stdio: ['ignore', 'ignore', 'pipe']
    });
    let actions = '';
    child.stderr.setEncoding('utf8').on('data', chunk => { actions += chunk; });

    assert.deepEqual(await once(child, 'close'), [1, null]);
    assert.equal(actions.trim(), 'server closed');
    const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
    assert.equal(receipt.errorType, 'ResourcesUnverified');
    assert.equal(receipt.resourcesClosed, false);
    assert.deepEqual(receipt.browserProcesses, [{ role: 'untrusted-certificate-control', pid: null, terminal: false }]);
});

// Drive both login challenges and logout with a controlled request history.
const fakeLoginFlow = String.raw`
const { EventEmitter } = require('node:events');
const config = JSON.parse(require('node:fs').readFileSync(process.argv[2], 'utf8'));
const web = new URL(config.WebBaseAddress).origin;
const protocol = config.Authority + '/protocol/openid-connect';
const authorize = protocol + '/auth?' + new URLSearchParams({
    client_id: 'sample-web', redirect_uri: web + '/signin-oidc', response_type: 'code',
    code_challenge_method: 'S256', code_challenge: 'fixture-challenge'
});
const logout = protocol + '/logout?' + new URLSearchParams({
    client_id: 'sample-web', post_logout_redirect_uri: web + '/signout-callback-oidc'
});
let launchCount = 0;
module.exports.chromium = {
    async launchServer() {
        const endpoint = String(++launchCount);
        const child = { pid: 12000 + launchCount, exitCode: null, signalCode: null };
        return {
            wsEndpoint: () => endpoint,
            process: () => child,
            async close() { child.exitCode = 0; }
        };
    },
    async connect(endpoint) {
        return {
            version: () => 'fixture-chromium',
            async close() {},
            async newContext() {
                const context = new EventEmitter();
                context.route = async () => {};
                context.close = async () => {};
                if (endpoint === '1') {
                    context.newPage = async () => ({
                        async goto() { throw new Error('net::ERR_CERT_AUTHORITY_INVALID'); }
                    });
                    return context;
                }

                let currentUrl;
                let authenticated = false;
                let loginCount = 0;
                function observe(url, navigation = true) {
                    context.emit('request', { url: () => url, isNavigationRequest: () => navigation });
                }
                function navigate(url) {
                    currentUrl = url;
                    observe(url);
                }
                context.newPage = async () => ({
                    setDefaultTimeout() {},
                    setDefaultNavigationTimeout() {},
                    url: () => currentUrl,
                    async goto(url) {
                        navigate(url);
                        switch (new URL(url).pathname) {
                            case '/login':
                                if (++loginCount === 1 || process.env.FIXTURE_SECOND_AUTHORIZATION === 'navigation')
                                    navigate(authorize);
                                else {
                                    currentUrl = authorize;
                                    if (process.env.FIXTURE_SECOND_AUTHORIZATION === 'background') observe(authorize, false);
                                }
                                return;
                            case '/logout':
                                authenticated = false;
                                navigate(logout);
                                navigate(web + '/signout-callback-oidc');
                                return;
                            case '/signin-oidc':
                                return { status: () => 401 };
                            case '/state':
                                return {
                                    status: () => 200,
                                    json: async () => ({ authenticated, subject: authenticated ? 'fixture-subject' : null })
                                };
                            default:
                                throw new Error('unexpected fixture navigation');
                        }
                    },
                    async evaluate(_, { href, revision }) {
                        const edited = revision === '2' && !process.env.FIXTURE_STALE_STYLESHEET;
                        const text = edited ? '/* after-edit */' : '/* before-edit */';
                        return { ok: true, status: 200, url: href, text };
                    },
                    locator(selector) {
                        if (selector === 'link[rel=stylesheet]') return {
                            evaluateAll: async fn => fn([{ href: new URL(config.Authority).origin + '/css/acceptance.css' }])
                        };
                        if (selector === process.env.FIXTURE_LINK_SELECTOR) return {
                            evaluateAll: async fn => fn(JSON.parse(process.env.FIXTURE_LINKS))
                        };
                        return {
                            async waitFor() {},
                            async isVisible() { return true; },
                            async getAttribute() { return protocol + '/auth'; },
                            async fill() {
                                if (process.env.FIXTURE_TRACE_CREDENTIALS) process.stderr.write('credential-input\n');
                            },
                            async click() {
                                if (selector !== '#kc-login') throw new Error('unexpected fixture click');
                                if (process.env.FIXTURE_TRACE_CREDENTIALS) process.stderr.write('credential-submit\n');
                                authenticated = true;
                                navigate(web + '/signin-oidc?code=fixture-code&state=fixture-state');
                            }
                        };
                    },
                    async waitForURL(matches) {
                        if (!matches(new URL(currentUrl))) throw new Error('unexpected fixture URL');
                    }
                });
                return context;
            }
        };
    }
};
`;

// Hold the first stylesheet fetch until the positive context starts closing.
// The parent releases that close only after checking the stylesheet on disk.
const cancelledThemePlaywright = fakeLoginFlow + String.raw`
const fs = require('node:fs');
const connect = module.exports.chromium.connect;
let resolveFetch;
let fetchCount = 0;
module.exports.chromium.connect = async endpoint => {
    const browser = await connect(endpoint);
    if (endpoint !== '2') return browser;

    const newContext = browser.newContext.bind(browser);
    browser.newContext = async (...args) => {
        const context = await newContext(...args);
        const newPage = context.newPage.bind(context);
        context.newPage = async (...pageArgs) => {
            const page = await newPage(...pageArgs);
            const locator = page.locator.bind(page);
            page.locator = selector => selector === 'link[rel=stylesheet]'
                ? { evaluateAll: async () => ['https://localhost:8443/resources/fixture/css/acceptance.css'] }
                : locator(selector);
            page.evaluate = async (_, { href, revision }) => {
                const url = new URL(href);
                url.searchParams.set('issue888-revision', revision);
                const response = () => ({
                    ok: true, status: 200, url: url.href, text: fs.readFileSync(process.env.FIXTURE_THEME_CSS_PATH, 'utf8')
                });
                if (++fetchCount > 1) return response();
                return new Promise(resolve => {
                    resolveFetch = () => resolve(response());
                    process.send('theme-fetch-pending');
                });
            };
            return page;
        };
        context.close = () => new Promise(resolve => {
            process.once('message', resolve);
            resolveFetch();
            setImmediate(() => process.send('theme-fetch-resolved-during-close'));
        });
        return context;
    };
    return browser;
};
`;

async function writeThemeFixture(fixture, originalCss, brand) {
    const theme = path.join(path.dirname(fixture.publicInput), 'theme');
    const resources = path.join(theme, 'login', 'resources', 'css');
    await mkdir(theme, { mode: 0o700 });
    await mkdir(resources, { recursive: true });
    const cssPath = path.join(resources, 'acceptance.css');
    await writeFile(cssPath, originalCss);
    const config = JSON.parse(await readFile(fixture.publicInput, 'utf8'));
    config.ThemeEdit = { CssPath: cssPath, InitialMarker: 'before-edit', EditedMarker: 'after-edit', Brand: brand };
    await writeFile(fixture.publicInput, JSON.stringify(config));
    return cssPath;
}

test('theme proof rejects an initial marker after stylesheet content', { timeout: 15_000 }, async t => {
    const fixture = await prepareDriver(t, fakeLoginFlow);
    const originalCss = Buffer.from('body { color: navy; }\n/* before-edit */\n');
    const cssPath = await writeThemeFixture(fixture, originalCss);
    const child = spawn(process.execPath, fixture.args, { signal: AbortSignal.timeout(12_000), stdio: 'ignore' });

    assert.deepEqual(await once(child, 'close'), [1, null]);
    const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
    assert.equal(receipt.stage, 'live-theme-edit');
    assert.equal(receipt.errorType, 'AssertionFailed');
    assert.deepEqual(receipt.assertions.filter(entry => entry.name === 'theme-source-starts-with-first-marker'),
        [{ name: 'theme-source-starts-with-first-marker', passed: false }]);
    assert.equal(receipt.resourcesClosed, true);
    assert.deepEqual(await readFile(cssPath), originalCss);
});

test('cancellation during the initial theme fetch leaves the stylesheet untouched', { timeout: 15_000 }, async t => {
    const fixture = await prepareDriver(t, cancelledThemePlaywright);
    const originalCss = Buffer.from('/* before-edit */\nbody { color: navy; }\n');
    const cssPath = await writeThemeFixture(fixture, originalCss);

    const child = spawn(process.execPath, fixture.args, {
        env: { ...process.env, FIXTURE_THEME_CSS_PATH: cssPath },
        signal: AbortSignal.timeout(12_000), stdio: ['ignore', 'pipe', 'pipe', 'ipc']
    });
    let output = '';
    child.stdout.setEncoding('utf8').on('data', chunk => { output += chunk; });
    let errors = '';
    child.stderr.setEncoding('utf8').on('data', chunk => { errors += chunk; });
    const closed = once(child, 'close');
    const nextMessage = () => Promise.race([
        once(child, 'message'),
        closed.then(async ([code, signal]) => {
            const receipt = await readFile(fixture.receipt, 'utf8').catch(() => 'no receipt');
            throw new Error(`driver closed early: ${code}, ${signal}; ${output}; ${errors}; ${receipt}`);
        })
    ]);
    let signalled = false;
    try {
        assert.deepEqual(await nextMessage(), ['theme-fetch-pending', undefined]);
        const resolved = nextMessage();
        signalled = child.kill('SIGTERM');
        assert.ok(signalled);
        assert.deepEqual(await resolved, ['theme-fetch-resolved-during-close', undefined]);
        assert.deepEqual(await readFile(cssPath), originalCss);
    } finally {
        if (child.connected) child.send('release-context-close', () => {});
        if (!signalled) child.kill('SIGKILL');
        await closed;
    }

    assert.deepEqual(await closed, [1, null], errors);
    assert.deepEqual(await readFile(cssPath), originalCss);
    const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
    assert.equal(receipt.status, 'failed');
    assert.equal(receipt.errorType, 'Cancelled');
    assert.equal(receipt.resourcesClosed, true);
});

// Exercise the driver's actual proxy so its route evidence comes from connected upstreams.
const routedLoginFlow = fakeLoginFlow + String.raw`
const http = require('node:http');
const launchServer = module.exports.chromium.launchServer;
module.exports.chromium.launchServer = async options => {
    const proxy = new URL(options.proxy.server);
    const web = new URL(config.WebBaseAddress);
    const authority = new URL(config.Authority);
    await new Promise((resolve, reject) => {
        const request = http.get({ hostname: proxy.hostname, port: proxy.port,
            path: web.origin + '/fixture', headers: { Host: web.host }, agent: false }, response => {
            response.resume();
            response.once('error', reject);
            response.once('end', () => response.statusCode === 200 ? resolve() : reject(new Error('web proxy failed')));
        });
        request.once('error', reject);
    });
    await new Promise((resolve, reject) => {
        const request = http.request({ hostname: proxy.hostname, port: proxy.port, method: 'CONNECT',
            path: authority.host, headers: { Host: authority.host }, agent: false });
        request.once('connect', (response, socket) => {
            socket.destroy();
            if (response.statusCode === 200) resolve();
            else reject(new Error('authority proxy failed'));
        });
        request.once('error', reject);
        request.end();
    });
    return launchServer(options);
};
`;

async function startRouteTarget(t) {
    const server = http.createServer((_request, response) => response.end('fixture'));
    server.listen(0, '127.0.0.1');
    await once(server, 'listening');
    t.after(() => new Promise((resolve, reject) => server.close(error => error ? reject(error) : resolve())));
    return server.address().port;
}

for (const secondAuthorization of ['missing', 'background', 'navigation']) {
    test(`post-logout authorization evidence: ${secondAuthorization}`,
        { timeout: 15_000 }, async t => {
            const port = await startRouteTarget(t);
            const webOrigin = `http://localhost:${port}`;
            const authorityOrigin = `https://localhost:${port}`;
            const fixture = await prepareDriver(t, routedLoginFlow, {
                WebBaseAddress: webOrigin + '/', Authority: authorityOrigin + '/realms/sample'
            });
            const child = spawn(process.execPath, fixture.args, {
                env: { ...process.env, FIXTURE_SECOND_AUTHORIZATION: secondAuthorization },
                signal: AbortSignal.timeout(10_000),
                stdio: 'ignore'
            });

            const navigationObserved = secondAuthorization === 'navigation';
            const [exitCode, signal] = await once(child, 'close');
            assert.equal(signal, null);
            const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
            if (!navigationObserved) {
                assert.equal(exitCode, 1);
                assert.equal(receipt.status, 'failed');
                assert.equal(receipt.stage, 'post-logout-login-challenge');
                assert.equal(receipt.errorType, 'AssertionFailed');
            } else {
                assert.equal(exitCode, 0, JSON.stringify(receipt));
                assert.equal(receipt.status, 'passed');
                assert.equal(receipt.errorType, null);
            }
            assert.equal(receipt.resourcesClosed, true);
            assert.deepEqual(receipt.closure, { proxyClosed: true, trackedSockets: 0 });
            assert.deepEqual(receipt.browserProcesses, [
                { role: 'untrusted-certificate-control', pid: 12001, terminal: true },
                { role: 'spki-pinned-positive-flow', pid: 12002, terminal: true }
            ]);
            const expectedRoutes = [
                { origin: webOrigin, transport: 'HTTP', localAddress: '127.0.0.1', localPort: port, workloadPort: port },
                { origin: authorityOrigin, transport: 'CONNECT', localAddress: '127.0.0.1', localPort: port, workloadPort: port }
            ];
            assert.deepEqual(receipt.localRoutes, [...expectedRoutes, ...expectedRoutes]);
            assert.deepEqual(receipt.assertions.filter(item => item.name === 'all-proxy-routes-target-observed-loopback-ports')
                .map(item => item.passed), navigationObserved ? [true] : []);
            assert.ok(receipt.assertions.some(item => item.name === 'logout-clears-authenticated-state' && item.passed));
            assert.deepEqual(receipt.assertions
                .filter(item => item.name === 'authorize-client-callback-code-pkce-s256')
                .map(item => item.passed), [true, navigationObserved]);
            assert.deepEqual(receipt.assertions
                .filter(item => item.name === 'post-logout-keycloak-form-requires-login')
                .map(item => item.passed), navigationObserved ? [true] : []);
        });
}

// protects: exact rendered public links and the no-navigation rule before live CSS edits or credential entry.
// fails_when: a missing or changed link passes, the stylesheet changes on rejection, or a URL leaks into evidence.
// no_claim: this is a synthetic browser and proxy, not a real Keycloak token or provider exchange.
for (const [brand, selector, legal, support] of [
    ['orchard', '.orchard-footer a:visible', 'https://orchard.example', 'https://help.orchard.example'],
    ['harbor', '.harbor-links a:visible', 'https://legal.harbor.example', 'https://desk.harbor.example']
]) {
    for (const variation of ['approved', 'missing', 'extra', 'changed-label', 'changed', 'stale-css']) {
        test(`${brand} rendered links: ${variation}`, { timeout: 15_000 }, async t => {
            const port = await startRouteTarget(t);
            const fixture = await prepareDriver(t, routedLoginFlow, {
                WebBaseAddress: `http://localhost:${port}/`, Authority: `https://localhost:${port}/realms/sample`
            });
            const originalCss = '/* before-edit */\n';
            const cssPath = await writeThemeFixture(fixture, originalCss, brand);
            const links = [
                { textContent: 'Privacy', href: legal + '/privacy/' },
                { textContent: 'Terms', href: legal + '/terms/' },
                { textContent: 'Support', href: support + '/support/' }
            ];
            if (variation === 'missing') links.pop();
            if (variation === 'extra') links.push({ textContent: 'Contact', href: support + '/contact/' });
            if (variation === 'changed-label') links[0].textContent = 'Legal';
            if (variation === 'changed') links[1].href += '?sensitive';
            const child = spawn(process.execPath, fixture.args, {
                env: {
                    ...process.env, FIXTURE_SECOND_AUTHORIZATION: 'navigation', FIXTURE_LINKS: JSON.stringify(links),
                    FIXTURE_TRACE_CREDENTIALS: 'true', FIXTURE_LINK_SELECTOR: selector,
                    FIXTURE_STALE_STYLESHEET: variation === 'stale-css' ? 'true' : ''
                },
                signal: AbortSignal.timeout(10_000), stdio: ['ignore', 'ignore', 'pipe']
            });
            let trace = '';
            child.stderr.setEncoding('utf8').on('data', chunk => { trace += chunk; });
            const [code, signal] = await once(child, 'close');
            const text = await readFile(fixture.receipt, 'utf8');
            const approved = variation === 'approved';
            assert.equal(signal, null);
            assert.equal(code, approved ? 0 : 1, text);
            assert.equal(trace.includes('credential-input'), approved);
            assert.equal(trace.includes('credential-submit'), approved);
            assert.ok(!text.includes('sensitive'));
            assert.ok(!text.includes(legal) && !text.includes(support));
            const receipt = JSON.parse(text);
            assert.equal(receipt.stage, approved ? 'post-logout-login-challenge' : 'live-theme-edit');
            assert.equal(receipt.safeNavigation.some(item => item.origin === legal || item.origin === support), false);
            const linksValid = approved || variation === 'stale-css';
            assert.deepEqual(receipt.assertions.filter(entry => entry.name === brand + '-rendered-public-links')
                .map(entry => entry.passed), [linksValid]);
            assert.deepEqual(receipt.assertions.filter(entry => entry.name === 'theme-edited-stylesheet-served-live-without-restart')
                .map(entry => entry.passed), linksValid ? [approved] : []);
            assert.equal(await readFile(cssPath, 'utf8'), linksValid ? '/* after-edit */\n' : originalCss);
            assert.equal(receipt.resourcesClosed, true);
        });
    }
}
