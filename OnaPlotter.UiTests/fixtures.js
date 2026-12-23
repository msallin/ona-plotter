// The `test` every spec imports: Playwright's, with the chart engine
// under test picked by MAP_ENGINE (ci.yml runs one leg per engine).
//
// MAP_ENGINE=gl adds ?mapEngine=gl to every page.goto (mapEngine.js).
// Unset, the app boots the persisted engine, as a helm's would. The
// app's own navigations (a link to Chart) carry no override, so a spec
// that leaves the Map page and comes back runs the persisted engine
// there.
//
// After each test the MOBs its page raised come off the server.

import { test as base, expect } from '@playwright/test';
import { ENGINE, FEATURE, POPUP } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { resolveMapEngine, expectedEngine, withMapEngine } from './mapEngine.js';
import { watchRaisedMobs } from './helpers.js';

export const MAP_ENGINE = resolveMapEngine(process.env.MAP_ENGINE);

/** data-ona-map value of the engine under test ("leaflet" when unset). */
export const EXPECTED_ENGINE = expectedEngine(MAP_ENGINE);

/**
 * Playwright's WebKit on Linux shows a WebGL canvas one frame late, on any
 * page, unless its drawing buffer is preserved. Engine A draws only on a
 * change, so a screenshot would lack the last one.
 */
const preserveDrawingBuffers = (page) => page.addInitScript(() => {
    const getContext = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (type, attributes) {
        return getContext.call(this, type, type === 'webgl2' ? { ...attributes, preserveDrawingBuffer: true } : attributes);
    };
});

/**
 * On SLOW_CLIENT_CORES or fewer the app takes the browser for a slow client,
 * and Leaflet draws its lines on a canvas, where a spec finds no element
 * (README "DOM hooks").
 */
const FAST_CLIENT_CORES = 8;
export const SLOW_CLIENT_CORES = 4;

const reportCores = (context, cores) => context.addInitScript((count) =>
    Object.defineProperty(Navigator.prototype, 'hardwareConcurrency', { get: () => count }), cores);

export const test = base.extend({
    /** Cores the app sees on Leaflet; null leaves the machine's own. */
    leafletCores: [FAST_CLIENT_CORES, { option: true }],
    page: async ({ page, baseURL, browserName, leafletCores }, use) => {
        if (browserName === 'webkit') await preserveDrawingBuffers(page);
        if (leafletCores && EXPECTED_ENGINE === ENGINE.leaflet) await reportCores(page.context(), leafletCores);
        if (MAP_ENGINE) {
            const goto = page.goto.bind(page);
            page.goto = (url, options) => goto(withMapEngine(url, baseURL, MAP_ENGINE), options);
        }
        const clearRaisedMobs = watchRaisedMobs(page);
        await use(page);
        await clearRaisedMobs();
    },
});

/**
 * Skips the calling describe block or test on any engine but Leaflet,
 * saying why: specs that drive leafletInterop.js, or that find a map
 * feature by its own DOM element, which an engine drawing on a canvas
 * does not have (README "DOM hooks").
 */
export function leafletOnly(why) {
    test.skip(EXPECTED_ENGINE !== ENGINE.leaflet, `Leaflet only: ${why}`);
}

/** Skips the calling describe block or test on any browser but Chromium, saying why. */
export function chromiumOnly(browserName, why) {
    test.skip(browserName !== 'chromium', `Chromium only: ${why}`);
}

/** Why most of the *-gl specs are. */
export const SHORT_GL_RUN = 'to keep the GL run short; the specs of both engines draw on WebKit too';

// The DOM hook selectors (README "DOM hooks"); kinds come from
// domHookKinds.js, the spelling the layer modules use.
//   feature(FEATURE.aisTarget) -> '[data-ona-feature="ais-target"]'
export { FEATURE, POPUP };
export const feature = kind => `[data-ona-feature="${kind}"]`;
export const popup = kind => `[data-ona-popup="${kind}"]`;

export { expect };
