#!/usr/bin/env node
// Supervised real-Chromium OIDC proof. Credentials and protocol secrets are never retained.
import fs from 'node:fs';
import path from 'node:path';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import { execFileSync } from 'node:child_process';
import { createHash, X509Certificate } from 'node:crypto';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';

process.umask(0o077);

const startedAt = performance.now();
const args = process.argv.slice(2);
const assertions = [];
const safeNavigation = [];
// Own network resources before starting any listener or connection, including on partial startup.
const network = {
    proxy: null,
    appTls: null,
    proxyPort: null,
    proxyClosed: false,
    listeners: [],
    sockets: new Set(),
    routes: []
};
const contexts = [];
const servers = [];
const pendingLaunches = new Set();
const clients = [];
const abort = new AbortController();
const FLOW_BUDGET_MS = 48_000;
const CLOSE_BUDGET_MS = 9_000;
const TERM_EXIT_WAIT_MS = 700;
const KILL_EXIT_WAIT_MS = 900;
const PROXY_CLOSE_WAIT_MS = 1400;
const TUNNEL_AUTHORITY_HOST = 'auth-dev.getskoolit.com';
const TUNNEL_WEB_ORIGIN = 'https://app-dev.getskoolit.com';
const fixtures = [
    {
        name: 'sample',
        realm: 'sample',
        clientId: 'sample-web',
        clientMode: 'Confidential',
        allowImplicitClientMode: true,
        callbackPath: '/signin-oidc',
        signedOutCallbackPath: '/signout-callback-oidc',
        allowTunnel: false
    },
    {
        name: 'appsurface',
        realm: 'appsurface-dev',
        clientId: 'appsurface-web',
        clientMode: 'Public',
        callbackPath: '/signin-appsurface-oidc',
        signedOutCallbackPath: '/signout-callback-appsurface-oidc',
        allowTunnel: true
    },
    {
        name: 'skoolit',
        realm: 'skoolit',
        clientId: 'skoolit-web',
        clientMode: 'Confidential',
        callbackPath: '/signin-oidc',
        signedOutCallbackPath: '/signout-callback-oidc',
        allowTunnel: true
    }
];
let stage = 'input-validation';
let errorType = null;
let resourcesClosed = false;
let cleanupStarted = false;
let deniedRequests = 0;
let pageErrors = 0;
let consoleErrors = 0;
const safeConsoleErrors = [];
let expectedCallbackRejection = false;
let browserVersion = null;
let playwrightVersion = null;
let loginVerifiedSeconds = null;
let privateInput = null;
let username = null;
let userPassword = null;
let settings = null;
let chromium = null;
let flowTimedOut = false;
let signalCancelled = false;

class HarnessFailure extends Error {
    constructor(code) { super(code); this.code = code; }
}

function fail(code = 'OperationFailed') { throw new HarnessFailure(code); }

function check(name, value) {
    const passed = Boolean(value);
    assertions.push({ name, passed });
    if (!passed) fail('AssertionFailed');
}

