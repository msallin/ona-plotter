// pageHelpers.js's onaReloadWouldFail tells whether a reload would end on an
// error page: the Reload of the chart notice asks it first
// (module-import-failure.spec.js). The repository's worker and helpers, on a
// server of the spec's own (workerHost.js).

import { test, expect } from './fixtures.js';
import { openUnderWorker, startWorkerHost } from './workerHost.js';

let host;
let isDown;
let hasWorker;

test.use({ storageState: undefined, serviceWorkers: 'allow' });

// The browser logs a server that is gone, and a worker that is not there.
test.beforeEach(({ pageErrors }) => pageErrors.allow(/./));

test.beforeEach(async () => {
    isDown = false;
    host = await startWorkerHost((request, response) => {
        // A server that is gone: the connection breaks.
        if (isDown) request.socket.destroy();
        else if (request.url === '/service-worker.js' && !hasWorker) response.writeHead(404).end();
        else return false;
        return true;
    });
});

test.afterEach(() => host.close());

const wouldFail = (page) => page.evaluate(() => window.onaReloadWouldFail());
/** WebKit can fail the first request after broken connections. */
const answersAgain = (page) => expect.poll(() => wouldFail(page), { timeout: 10_000 }).toBe(false);

async function open(page, { worker }) {
    hasWorker = worker;
    if (worker) await openUnderWorker(page, host.url);
    else await page.goto(host.url);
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
