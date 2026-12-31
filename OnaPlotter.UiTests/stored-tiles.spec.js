// The service worker's chart tiles in a real browser's caches, the HTTP cache
// included: a new edition of a chart reaches a tile that was stored, and one
// that only the browser has is there without the server. The rules are in
// js/serviceWorkerRouting.test.js. On a server of the spec's own (workerHost.js).

import { test, expect } from './fixtures.js';
import { openUnderWorker, startWorkerHost } from './workerHost.js';

const TILE = '/signalk/chart-tiles/c/12/1/1.png';

let host;
let edition;
let standIn;
let asked;

const shown = (page) => page.evaluate(async (url) => (await fetch(url)).text(), TILE);
const stored = (page) => page.evaluate(async (url) => (await caches.match(url))?.text(), TILE);

test.use({ storageState: undefined, serviceWorkers: 'allow' });

test.beforeEach(async () => {
    edition = 'first';
    standIn = false;
    asked = 0;
    host = await startWorkerHost((request, response) => {
        if (!request.url.startsWith('/signalk/')) return false;
        asked++;
        // As charts-plugin sends them, with an ETag.
        response.setHeader('content-type', 'image/png');
        response.setHeader('cache-control', standIn ? 'no-store' : 'public, max-age=7776000');
        response.setHeader('etag', `"${edition}"`);
        if (request.headers['if-none-match'] === `"${edition}"`) response.statusCode = 304;
        response.end(response.statusCode === 304 ? undefined : edition);
        return true;
    });
});

test.afterEach(() => host.close());

/** Opens the page and looks at the tile once, so the worker stores it. */
async function storeFirst(page) {
    await openUnderWorker(page, host.url);
    expect(await shown(page)).toBe('first');
    await expect.poll(() => stored(page)).toBe('first');
}

/** Makes the stored tile one that the worker compares with the server's. */
const makeOld = (page) => page.evaluate(async (url) => {
    const cache = await caches.open('ona-plotter-tiles-v1');
    const tile = await cache.match(url);
    const headers = new Headers(tile.headers);
    headers.set('X-Ona-Stored', String(Date.now() - 25 * 60 * 60 * 1000));
    await cache.put(url, new Response(await tile.arrayBuffer(), { headers }));
}, TILE);

test('a tile of the session that installed the worker is there without the server', async ({ playwright, browserName }, testInfo) => {
    // A profile on the disk: WebKit has no HTTP cache without.
    const context = await playwright[browserName].launchPersistentContext(testInfo.outputPath('profile'), { serviceWorkers: 'allow' });
    const [page] = context.pages();
    await page.goto(host.url);
    expect(await shown(page)).toBe('first');
    await page.evaluate(() => navigator.serviceWorker.ready);
    expect(await stored(page), 'the worker has not seen it').toBeUndefined();

    host.close();
    await page.reload();

    expect(await shown(page)).toBe('first');
    await expect.poll(() => stored(page)).toBe('first');
    await context.close();
});

test('an old tile is answered, and replaced by the new edition', async ({ page }) => {
    await storeFirst(page);
    edition = 'second';
    expect(await shown(page), 'a young tile').toBe('first');
    await makeOld(page);

    expect(await shown(page)).toBe('first');
    await expect.poll(() => stored(page)).toBe('second');
    expect(await shown(page)).toBe('second');
});

test('a cleared tile comes from the server, not from the browser\'s own copy', async ({ page }) => {
    await storeFirst(page);
    edition = 'second';
    await page.evaluate(() => navigator.serviceWorker.controller.postMessage({ type: 'CLEAR_TILES' }));
    await expect.poll(() => stored(page)).toBeUndefined();
    expect(await shown(page)).toBe('second');
});

test('a stand-in the server does not want kept is shown and not stored', async ({ page }) => {
    await storeFirst(page);
    const other = TILE.replace('1.png', '2.png');
    standIn = true;
    edition = 'stand-in';
    await makeOld(page);

    expect(await page.evaluate(async (url) => (await fetch(url)).text(), other)).toBe('stand-in');
    const before = asked;
    expect(await shown(page)).toBe('first');
    await expect.poll(() => asked, 'the worker compares it').toBe(before + 1);
    // Time for a wrong put to land.
    await page.waitForTimeout(300);

    expect(await stored(page), 'the good tile stays').toBe('first');
    expect(await page.evaluate(async (url) => !!(await caches.match(url)), other)).toBe(false);
});