function object(value) {
    return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function getCaseInsensitive(source, key) {
    if (!object(source)) fail('InvalidInput');
    const normalized = key.toLowerCase();
    const matches = Object.keys(source).filter(name => name.toLowerCase() === normalized);
    if (matches.length > 1) fail('InvalidInput');
    return matches.length === 1 ? source[matches[0]] : undefined;
}

function requiredString(source, key) {
    const value = getCaseInsensitive(source, key);
    if (typeof value !== 'string' || value.length === 0) fail('InvalidInput');
    return value;
}

function optionalString(source, key) {
    const value = getCaseInsensitive(source, key) ?? null;
    if (value !== null && typeof value !== 'string') fail('InvalidInput');
    return value;
}

function requiredLocalUrl(value, protocol) {
    let url;
    try { url = new URL(value); } catch { fail('InvalidInput'); }
    if (url.protocol !== protocol || url.hostname !== 'localhost' || url.username || url.password
        || url.search || url.hash || !url.port || url.pathname !== '/') fail('InvalidInput');
    const port = Number(url.port);
    if (!Number.isInteger(port) || port < 1 || port > 65535) fail('InvalidInput');
    return { url, origin: url.origin, host: url.host, port };
}

function requiredAuthority(value, configuredPort) {
    let url;
    try { url = new URL(value); } catch { fail('InvalidInput'); }
    const loopback = url.hostname === 'localhost' || url.hostname === '127.0.0.1';
    if (url.protocol !== 'https:' || (!loopback && url.hostname !== TUNNEL_AUTHORITY_HOST)
        || url.username || url.password || url.search || url.hash
        || !/^\/realms\/[^/]+$/.test(url.pathname)) fail('InvalidInput');
    const authorityPort = Number(url.port);
    const port = configuredPort ?? authorityPort;
    if (!Number.isInteger(port) || port < 1 || port > 65535
        || (loopback ? authorityPort !== port : url.port !== '')) fail('InvalidInput');
    return { url, origin: url.origin, host: url.host, port };
}

function requiredPath(value) {
    if (typeof value !== 'string' || !value.startsWith('/') || value.startsWith('//')) fail('InvalidInput');
    let url;
    try { url = new URL(value, 'http://localhost'); } catch { fail('InvalidInput'); }
    if (url.origin !== 'http://localhost' || url.pathname !== value || url.search || url.hash) fail('InvalidInput');
    return value;
}

function validateThemeCssPath(value) {
    if (!path.isAbsolute(value) || path.resolve(value) !== value
        || path.relative(path.resolve(path.dirname(value), '../../..'), value) !== path.join('login', 'resources', 'css', 'acceptance.css'))
        fail('InvalidInput');

    const themeRoot = path.resolve(path.dirname(value), '../../..');
    const rootStats = fs.lstatSync(themeRoot);
    const fileStats = fs.lstatSync(value);
    if (rootStats.isSymbolicLink() || !rootStats.isDirectory() || (rootStats.mode & 0o077) !== 0
        || fileStats.isSymbolicLink() || !fileStats.isFile()) fail('InvalidInput');
    let current = themeRoot;
    for (const part of ['login', 'resources', 'css']) {
        current = path.join(current, part);
        const stats = fs.lstatSync(current);
        if (stats.isSymbolicLink() || !stats.isDirectory()) fail('InvalidInput');
    }
    fs.accessSync(value, fs.constants.R_OK | fs.constants.W_OK);
    return value;
}

// Only these synthetic selectors and destinations are eligible for rendered-link checks.
const brandedThemes = new Map([
    ['orchard', {
        selector: '.orchard-footer a:visible',
        legal: 'https://orchard.example',
        support: 'https://help.orchard.example'
    }],
    ['harbor', {
        selector: '.harbor-links a:visible',
        legal: 'https://legal.harbor.example',
        support: 'https://desk.harbor.example'
    }]
]);

function readThemeEdit(publicConfig) {
    if (getCaseInsensitive(publicConfig, 'ThemeCssPath') !== undefined) fail('InvalidInput');
    const declaration = getCaseInsensitive(publicConfig, 'ThemeEdit');
    if (declaration === undefined) return null;

    const brand = getCaseInsensitive(declaration, 'Brand');
    if (brand !== undefined && !brandedThemes.has(brand)) fail('InvalidInput');
    const initialMarker = requiredString(declaration, 'InitialMarker');
    const editedMarker = requiredString(declaration, 'EditedMarker');
    const marker = /^[a-z0-9-]{1,64}$/u;
    if (initialMarker === editedMarker || !marker.test(initialMarker) || !marker.test(editedMarker)) fail('InvalidInput');

    const cssPath = validateThemeCssPath(requiredString(declaration, 'CssPath'));
    return {
        brand,
        cssPath,
        servedSuffix: path.posix.join('/css', path.basename(cssPath)),
        initialComment: `/* ${initialMarker} */`,
        editedComment: `/* ${editedMarker} */`
    };
}

function loadPlaywrightClosure() {
    const require = createRequire(import.meta.url);
    const scriptDirectory = path.dirname(fileURLToPath(import.meta.url));
    const modulesDirectory = path.join(scriptDirectory, 'node_modules') + path.sep;
    const entry = fs.realpathSync(require.resolve('playwright'));
    if (!entry.startsWith(modulesDirectory)) fail('PlaywrightClosureUnavailable');
    const packagePath = require.resolve('playwright/package.json');
    const packageInfo = JSON.parse(fs.readFileSync(packagePath, 'utf8'));
    const module = require('playwright');
    if (!module.chromium || typeof packageInfo.version !== 'string') fail('PlaywrightClosureUnavailable');
    playwrightVersion = packageInfo.version;
    return module.chromium;
}

function track(socket) {
    if (network.sockets.has(socket)) return socket;
    network.sockets.add(socket);
    socket.on('error', () => socket.destroy());
    socket.once('close', () => network.sockets.delete(socket));
    return socket;
}

function ownLocalListener(server) {
    const listener = { server, started: null };
    network.listeners.push(listener);
    return listener;
}

async function listenLocal(listener) {
    abort.signal.throwIfAborted();
    const { server } = listener;
    listener.started = new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', resolve);
    });
    await listener.started;
    abort.signal.throwIfAborted();
    return server.address().port;
}

async function closeLocalListener({ server, started }) {
    // Keep closure queued even if a pending bind outlasts the cleanup deadline.
    if (!started) return;
    try { await started; } catch { return; }
    await new Promise((resolve, reject) => {
        server.close(error => error ? reject(error) : resolve());
        try { server.closeAllConnections?.(); } catch { /* already closing */ }
    });
}

function closeTrackedServer(entry) {
    if (!entry.closePromise) {
        entry.closePromise = Promise.resolve().then(() => entry.server.close());
        // A late launch can start closing before cleanup awaits the original, possibly rejected promise.
        entry.closePromise.catch(() => {});
    }
    return entry.closePromise;
}

