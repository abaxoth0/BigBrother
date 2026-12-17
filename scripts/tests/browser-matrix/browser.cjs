const fs = require('node:fs');
const path = require('node:path');
const net = require('node:net');
const { spawn, spawnSync } = require('node:child_process');

const root = __dirname;
const output = path.join(root, 'output');
let spec, profile;
const first = 'allow.bbqual.test';
const second = 'deny.bbqual.test';
const pause = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
function record(event, data = {}) {
    fs.appendFileSync(path.join(output, spec.tag + '.jsonl'), JSON.stringify({ event, ...data }) + '\n');
}
function target(host, token, resource = '/') {
    const scheme = spec.mode === 'http' ? 'http' : 'https';
    const port = spec.mode === 'ech-policy' ? ':28443' : '';
    return `${scheme}://${host}${port}${resource}?token=${spec.tag}-${token}`;
}
async function waitFor(description, check, ms) {
    const until = Date.now() + ms;
    while (Date.now() < until) {
        if (await check()) return;
        await pause(200);
    }
    throw Error('Timed out waiting for ' + description);
}

async function waitForPort(portfile, read = fs.readFileSync) {
    let port;
    await waitFor('vendor DevTools endpoint', () => {
        try {
            const match = /^(\d+)\r?\n/.exec(read(portfile, 'utf8'));
            if (!match || Number(match[1]) < 1 || Number(match[1]) > 65535) return false;
            port = Number(match[1]);
            return true;
        } catch (error) {
            if (['ENOENT', 'EBUSY'].includes(error.code)) return false;
            throw error;
        }
    }, 18000);
    return port;
}

async function startChromium() {
    const { chromium } = require('playwright-core');
    const args = ['--no-first-run', '--no-default-browser-check', '--no-proxy-server'];
    const pin = fs.readFileSync(path.join(root, 'spki.txt'), 'utf8').trim();
    args.push('--ignore-certificate-errors-spki-list=' + pin);
    if (spec.mode === 'clear-sni') {
        fs.mkdirSync(profile, { recursive: true });
        fs.writeFileSync(path.join(profile, 'Local State'), JSON.stringify({ ssl: { ech_enabled: false } }));
        args.push('--disable-quic');
    }
    if (spec.mode === 'ech-policy') {
        const templates = `https://${spec.resolver}:28444/dns-query{?dns}`;
        const prefs = JSON.stringify({ dns_over_https: { mode: 'secure', templates } });
        fs.mkdirSync(path.join(profile, 'Default'), { recursive: true });
        fs.writeFileSync(path.join(profile, 'Local State'), prefs);
        fs.writeFileSync(path.join(profile, 'Default', 'Preferences'), prefs);
        args.push('--dns-over-https-mode=secure', '--dns-over-https-templates=' + templates);
    }
    if (spec.mode === 'h3') args.push('--origin-to-force-quic-on=' + first + ':443,' + second + ':443');
    let context, instance, child;
    async function close() {
        if (instance) await instance.close().catch(() => {});
        else if (context) await context.close().catch(() => {});
        if (child && child.exitCode === null) child.kill();
    }
    try {
        if (spec.browser === 'yandex') {
            fs.mkdirSync(path.join(profile, 'Default'), { recursive: true });
            fs.copyFileSync(
                path.join(root, 'ServerCertificate'),
                path.join(profile, 'Default', 'ServerCertificate'),
            );
            const log = fs.openSync(path.join(output, spec.tag + '-driver.log'), 'w');
            child = spawn(
                spec.exe,
                [
                    ...args,
                    '--user-data-dir=' + profile,
                    '--remote-debugging-address=127.0.0.1',
                    '--remote-debugging-port=0',
                    '--headless=new',
                    'about:blank',
                ],
                { stdio: ['ignore', log, log] },
            );
            fs.closeSync(log);
            const portfile = path.join(profile, 'DevToolsActivePort');
            const port = await waitForPort(portfile);
            instance = await chromium.connectOverCDP('http://127.0.0.1:' + port, { timeout: 10000 });
            [context] = instance.contexts();
        } else {
            context = await chromium.launchPersistentContext(profile, {
                executablePath: spec.exe,
                headless: true,
                chromiumSandbox: true,
                timeout: 28000,
                args,
            });
        }
        const cdp = await context.browser().newBrowserCDPSession();
        record('engine', { product: (await cdp.send('Browser.getVersion')).product });
        let page = await context.newPage();
        return {
            newTab: async () => {
                const previous = page;
                page = await context.newPage();
                await previous.close();
            },
            navigate: (url, allowed) =>
                page.goto(url, { waitUntil: 'domcontentloaded', timeout: allowed ? 11000 : 4500 }),
            evaluate: (fn, args) => page.evaluate(fn, args),
            close,
        };
    } catch (e) {
        await close();
        throw e;
    }
}

