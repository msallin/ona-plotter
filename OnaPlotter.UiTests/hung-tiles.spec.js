// The boat server's chart tiles go through the service worker. When they hang
// in a dead link they hold every connection to the server: the page has the
// worker drop them on the show and when it goes. The repository's worker and
// index.html's script, on a server of this spec's own (no app, no Signal K):
// a hang needs real connections, which Playwright's routing bypasses.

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
/** Chromium's connections to one server. */
const CONNECTIONS = 6;

let server;
let hanging;
let linkUp;

test.use({ storageState: undefined });
test.skip(({ browserName }) => browserName !== 'chromium', 'counts on the connection limit of Chromium');

test.beforeEach(async ({ page }) => {
    hanging = 0;
    linkUp = false;
    server = http.createServer((request, response) => {
        if (request.url.startsWith('/signalk/') && !linkUp) {
            hanging++;
            return;
        }
        const [type, body] = request.url === '/service-worker.js' ? ['text/javascript', WORKER]
            : request.url.startsWith('/signalk/') ? ['image/svg+xml', '<svg xmlns="http://www.w3.org/2000/svg" width="8" height="8"/>']
            : fileOf(request.url);
        response.setHeader('content-type', type);
        response.end(body);
    });
    await new Promise((listening) => { server.listen(0, listening); });
    await page.goto(`http://localhost:${server.address().port}/`);
    await page.evaluate(() => navigator.serviceWorker.ready);
    await page.reload();
    expect(await page.evaluate(() => navigator.serviceWorker.controller !== null)).toBe(true);

    // More tiles than connections, into the dead link.
    await page.evaluate((n) => {
        for (let x = 0; x < n; x++) new Image().src = `/signalk/chart-tiles/c/12/${x}/1.png`;
    }, CONNECTIONS + 2);
    await expect.poll(() => hanging).toBe(CONNECTIONS);
    linkUp = true;
});

test.afterEach(() => {
    server.closeAllConnections();
    server.close();
});

const loadsAnotherTile = (page) => page.evaluate(() => new Promise((resolve) => {
    const img = new Image();
    img.onload = () => resolve(true);
    img.onerror = () => resolve(false);
    img.src = '/signalk/chart-tiles/c/12/100/1.png';
}));

test('a page shown again loads its tiles past those that hang', async ({ page, pageErrors }) => {
    pageErrors.allow(/status of 504 .*\/chart-tiles\//);
    await page.evaluate(() => document.dispatchEvent(new Event('visibilitychange')));
    expect(await loadsAnotherTile(page)).toBe(true);
});

test('a reloaded page loads its tiles past those that hung before', async ({ page }) => {
    await page.reload();
    expect(await loadsAnotherTile(page)).toBe(true);
});