function withinBudget(operation, deadline) {
    const settledOperation = Promise.resolve(operation).then(() => true, () => false);
    const remaining = deadline - performance.now();
    if (remaining <= 0) return Promise.resolve(false);
    let timer;
    const timeout = new Promise(resolve => {
        timer = setTimeout(() => resolve(false), remaining);
    });
    return Promise.race([settledOperation, timeout]).finally(() => clearTimeout(timer));
}

function withAbort(operation) {
    const pending = Promise.resolve(operation);
    pending.catch(() => {});
    if (abort.signal.aborted) return Promise.reject(new HarnessFailure(signalCancelled ? 'Cancelled' : 'FlowDeadline'));
    return new Promise((resolve, reject) => {
        const cancelled = () => reject(new HarnessFailure(signalCancelled ? 'Cancelled' : 'FlowDeadline'));
        abort.signal.addEventListener('abort', cancelled, { once: true });
        pending.then(resolve, reject).finally(() => abort.signal.removeEventListener('abort', cancelled));
    });
}

function readInputs() {
    if (args.length !== 4) fail('InvalidArguments');
    const [publicPath, privatePath, enginePath, evidencePath] = args;
    const publicText = fs.readFileSync(publicPath, 'utf8');
    const publicConfig = JSON.parse(publicText);
    const privateText = fs.readFileSync(privatePath, 'utf8');
    privateInput = JSON.parse(privateText);

    const privateKeys = Object.keys(privateInput ?? {});
    if (privateKeys.length !== 2) fail('InvalidInput');
    username = requiredString(privateInput, 'Username');
    userPassword = requiredString(privateInput, 'UserPassword');
    privateInput = null;

    let web = requiredLocalUrl(requiredString(publicConfig, 'WebBaseAddress'), 'http:');
    const authority = requiredAuthority(requiredString(publicConfig, 'Authority'), getCaseInsensitive(publicConfig, 'KeycloakPort'));
    const publicWeb = optionalString(publicConfig, 'PublicWebOrigin');
    const themeEdit = readThemeEdit(publicConfig);

    const clientId = requiredString(publicConfig, 'ClientId');
    const realm = authority.url.pathname.slice('/realms/'.length);
    const fixture = fixtures.find(candidate => candidate.realm === realm && candidate.clientId === clientId);
    if (!fixture) fail('InvalidInput');

    if (authority.url.hostname === TUNNEL_AUTHORITY_HOST) {
        if (!fixture.allowTunnel || publicWeb !== TUNNEL_WEB_ORIGIN) fail('InvalidInput');
        const url = new URL(publicWeb);
        web = { url, origin: url.origin, host: url.host, port: web.port };
    } else if (publicWeb !== null) {
        fail('InvalidInput');
    }

    const callbackPath = requiredPath(requiredString(publicConfig, 'CallbackPath'));
    const signedOutCallbackPath = requiredPath(requiredString(publicConfig, 'SignedOutCallbackPath'));
    const configuredClientMode = optionalString(publicConfig, 'ClientMode');
    const clientMode = configuredClientMode ?? (fixture.allowImplicitClientMode ? fixture.clientMode : null);
    if (clientMode !== fixture.clientMode || callbackPath !== fixture.callbackPath
        || signedOutCallbackPath !== fixture.signedOutCallbackPath) fail('InvalidInput');
    const expectedSubject = requiredString(publicConfig, 'ExpectedSubject');
    const certificatePath = requiredString(publicConfig, 'CertificatePath');
    const resolvedEnginePath = path.resolve(enginePath);
    if (!fs.statSync(resolvedEnginePath).isFile()) fail('InvalidInput');
    const certificate = new X509Certificate(fs.readFileSync(certificatePath));
    const spki = createHash('sha256')
        .update(certificate.publicKey.export({ type: 'spki', format: 'der' }))
        .digest('base64');

    const authorityPath = authority.url.pathname.replace(/\/$/, '');
    settings = {
        web,
        authority,
        callbackPath,
        signedOutCallbackPath,
        callbackUrl: web.origin + callbackPath,
        signedOutCallbackUrl: web.origin + signedOutCallbackPath,
        fixture: fixture.name,
        clientMode,
        clientId,
        expectedSubject,
        authPath: authorityPath + '/protocol/openid-connect/auth',
        logoutPath: authorityPath + '/protocol/openid-connect/logout',
        enginePath: resolvedEnginePath,
        spki: [spki],
        themeEdit,
        evidencePath: path.resolve(evidencePath)
    };
    fs.mkdirSync(settings.evidencePath, { recursive: true, mode: 0o700 });
    const evidenceStats = fs.lstatSync(settings.evidencePath);
    if (evidenceStats.isSymbolicLink() || !evidenceStats.isDirectory() || (evidenceStats.mode & 0o077) !== 0
        || fs.existsSync(path.join(settings.evidencePath, 'receipt.json'))) fail('EvidenceUnavailable');
    chromium = loadPlaywrightClosure();
}