async function startFirefox() {
    fs.mkdirSync(profile, { recursive: true });
    fs.copyFileSync(path.join(root, 'cert9.db'), path.join(profile, 'cert9.db'));
    const listener = net.createServer();
    await new Promise((resolve) => listener.listen(0, '127.0.0.1', resolve));
    const port = listener.address().port;
    await new Promise((resolve) => listener.close(resolve));
    const fd = fs.openSync(path.join(output, spec.tag + '-driver.log'), 'w');
    const driver = spawn(
        path.join(root, 'geckodriver.exe'),
        ['--host', '127.0.0.1', '--port', String(port)],
        { stdio: ['ignore', fd, fd] },
    );
    let session;
    async function wd(method, route, body, timeout = 30000) {
        const response = await fetch('http://127.0.0.1:' + port + route, {
            method,
            headers: { 'Content-Type': 'application/json' },
            body: body === undefined ? undefined : JSON.stringify(body),
            signal: AbortSignal.timeout(timeout),
        });
        const value = (await response.json()).value;
        if (!response.ok) throw Error(value.error + ': ' + value.message);
        return value;
    }
    async function close() {
        if (session) {
            try {
                await wd('DELETE', '/session/' + session, undefined, 6000);
            } catch {
                if (driver.exitCode === null && driver.signalCode === null) {
                    spawnSync(
                        'taskkill.exe',
                        ['/T', '/F', '/FI', 'IMAGENAME eq geckodriver.exe', '/PID', String(driver.pid)],
                        { timeout: 4000 },
                    );
                }
            }
        }
        driver.kill();
        fs.closeSync(fd);
    }
    try {
        await waitFor(
            'geckodriver',
            () =>
                wd('GET', '/status')
                    .then((x) => x.ready)
                    .catch(() => false),
            8000,
        );
        const prefs = { 'network.proxy.type': 0, 'browser.startup.homepage': 'about:blank' };
        if (spec.mode === 'clear-sni')
            Object.assign(prefs, {
                'network.dns.echconfig.enabled': false,
                'security.tls.ech.grease_probability': 0,
                'network.http.http3.enable': false,
            });
        if (spec.mode === 'ech-policy')
            Object.assign(prefs, {
                'network.trr.mode': 3,
                'network.trr.uri': `https://${spec.resolver}:28444/dns-query`,
                'network.trr.allow-rfc1918': true,
                'network.trr.confirmationNS': 'skip',
            });
        const options = { binary: spec.exe, args: ['-headless', '-no-remote', '-profile', profile], prefs };
        const res = await wd('POST', '/session', {
            capabilities: {
                alwaysMatch: {
                    browserName: 'firefox',
                    acceptInsecureCerts: false,
                    'moz:firefoxOptions': options,
                },
            },
        });
        session = res.sessionId;
        const base = '/session/' + session;
        record('engine', { product: 'Firefox/' + res.capabilities.browserVersion });
        await wd('POST', base + '/timeouts', { pageLoad: 12000, script: 10000 });
        return {
            newTab: async () => {
                const previous = await wd('GET', base + '/window');
                const tab = await wd('POST', base + '/window/new', { type: 'tab' });
                await wd('POST', base + '/window', { handle: previous });
                await wd('DELETE', base + '/window');
                await wd('POST', base + '/window', { handle: tab.handle });
            },
            navigate: async (url, allowed) => {
                await wd('POST', base + '/timeouts', { pageLoad: allowed ? 12000 : 4500 });
                await wd('POST', base + '/url', { url });
            },
            evaluate: async (fn, arg) => {
                const value = await wd('POST', base + '/execute/async', {
                    script:
                        'const cb=arguments[1];Promise.resolve((' +
                        fn.toString() +
                        ')(arguments[0])).then(v=>cb({v}),e=>cb({error:String(e)}))',
                    args: [arg],
                });
                if (value.error) throw Error(value.error);
                return value.v;
            },
            close,
        };
    } catch (e) {
        await close();
        throw e;
    }
}
async function navigation(browser, host, token, allowed) {
    let navigationError = '';
    try {
        await browser.navigate(target(host, token), allowed);
    } catch (e) {
        navigationError = e.message;
    }
    const title =
        navigationError && !allowed ? '' : await browser.evaluate(() => document.title, null).catch(() => '');
    const observed = title === 'Shared IP test';
    record('navigation', { host, token, allowed, observed, navigationError });
    if (observed !== allowed)
        throw Error('Unexpected navigation result for ' + host + ': ' + navigationError);
}
function runCurl() {
    const version = spawnSync(spec.exe, ['--version'], { encoding: 'utf8' });
    if (version.status !== 0) throw Error('Could not read the installed curl version');
    record('engine', { product: version.stdout.split(/\r?\n/)[0] });
    for (const [host, token, resource] of [
        [second, 'second', '/'],
        [first, 'first', '/'],
        [first, 'image', '/pixel.png'],
    ]) {
        const file = path.join(output, spec.tag + '-' + token + '.body');
        const result = spawnSync(
            spec.exe,
            [
                '--disable',
                '--silent',
                '--show-error',
                '--noproxy',
                '*',
                '--ssl-revoke-best-effort',
                '--cacert',
                path.join(root, 'ca.pem'),
                '--connect-timeout',
                '5',
                '--max-time',
                '8',
                '--output',
                file,
                '--write-out',
                '%{http_code}',
                target(host, token, resource),
            ],
            { encoding: 'utf8' },
        );
        const body = fs.existsSync(file) ? fs.readFileSync(file) : Buffer.alloc(0);
        const expected = host === first || spec.phase === 'baseline';
        const content =
            token === 'image'
                ? body.subarray(0, 8).equals(Buffer.from('89504e470d0a1a0a', 'hex'))
                : body.toString().includes('<title>Shared IP test</title>');
        const loaded = result.status === 0 && result.stdout === '200' && content;
        record('curl', { host, token, expected, loaded, exit: result.status, diagnostic: result.stderr });
        if (loaded !== expected)
            throw Error(
                token + ' curl exit=' + result.status + ' HTTP=' + result.stdout + ' ' + result.stderr,
            );
    }
    record('pass');
}
async function loadImage(browser, host, token) {
    const size = await browser.evaluate(
        (url) =>
            new Promise((resolve) => {
                const img = new Image();
                const timer = setTimeout(() => resolve('timeout'), 7000);
                img.onload = () => {
                    clearTimeout(timer);
                    resolve(img.naturalWidth + 'x' + img.naturalHeight);
                };
                img.onerror = () => {
                    clearTimeout(timer);
                    resolve('error');
                };
                document.body.appendChild(img);
                img.src = url;
            }),
        target(host, token, '/pixel.png'),
    );
    record('image', { host, token, size });
    return size;
}

