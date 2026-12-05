import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { copyFile, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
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

for (const [name, fields, accepted] of inputCases) {
    test(`input validation: ${name}`, { timeout: 15_000 }, async t => {
        // An incomplete Playwright closure stops the driver after input validation and before any socket opens.
        const fixture = await prepareDriver(t, 'module.exports = {};', fields);
        const child = spawn(process.execPath, fixture.args, { signal: AbortSignal.timeout(8000), stdio: 'ignore' });
        assert.deepEqual(await once(child, 'close'), [1, null]);
        const receipt = JSON.parse(await readFile(fixture.receipt, 'utf8'));
        assert.equal(receipt.stage, 'input-validation');
        assert.equal(receipt.errorType, accepted ? 'PlaywrightClosureUnavailable' : 'InvalidInput');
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
