// The `test` every spec imports: Playwright's, with preserved WebGL buffers
// on WebKit. Its page sees an empty Signal K server, unless the test asks for
// the real one (`server`), and a test fails on an error of its page.

import { test as base, expect } from '@playwright/test';
import { POPUP } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { watchPageErrors } from './pageErrors.js';
import { SK_URL, clearMobs, isDevServer, login, putBack, readState, serveMode, serverApi } from './serverModes.js';
import { DISMISSED_HINTS, sessionEntry, storageStateOf } from './storage-state.js';

/**
 * Playwright's WebKit on Linux shows a WebGL canvas one frame late, on any
 * page, unless its drawing buffer is preserved. The chart is drawn only on a
 * change, so a screenshot would lack the last one.
 */
const preserveDrawingBuffers = (page) => page.addInitScript(() => {
    const getContext = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (type, attributes) {
        return getContext.call(this, type, type === 'webgl2' ? { ...attributes, preserveDrawingBuffer: true } : attributes);
    };
});

export const test = base.extend({
    /** What the test sees of the Signal K server (README "The server of a
     * test"): 'quiet', 'live' or 'write'. */
    server: ['quiet', { option: true }],

    // Signed in at a server that need not be there. A spec with a state of its
    // own does not come here.
    storageState: ({ storageState, server, baseURL }, use) => use(server === 'quiet'
        ? storageStateOf(baseURL, [...DISMISSED_HINTS, sessionEntry(SK_URL, 'quiet')])
        : storageState),

    /** In `write` the real server's API (serverModes.js, serverApi), else null.
     * What the test leaves on the server is taken off again. */
    serverApi: [async ({ server, request }, use, testInfo) => {
        if (server !== 'write') return use(null);
        const token = await login();
        testInfo.skip(!token, 'writes to the server, which needs SK_USER and SK_PASSWORD');
        const api = serverApi(request, token);
        testInfo.skip(!await isDevServer(api), `writes to the server, and ${SK_URL} is not the dev one (docker/)`);
        await clearMobs(api);
        const before = await readState(api);
        await use(api);
        await putBack(api, before);
    }, { timeout: 60_000 }],

    // After serverApi, so its pages are closed before the server is put back.
    context: async ({ serverApi: _putBackLast, context, server, baseURL }, use) => {
        await serveMode(context, server, baseURL);
        await use(context);
    },

    page: async ({ page, browserName }, use) => {
        if (browserName === 'webkit') await preserveDrawingBuffers(page);
        await use(page);
    },

    /** Checks every test's page at its end. A test that provokes errors
     * allows them (`pageErrors.allow`). */
    pageErrors: [async ({ page }, use) => {
        const pageErrors = watchPageErrors(page);
        await use(pageErrors);
        await pageErrors.expectNone('at the end');
    }, { auto: true }],
});

/** Skips the calling describe block or test on any browser but Chromium, saying why. */
export function chromiumOnly(browserName, why) {
    test.skip(browserName !== 'chromium', `Chromium only: ${why}`);
}

/** Why most of its callers are. */
export const SHORT_RUN = 'to keep the run short; other specs draw on WebKit too';

// The popup selector (README "DOM hooks"); the kinds come from
// domHookKinds.js, the spelling the app uses.
export { POPUP };
export const popup = kind => `[data-ona-popup="${kind}"]`;

export { expect };