async function run() {
    record('start', {
        tag: spec.tag,
        browser: spec.browser,
        version: spec.version,
        mode: spec.mode,
        phase: spec.phase,
    });
    if (spec.browser === 'curl') return runCurl();
    const browser = spec.browser === 'firefox' ? await startFirefox() : await startChromium();
    try {
        if (!['reuse', 'ech-policy'].includes(spec.mode)) {
            await navigation(browser, second, 'second', spec.phase === 'baseline');
            // A timed-out navigation can asynchronously replace its tab with a browser error page.
            await browser.newTab();
        }
        await navigation(browser, first, 'first', true);
        if (spec.mode === 'reuse') {
            const other = await loadImage(browser, second, 'second');
            if ((other === '1x1') !== (spec.phase === 'baseline'))
                throw Error('Unexpected cross-origin image result ' + other);
        }
        const size = await loadImage(browser, first, 'image');
        if (size !== '1x1') throw Error('Allowed image returned ' + size);
        record('pass');
    } finally {
        await browser.close();
    }
}
module.exports = { waitForPort };

if (require.main === module) {
    spec = JSON.parse(fs.readFileSync(path.join(root, 'case.json'), 'utf8').replace(/^\uFEFF/, ''));
    profile = path.join(output, spec.tag);
    run().catch((e) => {
        record('error', { message: e.stack });
        process.exitCode = 1;
    });
}
