// The `test` every spec imports: Playwright's, with preserved WebGL buffers
// on WebKit. A test fails on an error of its page, and after each test the
// MOBs its page raised come off the server.

import { test as base, expect } from '@playwright/test';
import { POPUP } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { watchRaisedMobs } from './helpers.js';
import { watchPageErrors } from './pageErrors.js';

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
    page: async ({ page, browserName }, use) => {
        if (browserName === 'webkit') await preserveDrawingBuffers(page);
        const clearRaisedMobs = watchRaisedMobs(page);
        await use(page);
        await clearRaisedMobs();
    },

    /** Checks every test's page at its end. A test that provokes errors
     * allows them (`pageErrors.allow`); one that loads several pages also
     * checks in between, as a load takes the error bar away. */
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

/** Why most of the *-gl specs are. */
export const SHORT_RUN = 'to keep the run short; other specs draw on WebKit too';

// The popup selector (README "DOM hooks"); the kinds come from
// domHookKinds.js, the spelling the app uses.
export { POPUP };
export const popup = kind => `[data-ona-popup="${kind}"]`;

export { expect };
