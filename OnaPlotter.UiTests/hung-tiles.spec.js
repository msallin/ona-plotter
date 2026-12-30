// The boat server's chart tiles go through the service worker. When they hang
// in a dead link they hold every connection to the server: the page has the
// worker drop them on the show and when it goes. On a server of the spec's
// own (workerHost.js): a hang needs real connections.

import { test, expect } from './fixtures.js';
import { openUnderWorker, startWorkerHost } from './workerHost.js';

/** Chromium's connections to one server. */
const CONNECTIONS = 6;

let host;
let hanging;
let linkUp;

test.use({ storageState: undefined, serviceWorkers: 'allow' });
test.skip(({ browserName }) => browserName !== 'chromium', 'counts on the connection limit of Chromium');

test.beforeEach(async ({ page }) => {
    hanging = 0;
    linkUp = false;
    host = await startWorkerHost((request, response) => {
        if (!request.url.startsWith('/signalk/')) return false;
        if (!linkUp) hanging++;
        else {
            response.setHeader('content-type', 'image/svg+xml');
            response.end('<svg xmlns="http://www.w3.org/2000/svg" width="8" height="8"/>');
        }
        return true;
    });
    await openUnderWorker(page, host.url);

    // More tiles than connections, into the dead link.
    await page.evaluate((n) => {
        for (let x = 0; x < n; x++) new Image().src = `/signalk/chart-tiles/c/12/${x}/1.png`;
    }, CONNECTIONS + 2);
    await expect.poll(() => hanging).toBe(CONNECTIONS);
    linkUp = true;
});

test.afterEach(() => host.close());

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