function forwardWebRequest(request, response, { path, headers }, onResponse) {
    const outgoing = http.request({ hostname: '127.0.0.1', port: settings.web.port,
        path, method: request.method, headers }, reply => {
        onResponse?.();
        response.writeHead(reply.statusCode, reply.headers);
        reply.pipe(response);
    });
    outgoing.setTimeout(7000, () => outgoing.destroy());
    outgoing.on('socket', track);
    outgoing.on('error', () => response.destroy());
    request.pipe(outgoing);
}

async function makeProxy() {
    const targets = new Map([[settings.authority.origin, {
        connectPort: settings.authority.port, workloadPort: settings.authority.port
    }]]);
    if (settings.web.url.protocol === 'https:') {
        const hostname = settings.web.url.hostname;
        const directory = fs.mkdtempSync(path.join(settings.evidencePath, '.app-tls-'));
        const keyPath = path.join(directory, 'key.pem');
        const certPath = path.join(directory, 'cert.pem');
        let key, cert;
        try {
            execFileSync('/usr/bin/openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes',
                '-subj', '/CN=' + hostname, '-addext', 'subjectAltName=DNS:' + hostname,
                '-days', '1', '-keyout', keyPath, '-out', certPath], { stdio: 'pipe', timeout: 10000 });
            key = fs.readFileSync(keyPath);
            cert = fs.readFileSync(certPath);
        } finally {
            if (fs.existsSync(keyPath)) fs.unlinkSync(keyPath);
            if (fs.existsSync(certPath)) fs.unlinkSync(certPath);
            fs.rmdirSync(directory);
        }
        settings.spki.push(createHash('sha256').update(
            new X509Certificate(cert).publicKey.export({ type: 'spki', format: 'der' })).digest('base64'));
        network.appTls = ownLocalListener(https.createServer({ key, cert }, (request, response) => {
            // This fixture accepts only origin-form requests for the exact TLS application host.
            if (request.headers.host !== settings.web.host || !request.url?.startsWith('/')
                || request.url.startsWith('//') || !['GET', 'HEAD', 'POST'].includes(request.method)) {
                deniedRequests++;
                response.writeHead(403).end();
                return;
            }
            const headers = { ...request.headers };
            for (const name of Object.keys(headers)) {
                if (name.startsWith('proxy-') || name === 'forwarded' || name.startsWith('x-forwarded-')) delete headers[name];
            }
            forwardWebRequest(request, response, { path: request.url, headers });
        }));
        network.appTls.server.on('connection', track);
        const port = await listenLocal(network.appTls);
        targets.set(settings.web.origin, { connectPort: port, workloadPort: settings.web.port });
    }
    const allowedOrigins = new Set([settings.web.origin, settings.authority.origin]);
    network.proxy = ownLocalListener(http.createServer((request, response) => {
        try {
            const url = new URL(request.url);
            if (url.origin !== settings.web.origin || url.protocol !== 'http:' || url.host !== settings.web.host
                || request.headers.host !== settings.web.host || url.username || url.password
                || !['GET', 'HEAD', 'POST'].includes(request.method)) throw new Error();
            const headers = { ...request.headers };
            delete headers['proxy-authorization'];
            delete headers['proxy-connection'];
            forwardWebRequest(request, response, { path: url.pathname + url.search, headers }, () => {
                network.routes.push({ origin: url.origin, transport: 'HTTP', localAddress: '127.0.0.1',
                    localPort: settings.web.port, workloadPort: settings.web.port });
            });
        } catch {
            deniedRequests++;
            response.writeHead(403);
            response.end('Blocked');
        }
    }));
    network.proxy.server.on('connection', track);
    network.proxy.server.on('clientError', (_error, socket) => socket.destroy());
    network.proxy.server.on('error', () => { deniedRequests++; });
    network.proxy.server.on('connect', (request, client, head) => {
        try {
            const url = new URL('https://' + request.url);
            const target = targets.get(url.origin);
            if (!target
                || url.username || url.password || url.pathname !== '/' || url.search || url.hash) throw new Error();
            const upstream = track(net.connect({ host: '127.0.0.1', port: target.connectPort }));
            upstream.once('connect', () => {
                network.routes.push({ origin: url.origin, transport: 'CONNECT', localAddress: '127.0.0.1',
                    localPort: target.connectPort, workloadPort: target.workloadPort });
                client.write('HTTP/1.1 200 Connection Established\r\n\r\n');
                if (head.length) upstream.write(head);
                upstream.pipe(client);
                client.pipe(upstream);
            });
            upstream.on('error', () => client.destroy());
            client.on('error', () => upstream.destroy());
            client.once('close', () => upstream.destroy());
        } catch {
            deniedRequests++;
            client.end('HTTP/1.1 403 Forbidden\r\n\r\n');
        }
    });
    network.proxyPort = await listenLocal(network.proxy);
    return allowedOrigins;
}

