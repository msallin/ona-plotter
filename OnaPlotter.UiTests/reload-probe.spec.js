// index.html's onaReloadWouldFail tells whether a reload would end on an
// error page: the Reload of the chart notice asks it first
// (module-import-failure.spec.js). The repository's worker and index.html's
// script, on a server of this spec's own (no app, no Signal K).

import { test, expect } from './fixtures.js';
import { readFileSync } from 'node:fs';
import http from 'node:http';

const read = (name) => readFileSync(new URL(`../OnaPlotter/wwwroot/${name}`, import.meta.url), 'utf8');
// Installed like a published build: its page comes from the worker's cache.
const WORKER = read('service-worker.js').replace('const PUBLISHED_ASSETS = [];', "const PUBLISHED_ASSETS = ['app.js'];");
const PAGE_SCRIPT = read('index.html').match(/<script>(?:(?!<\/script>)[\s\S])*serviceWorker\.register[\s\S]*?<\/script>/)[0];
/** Type and body of a file as a host of the app sends it. The worker installs
 *  nothing else (service-worker.js, fetchGood): the page boots the app, the
 *  config is JSON, and no other file is HTML. */
const fileOf = (url) => url === '/' ? ['text/html', `<!doctype html><title>chart</title>${PAGE_SCRIPT}<!-- _framework/blazor.webassembly.js -->`]
    : ['application/octet-stream', url === '/appsettings.json' ? '{}' : ''];

let server;
let isDown;
let hasWorker;

test.use({ storageState: undefined });

// The browser logs a server that is gone, and a worker that is not there.
test.beforeEach(({ pageErrors }) => pageErrors.allow(/./));

test.beforeEach(async () => {
    isDown = false;
    server = http.createServer((request, response) => {
        // A server that is gone: the connection breaks.
        if (isDown) return void request.socket.destroy();
        const isWorker = request.url === '/service-worker.js';
        if (isWorker && !hasWorker) return void response.writeHead(404).end();
        const [type, body] = isWorker ? ['text/javascript', WORKER] : fileOf(request.url);
        response.setHeader('content-type', type);
        response.end(body);
    });
    await new Promise((listening) => { server.listen(0, listening); });
});

test.afterEach(() => {
    server.closeAllConnections();
    server.close();
});

const wouldFail = (page) => page.evaluate(() => window.onaReloadWouldFail());
/** WebKit can fail the first request after broken connections. */
const answersAgain = (page) => expect.poll(() => wouldFail(page), { timeout: 10_000 }).toBe(false);

async function open(page, { worker }) {
    hasWorker = worker;
    const url = `http://localhost:${server.address().port}/`;
    await page.goto(url);
    if (!worker) return;
    await page.evaluate(() => navigator.serviceWorker.ready);
    await page.reload();
    expect(await page.evaluate(() => navigator.serviceWorker.controller !== null)).toBe(true);
}

/** Takes the page out of the worker's cache; `into` another build's. */
const losePage = (page, into = null) => page.evaluate(async (other) => {
    for (const name of await caches.keys()) {
        const cache = await caches.open(name);
        const held = await cache.match(document.baseURI);
        if (!held) continue;
        if (other) await (await caches.open(other)).put(document.baseURI, held);
        await cache.delete(document.baseURI);
    }
}, into);

test('a page the worker holds reloads whether or not the server answers', async ({ page }) => {
    await open(page, { worker: true });
    expect(await wouldFail(page)).toBe(false);

    isDown = true;
    expect(await wouldFail(page)).toBe(false);
    await page.reload();
    await expect(page).toHaveTitle('chart');
});

test('a page the worker has lost waits for the server, and no longer', async ({ page }) => {
    await open(page, { worker: true });
    await losePage(page);
    expect(await wouldFail(page)).toBe(false);

    isDown = true;
    expect(await wouldFail(page)).toBe(true);
    isDown = false;
    // The probe asks although the worker spares a host that failed for 30 s.
    await answersAgain(page);
});

test("another build's copy of the page does not count", async ({ page }) => {
    await open(page, { worker: true });
    await losePage(page, 'ona-plotter-another');
    isDown = true;
    expect(await wouldFail(page)).toBe(true);
});

test('without a worker the server alone decides', async ({ page }) => {
    await open(page, { worker: false });
    expect(await wouldFail(page)).toBe(false);
    isDown = true;
    expect(await wouldFail(page)).toBe(true);
    isDown = false;
    await answersAgain(page);
});
