// Basic smoke test: walk every page, open every top-level panel, and
// assert the Blazor error UI never shows and no page errors surface.

import { test, expect, SLOW_CLIENT_CORES } from './fixtures.js';
import { collectErrors, layoutWired, waitForMapReady, watchNetwork } from './helpers.js';

// Leaflet as a Pi runs it, its lines on a canvas.
test.use({ leafletCores: SLOW_CLIENT_CORES });

// Relative paths so they compose with BASE_URL's subpath
// (e.g. https://openplotter.local/signalk-onaplotter/). Mirrors every
// @page in OnaPlotter/Components/Pages - when a page is added or
// renamed, this list updates so the smoke test exercises it.
const ROUTES = ['', 'map', 'sailsteer', 'wind', 'history', 'resources', 'paths', 'raw', 'settings'];

test('every top-level page renders without crashing', async ({ page }) => {
    // Nine routes, each waited out until its network is quiet; WebKit
    // needs more than the 60 s default.
    test.setTimeout(150_000);
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);

    // Blazor's <NotFound> template (App.razor) renders this exact phrase
    // inside a [role=alert] paragraph for any path with no @page binding.
    // It's a SPA, so a typo in ROUTES would otherwise navigate cleanly
    // (status 200 from index.html) and the test would pass silently -
    // exactly how 'gauges' slipped past for several CI runs. Guard
    // against that by asserting the NotFound paragraph never renders.
    const notFound = page.locator('p[role="alert"]:has-text("nothing at this address")');

    const network = watchNetwork(page);
    for (const route of ROUTES) {
        await page.goto(route);
        await waitForMapReady(page);
        // An error of the page's async start (its REST fetches, module
        // imports) shows before the next route replaces the page, which
        // would also fail the imports under way.
        await layoutWired(page);
        await network.quiet();
        await assertBlazorErrorNotVisible();
        expect(await notFound.count(),
            `route '${route || "/"}' has no matching @page binding`).toBe(0);
    }

    if (errors.length > 0) {
        throw new Error('Console errors during navigation:\n' + errors.join('\n'));
    }
});

test('map control bar buttons all click without crashing', async ({ page }) => {
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);

    await page.goto('map');
    await waitForMapReady(page);

    // Re-fetch buttons every iteration; some clicks (e.g. Route) remove
    // themselves from the control bar when toggled, which invalidates any
    // captured ElementHandle from .all(). Keep a visited-text set so we
    // don't infinite-loop on sticky toggles.
    const clicked = new Set();
    for (let guard = 0; guard < 30; guard++) {
        const buttons = await page.locator('.map-controls .ctrl-btn').all();
        const next = await Promise.all(buttons.map(async (b) => ({
            handle: b,
            label: ((await b.textContent()) ?? '').trim()
        })));
        const target = next.find(b => !clicked.has(b.label));
        if (!target) break;
        clicked.add(target.label);

        await target.handle.click({ timeout: 3000 }).catch(() => {});
        await page.waitForTimeout(200);
        await assertBlazorErrorNotVisible();
    }
    expect(clicked.size).toBeGreaterThan(5);

    if (errors.length > 0) {
        throw new Error('Console errors clicking control bar:\n' + errors.join('\n'));
    }
});

test('layers panel open/close does not crash', async ({ page }) => {
    const { assertBlazorErrorNotVisible } = collectErrors(page);

    await page.goto('map');
    await waitForMapReady(page);

    const layersBtn = page.locator('.ctrl-btn:has-text("Layers")');
    await layersBtn.click();
    await page.waitForTimeout(250);
    await assertBlazorErrorNotVisible();

    // Close again.
    await layersBtn.click();
    await page.waitForTimeout(250);
    await assertBlazorErrorNotVisible();
});