async function launch(role, certificateException) {
    const flags = [
        '--proxy-bypass-list=<-loopback>',
        '--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1, EXCLUDE localhost'
    ];
    if (certificateException) flags.push('--ignore-certificate-errors-spki-list=' + settings.spki.join(','));
    const launching = chromium.launchServer({
        executablePath: settings.enginePath,
        headless: true,
        timeout: 8000,
        proxy: { server: 'http://127.0.0.1:' + network.proxyPort },
        args: flags
    });
    let trackedLaunch;
    trackedLaunch = launching.then(server => {
        const entry = { role, server, child: null, pid: null, terminal: false, closePromise: null };
        servers.push(entry);
        try {
            entry.child = server.process();
            if (!entry.child) fail('ResourcesUnverified');
            entry.pid = entry.child.pid ?? null;
        } finally {
            if (cleanupStarted) void closeTrackedServer(entry);
        }
        return entry;
    }).finally(() => pendingLaunches.delete(trackedLaunch));
    pendingLaunches.add(trackedLaunch);
    const entry = await trackedLaunch;
    if (abort.signal.aborted) {
        await closeTrackedServer(entry);
        throw new HarnessFailure('Cancelled');
    }
    const browser = await chromium.connect(entry.server.wsEndpoint(), { timeout: 8000 });
    clients.push(browser);
    return browser;
}

async function makeContext(browser, allowedOrigins, observe = false) {
    const context = await browser.newContext({
        ignoreHTTPSErrors: false,
        serviceWorkers: 'block',
        viewport: { width: 1024, height: 768 }
    });
    contexts.push(context);
    await context.route('**/*', async route => {
        let url;
        try { url = new URL(route.request().url()); } catch {
            deniedRequests++;
            await route.abort('blockedbyclient');
            return;
        }
        if (allowedOrigins.has(url.origin) && !url.username && !url.password) {
            await route.continue();
            return;
        }
        deniedRequests++;
        await route.abort('blockedbyclient');
    });
    if (observe) {
        context.on('request', request => {
            if (!request.isNavigationRequest()) return;
            try {
                const url = new URL(request.url());
                safeNavigation.push({ origin: url.origin, path: url.pathname,
                    hasCode: url.searchParams.has('code'), hasState: url.searchParams.has('state') });
            } catch { deniedRequests++; }
        });
        context.on('page', page => {
            page.on('pageerror', () => { pageErrors++; });
            page.on('console', message => {
                if (message.type() !== 'error') return;
                let location;
                try { location = new URL(message.location().url); } catch { }
                const expected = expectedCallbackRejection && location?.origin === settings.web.origin
                    && location.pathname === settings.callbackPath && /\b401\b/.test(message.text());
                if (!expected) {
                    consoleErrors++;
                    safeConsoleErrors.push({ origin: location?.origin ?? 'unknown', path: location?.pathname ?? 'unknown',
                        category: /\b404\b/.test(message.text()) ? 'HTTP404' : /\b401\b/.test(message.text()) ? 'HTTP401' : 'Other' });
                }
            });
        });
    }
    return context;
}

function stateFacts(value) {
    if (!object(value)) return null;
    const authenticated = value.authenticated;
    const subject = value.subject;
    const applicationSubjectMatched = value.applicationSubjectMatched;
    return { authenticated, subject, applicationSubjectMatched };
}

async function readState(page) {
    const response = await page.goto(settings.web.origin + '/state', { waitUntil: 'domcontentloaded', timeout: 7000 });
    let body;
    try { body = await response.json(); } catch { return { status: response.status(), facts: null }; }
    return { status: response.status(), facts: stateFacts(body) };
}

async function visible(locator) {
    try { return await locator.isVisible(); } catch { return false; }
}

async function visitLoginChallenge(page, authorizationChecks) {
    const firstObservation = authorizationChecks.length;
    await page.goto(settings.web.origin + '/login', { waitUntil: 'domcontentloaded', timeout: 8000 });
    await page.locator('#kc-form-login').waitFor({ state: 'visible', timeout: 7000 });
    const current = new URL(page.url());
    check('challenge-on-exact-authority', current.origin === settings.authority.origin);
    check('keycloak-username-visible', await page.locator('#username').isVisible());
    check('keycloak-password-visible', await page.locator('#password').isVisible());
    const action = await page.locator('#kc-form-login').getAttribute('action');
    let actionOrigin = '';
    try { actionOrigin = new URL(action, page.url()).origin; } catch { /* recorded by the assertion below */ }
    check('keycloak-form-action-on-authority', actionOrigin === settings.authority.origin);
    check('authorize-client-callback-code-pkce-s256',
        authorizationChecks.slice(firstObservation).some(item => item.navigation)
        && authorizationChecks.every(item => item.client && item.callback && item.code && item.pkce));
}

function isApprovedThemeResponse(response, origin, marker) {
    if (!response.ok || response.status !== 200) return false;
    const url = new URL(response.url);
    return url.protocol === 'https:' && url.origin === origin && response.text.includes(marker);
}

