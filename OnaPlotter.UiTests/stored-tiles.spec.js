// The service worker's chart tiles in a real browser's caches, the HTTP cache
// included: a new edition of a chart reaches a tile that was stored. The rules
// are in js/serviceWorkerRouting.test.js. On a server of the spec's own
// (workerHost.js).

import { test, expect } from './fixtures.js';
import { openUnderWorker, startWorkerHost } from './workerHost.js';

const TILE = '/signalk/chart-tiles/c/12/1/1.png';

let host;
let edition;

const shown = (page) => page.evaluate(async (url) => (await fetch(url)).text(), TILE);
const stored = (page) => page.evaluate(async (url) => (await caches.match(url))?.text(), TILE);

test.use({ storageState: undefined, serviceWorkers: 'allow' });

test.beforeEach(async ({ page }) => {
    edition = 'first';
    host = await startWorkerHost((request, response) => {
        if (!request.url.startsWith('/signalk/')) return false;
        // As charts-plugin sends them, with an ETag.
        response.setHeader('content-type', 'image/png');
        response.setHeader('cache-control', 'public, max-age=7776000');
        response.setHeader('etag', `"${edition}"`);
        if (request.headers['if-none-match'] === `"${edition}"`) response.statusCode = 304;
        response.end(response.statusCode === 304 ? undefined : edition);
        return true;
    });
    await openUnderWorker(page, host.url);
    expect(await shown(page)).toBe('first');
    await expect.poll(() => stored(page)).toBe('first');
});

test.afterEach(() => host.close());

test('an old tile is answered, and replaced by the new edition', async ({ page }) => {
    edition = 'second';
    expect(await shown(page), 'a young tile').toBe('first');
    await page.evaluate(async (url) => {
        const cache = await caches.open('ona-plotter-tiles-v1');
        const tile = await cache.match(url);
        const headers = new Headers(tile.headers);
        headers.set('X-Ona-Stored', String(Date.now() - 25 * 60 * 60 * 1000));
        await cache.put(url, new Response(await tile.arrayBuffer(), { headers }));
    }, TILE);

    expect(await shown(page)).toBe('first');
    await expect.poll(() => stored(page)).toBe('second');
    expect(await shown(page)).toBe('second');
});

test('a cleared tile comes from the server, not from the browser\'s own copy', async ({ page }) => {
    edition = 'second';
    await page.evaluate(() => navigator.serviceWorker.controller.postMessage({ type: 'CLEAR_TILES' }));
    await expect.poll(() => stored(page)).toBeUndefined();
    expect(await shown(page)).toBe('second');
});
