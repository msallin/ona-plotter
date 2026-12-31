// The npm package on a Signal K server, as users get it: the trimmed AOT build
// under a path of its own, with the service worker that holds the app. It
// finds its server and its files there, answers a deep link, starts without
// the server and takes an update when the helm says so. What the pages show
// is smoke.spec.js's, which CI runs on this server too; the worker's rules are
// in js/serviceWorkerRouting.test.js.
//
// It needs the staged package mounted into the dev server (AGENTS.md, "Staged
// bundle"), and replaces files of it for the time of a test:
//
//   INSTALLED=1 BASE_URL=http://localhost:3000/signalk-onaplotter/ \
//     npx playwright test installed smoke

import { readFileSync, writeFileSync } from 'node:fs';
import { test as base, expect, POPUP } from './fixtures.js';
import { scene, tapUntilOpen, waitForMapReady, watchNetwork } from './helpers.js';
import { startLink } from './installedHost.js';
import { DISMISSED_HINTS, storageStateOf } from './storage-state.js';

const STAGED = new URL('../npm/staging/signalk-onaplotter/public/', import.meta.url);

/** Replaces `pattern` in a staged file. Written in place: the container has
 *  the file itself mounted, and would keep one that was moved over. */
function rewriteStaged(name, pattern, replacement) {
    const file = new URL(name, STAGED);
    const before = readFileSync(file, 'utf8');
    const after = before.replace(pattern, replacement);
    expect(after, `${name} has ${pattern}`).not.toBe(before);
    writeFileSync(file, after);
    return () => writeFileSync(file, before);
}

const test = base.extend({
    /** The way to the server, which the test can cut. */
    link: async ({ browserName: _any }, use, testInfo) => {
        const link = await startLink(testInfo.project.use.baseURL);
        await use(link);
        link.close();
    },
    baseURL: ({ link }, use) => use(link.url),
    // Without a session: the server takes nothing the app would write.
    storageState: ({ baseURL }, use) => use(storageStateOf(baseURL, DISMISSED_HINTS)),

    /** Puts another build on the server: its page says data-build="next". */
    stageNextBuild: async ({ browserName: _any }, use) => {
        const undo = [];
        await use(() => {
            undo.push(rewriteStaged('index.html', '<html ', '<html data-build="next" '));
            undo.push(rewriteStaged('service-worker.js', /(const CACHE_NAME = '[^']+)'/, "$1-next'"));
        });
        for (const restore of undo) restore();
    },
});

test.skip(!process.env.INSTALLED, 'needs the staged package on the dev server: INSTALLED=1');
test.use({ server: 'live', serviceWorkers: 'allow' });

const connection = (page) => page.locator('.connection-status-text');
const boatPopup = (page, request) => tapUntilOpen(page, POPUP.ownBoat, async () => (await scene(request)).self);

/** Opens `path` and loads it again once nothing is under way (WebKit fails
 *  what a page still imports when it is left), the worker's install included
 *  when it has one. */
async function openTwice(page, path, { hasWorker }) {
    const network = watchNetwork(page);
    await page.goto(path);
    await waitForMapReady(page);
    if (hasWorker) await page.evaluate(() => navigator.serviceWorker.ready);
    await network.quiet();
    await page.reload();
    await waitForMapReady(page);
}

/** Opens the chart from the worker, which does not take over the first visit. */
async function openFromWorker(page) {
    await openTwice(page, 'map', { hasWorker: true });
    expect(await page.evaluate(() => navigator.serviceWorker.controller !== null)).toBe(true);
}

test('the chart shows the boat of the server that serves it, and a tap opens its popup', async ({ page, request }) => {
    await page.goto('map');
    await waitForMapReady(page);
    await expect(connection(page)).toHaveText('Live');
    await boatPopup(page, request);
});

test('the manifest and the icons are there', async ({ page, request }) => {
    await page.goto('');
    const urls = (rel) => page.locator(`link[rel="${rel}"]`).evaluateAll((links) => links.map((link) => link.href));
    const [manifest] = await urls('manifest');
    const { start_url: start, icons } = await (await request.get(manifest)).json();
    expect(new URL(start, manifest).href).toBe(await page.evaluate(() => document.baseURI));

    const images = [...icons.map(({ src }) => new URL(src, manifest).href), ...await urls('icon'), ...await urls('apple-touch-icon')];
    expect(images.length).toBeGreaterThanOrEqual(5);
    for (const url of images) {
        const answer = await request.get(url);
        expect([url, answer.status(), answer.headers()['content-type']]).toEqual([url, 200, expect.stringMatching(/^image\//)]);
    }
});

test.describe('without a worker', () => {
    // As on a boat's plain http, where the server answers every page load.
    test.use({ serviceWorkers: 'block' });

    for (const [path, landmark] of [
        ['settings', (page) => page.getByLabel('Find a setting')],
        ['history', (page) => page.locator('.history-page')],
    ]) {
        test(`a reload of /${path} opens it again`, async ({ page }) => {
            await openTwice(page, path, { hasWorker: false });
            await expect(landmark(page)).toBeVisible();
        });
    }
});

test('the chart starts without the server, and is live when it is back', async ({ page, request, link, pageErrors }) => {
    // What the browser says of broken connections, but not a server's errors.
    pageErrors.allow(/^console\.error: (Failed to load resource: (?!the server responded)|WebSocket connection to )/);
    await openFromWorker(page);
    link.cut();
    await expect(connection(page)).toHaveText('Offline');

    await page.reload();
    await waitForMapReady(page);
    await expect(connection(page)).toHaveText('Offline');

    link.mend();
    // The app tries by itself, at most 30 s apart.
    await expect(connection(page)).toHaveText('Live', { timeout: 40_000 });
    await boatPopup(page, request);
});

test('an update waits for the helm, and a tap loads it', async ({ page, stageNextBuild }) => {
    await openFromWorker(page);
    const next = page.locator('html[data-build="next"]');
    const chip = page.getByRole('button', { name: /^Update ready/ });
    await page.evaluate(() => { window.__sameDocument = true; });

    stageNextBuild();
    // The app does it by itself, every few minutes.
    await page.evaluate(async () => { await (await navigator.serviceWorker.getRegistration()).update(); });
    await expect(chip).toBeVisible();
    expect(await page.evaluate(() => window.__sameDocument)).toBe(true);
    await expect(next).toHaveCount(0);

    await chip.click();
    await expect(next).toHaveCount(1);
    await waitForMapReady(page);
    await expect(chip).toHaveCount(0);
});