async function proveLiveTheme(page, theme, origin, signal) {
    if (theme.brand !== undefined) {
        // Read rendered destinations without navigating to them or expanding the proxy allowlist.
        const { selector, legal, support } = brandedThemes.get(theme.brand);
        const links = await page.locator(selector).evaluateAll(nodes =>
            nodes.map(node => [node.textContent.trim(), node.href]));
        check(theme.brand + '-rendered-public-links', links.length === 3
            && links[0][0] === 'Privacy' && links[0][1] === legal + '/privacy/'
            && links[1][0] === 'Terms' && links[1][1] === legal + '/terms/'
            && links[2][0] === 'Support' && links[2][1] === support + '/support/');
    }
    const sourceTheme = fs.readFileSync(theme.cssPath, 'utf8');
    check('theme-source-starts-with-first-marker', sourceTheme.startsWith(theme.initialComment));
    const stylesheets = await page.locator('link[rel=stylesheet]').evaluateAll(nodes => nodes.map(node => node.href));
    const matches = stylesheets.filter(href => {
        const url = new URL(href);
        return url.origin === origin && url.pathname.endsWith(theme.servedSuffix);
    });
    check('live-theme-stylesheet-linked-on-approved-authority', matches.length === 1);
    const stylesheet = matches[0];
    let themeFetch = 0;
    async function servedTheme() {
        return page.evaluate(async ({ href, revision }) => {
            const url = new URL(href);
            url.searchParams.set('issue888-revision', revision);
            const response = await fetch(url.href, { cache: 'no-store', credentials: 'omit' });
            return { ok: response.ok, status: response.status, url: response.url, text: await response.text() };
        }, { href: stylesheet, revision: String(++themeFetch) });
    }
    const firstTheme = await servedTheme();
    check('theme-initial-stylesheet-served-over-approved-https',
        isApprovedThemeResponse(firstTheme, origin, theme.initialComment));
    signal.throwIfAborted();
    fs.writeFileSync(theme.cssPath, theme.editedComment + '\n');
    const secondTheme = await servedTheme();
    check('theme-edited-stylesheet-served-live-without-restart',
        isApprovedThemeResponse(secondTheme, origin, theme.editedComment));
}

async function browserFlow(allowedOrigins) {
    stage = 'certificate-negative-control';
    const untrusted = await launch('untrusted-certificate-control', false);
    const untrustedContext = await makeContext(untrusted, allowedOrigins);
    const untrustedPage = await untrustedContext.newPage();
    let certificateRejected = false;
    try {
        await untrustedPage.goto(settings.authority.url.href, { waitUntil: 'domcontentloaded', timeout: 7000 });
    } catch (error) {
        certificateRejected = typeof error?.message === 'string' && error.message.includes('ERR_CERT_AUTHORITY_INVALID');
    }
    check('chromium-rejects-untrusted-leaf-without-exception', certificateRejected);
    if (settings.web.url.protocol === 'https:') {
        let appCertificateRejected = false;
        try {
            await untrustedPage.goto(settings.web.origin + '/', { waitUntil: 'domcontentloaded', timeout: 7000 });
        } catch (error) {
            appCertificateRejected = typeof error?.message === 'string'
                && error.message.includes('ERR_CERT_AUTHORITY_INVALID');
        }
        check('chromium-rejects-untrusted-app-leaf-without-exception', appCertificateRejected);
    }

    stage = 'supervised-login-logout';
    const browser = await launch('spki-pinned-positive-flow', true);
    browserVersion = browser.version();
    const context = await makeContext(browser, allowedOrigins, true);
    const page = await context.newPage();
    page.setDefaultTimeout(7000);
    page.setDefaultNavigationTimeout(8000);

    const initial = await readState(page);
    check('initial-state-is-anonymous', initial.status === 200 && initial.facts?.authenticated === false
        && (initial.facts.subject === null || initial.facts.subject === undefined || initial.facts.subject === ''));

    stage = 'unsolicited-callback';
    expectedCallbackRejection = true;
    const unsolicited = await page.goto(settings.web.origin + settings.callbackPath
        + '?error=access_denied&state=supervised-unsolicited', { waitUntil: 'domcontentloaded', timeout: 7000 });
    check('unsolicited-callback-returns-401', unsolicited?.status() === 401);
    const afterUnsolicited = await readState(page);
    expectedCallbackRejection = false;
    check('unsolicited-callback-keeps-anonymous-state', afterUnsolicited.status === 200
        && afterUnsolicited.facts?.authenticated === false);

    const authorizationChecks = [];
    const logoutChecks = [];
    context.on('request', request => {
        try {
            const url = new URL(request.url());
            if (url.origin !== settings.authority.origin) return;
            if (url.pathname === settings.authPath) {
                authorizationChecks.push({
                    navigation: request.isNavigationRequest(),
                    client: url.searchParams.get('client_id') === settings.clientId,
                    callback: url.searchParams.get('redirect_uri') === settings.callbackUrl,
                    code: url.searchParams.get('response_type') === 'code',
                    pkce: url.searchParams.get('code_challenge_method') === 'S256'
                        && Boolean(url.searchParams.get('code_challenge'))
                });
            }
            if (url.pathname === settings.logoutPath) {
                logoutChecks.push({
                    client: url.searchParams.get('client_id') === settings.clientId,
                    callback: url.searchParams.get('post_logout_redirect_uri') === settings.signedOutCallbackUrl
                });
            }
        } catch { deniedRequests++; }
    });

    stage = 'keycloak-login-challenge';
    await visitLoginChallenge(page, authorizationChecks);

    const theme = settings.themeEdit;
    if (theme) {
        stage = 'live-theme-edit';
        await proveLiveTheme(page, theme, settings.authority.origin, abort.signal);
    }

    stage = 'dom-login';
    await page.locator('#username').fill(username);
    await page.locator('#password').fill(userPassword);
    username = null;
    userPassword = null;
    await page.locator('#kc-login').click();
    await page.waitForURL(url => url.origin === settings.web.origin, { waitUntil: 'domcontentloaded', timeout: 12_000 });

    stage = 'authenticated-state';
    const authenticated = await readState(page);
    check('real-code-exchange-authenticates-expected-subject', authenticated.status === 200
        && authenticated.facts?.authenticated === true && authenticated.facts.subject === settings.expectedSubject);
    if (settings.fixture === 'skoolit') {
        check('skoolit-application-projection-matches-seed', authenticated.status === 200
            && authenticated.facts?.applicationSubjectMatched === true);
    }
    check('exact-code-callback-observed-with-state', safeNavigation.some(item => item.origin === settings.web.origin
        && item.path === settings.callbackPath && item.hasCode && item.hasState));
    loginVerifiedSeconds = (performance.now() - startedAt) / 1000;

    stage = 'oidc-logout';
    await page.goto(settings.web.origin + '/logout', { waitUntil: 'domcontentloaded', timeout: 8000 });
    if (new URL(page.url()).origin === settings.authority.origin) {
        const confirm = page.locator('#kc-logout-confirm');
        await confirm.waitFor({ state: 'visible', timeout: 7000 });
        const logoutButton = page.locator('#kc-logout');
        check('keycloak-signout-confirmation-visible', await visible(confirm) && await visible(logoutButton));
        await logoutButton.click();
    }
    await page.waitForURL(url => url.origin === settings.web.origin, { waitUntil: 'domcontentloaded', timeout: 10_000 });
    check('exact-signed-out-callback-observed', safeNavigation.some(item => item.origin === settings.web.origin
        && item.path === settings.signedOutCallbackPath));
    check('logout-request-uses-exact-client-and-signed-out-callback', logoutChecks.length > 0
        && logoutChecks.every(item => item.client && item.callback));

    stage = 'signed-out-state';
    const signedOut = await readState(page);
    check('logout-clears-authenticated-state', signedOut.status === 200 && signedOut.facts?.authenticated === false
        && (signedOut.facts.subject === null || signedOut.facts.subject === undefined || signedOut.facts.subject === ''));

    stage = 'post-logout-login-challenge';
    await visitLoginChallenge(page, authorizationChecks);
    check('post-logout-keycloak-form-requires-login', await page.locator('#password').isVisible());
    check('no-foreign-origin-attempts', deniedRequests === 0);
    check('all-proxy-routes-target-observed-loopback-ports', network.routes.length > 0
        && network.routes.every(route => route.localAddress === '127.0.0.1'
            && (route.origin === settings.web.origin
                ? route.workloadPort === settings.web.port
                    && (route.transport === 'HTTP' && route.localPort === settings.web.port
                        || route.transport === 'CONNECT' && settings.web.url.protocol === 'https:'
                            && route.localPort === network.appTls?.server.address().port)
                : route.origin === settings.authority.origin && route.transport === 'CONNECT'
                    && route.localPort === settings.authority.port && route.workloadPort === settings.authority.port))
        && network.routes.some(route => route.origin === settings.web.origin)
        && network.routes.some(route => route.origin === settings.authority.origin && route.transport === 'CONNECT'));
    check('no-unhandled-page-errors', pageErrors === 0);
    check('no-console-errors', consoleErrors === 0);
}

function childHasExited(child) {
    return typeof child?.exitCode === 'number' || typeof child?.signalCode === 'string';
}

async function waitForChildExit(child, deadline) {
    if (childHasExited(child)) return true;
    const remaining = deadline - performance.now();
    if (remaining <= 0) return false;
    return new Promise(resolve => {
        const timer = setTimeout(() => finish(false), remaining);
        const finish = value => {
            clearTimeout(timer);
            child.removeListener('exit', onExit);
            resolve(value);
        };
        const onExit = () => finish(true);
        child.once('exit', onExit);
        if (childHasExited(child)) finish(true);
    });
}

async function stopTrackedChildren(signal, deadline) {
    const children = servers.map(entry => entry.child).filter(Boolean);
    for (const child of children) {
        if (!childHasExited(child)) {
            try { child.kill(signal); } catch { /* child may already be gone */ }
        }
    }
    await Promise.all(children.map(child => waitForChildExit(child, deadline)));
}

async function cleanup() {
    cleanupStarted = true;
    const deadline = performance.now() + CLOSE_BUDGET_MS;
    // Reserve the final windows for escalation and closing the local network.
    const processDeadline = deadline - PROXY_CLOSE_WAIT_MS;
    const termDeadline = processDeadline - KILL_EXIT_WAIT_MS;
    const gracefulDeadline = termDeadline - TERM_EXIT_WAIT_MS;
    const settle = (operations, allotted) =>
        withinBudget(Promise.allSettled(operations), Math.min(gracefulDeadline, performance.now() + allotted));

    await withinBudget(Promise.allSettled(pendingLaunches), gracefulDeadline);
    await settle(contexts.map(context => context.close()), 1700);
    await settle(clients.map(client => client.close()), 1500);
    await settle(servers.map(closeTrackedServer), 2600);

    await stopTrackedChildren('SIGTERM', Math.min(termDeadline, performance.now() + TERM_EXIT_WAIT_MS));
    await stopTrackedChildren('SIGKILL', Math.min(processDeadline, performance.now() + KILL_EXIT_WAIT_MS));

    const proxyClose = Promise.all(network.listeners.map(closeLocalListener));
    const closingSockets = [...network.sockets].map(socket => new Promise(resolve => {
        socket.once('close', resolve);
        socket.destroy();
    }));
    [network.proxyClosed] = await Promise.all([
        network.listeners.length === 0 || withinBudget(proxyClose, Math.min(deadline, performance.now() + PROXY_CLOSE_WAIT_MS)),
        withinBudget(Promise.all(closingSockets), deadline),
    ]);

    for (const entry of servers) entry.terminal = childHasExited(entry.child);
    resourcesClosed = pendingLaunches.size === 0 && servers.every(entry => entry.terminal)
        && network.sockets.size === 0 && network.proxyClosed && network.listeners.every(({ server }) => !server.listening);
}

function writeReceipt(status, elapsedSeconds) {
    const receipt = {
        schema: 1,
        status,
        stage,
        errorType,
        assertions,
        engine: 'Chromium',
        headless: true,
        browserVersion,
        playwrightVersion,
        elapsedSeconds,
        loginVerifiedSeconds,
        resourcesClosed,
        browserProcesses: servers.map(({ role, pid, terminal }) => ({ role, pid, terminal })),
        safeNavigation,
        localRoutes: network.routes,
        deniedRequests,
        pageErrors,
        consoleErrors,
        safeConsoleErrors,
        closure: { proxyClosed: network.proxyClosed, trackedSockets: network.sockets.size },
        qualifiedTLS: 'negative native rejection; positive exact leaf SPKI exception'
    };
    const file = path.join(settings?.evidencePath ?? path.resolve(args[3] || '.'), 'receipt.json');
    const descriptor = fs.openSync(file, 'wx', 0o600);
    try {
        fs.writeFileSync(descriptor, JSON.stringify(receipt, null, 2) + '\n');
        fs.fsyncSync(descriptor);
    } finally { fs.closeSync(descriptor); }
}

async function main() {
    const signalHandler = () => {
        signalCancelled = true;
        abort.abort();
    };
    process.on('SIGTERM', signalHandler);
    process.on('SIGINT', signalHandler);
    const deadlineTimer = setTimeout(() => {
        flowTimedOut = true;
        abort.abort();
    }, FLOW_BUDGET_MS);
    deadlineTimer.unref();
    try {
        try {
            readInputs();
            stage = 'local-restricted-proxy';
            const allowedOrigins = await withAbort(makeProxy());
            stage = 'browser-flow';
            await withAbort(browserFlow(allowedOrigins));
        } catch (error) {
            errorType = error instanceof HarnessFailure ? error.code
                : flowTimedOut ? 'FlowDeadline' : signalCancelled ? 'Cancelled' : 'OperationFailed';
        }
    } finally {
        clearTimeout(deadlineTimer);
        try { await cleanup(); } catch { resourcesClosed = false; }
        const elapsedSeconds = (performance.now() - startedAt) / 1000;
        const withinTotalBudget = elapsedSeconds < 60;
        assertions.push({ name: 'total-flow-under-60-seconds', passed: withinTotalBudget });
        if (!withinTotalBudget && !errorType) errorType = 'TotalDeadline';
        if (!resourcesClosed && !errorType) errorType = 'ResourcesUnverified';
        if (errorType) {
            try { writeReceipt('failed', elapsedSeconds); } catch { /* stdout remains sanitized */ }
            process.stdout.write(JSON.stringify({ status: 'failed', errorType, resourcesClosed }) + '\n');
            process.exitCode = 1;
        } else {
            try {
                writeReceipt('passed', elapsedSeconds);
                process.stdout.write(JSON.stringify({ status: 'passed', receipt: 'receipt.json', resourcesClosed }) + '\n');
            } catch {
                process.stdout.write(JSON.stringify({ status: 'failed', errorType: 'ReceiptWriteFailed', resourcesClosed }) + '\n');
                process.exitCode = 1;
            }
        }
        process.removeListener('SIGTERM', signalHandler);
        process.removeListener('SIGINT', signalHandler);
    }
}

await main();
