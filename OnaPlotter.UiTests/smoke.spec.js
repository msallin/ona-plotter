// Basic smoke test: walk every page, open every top-level panel, and
// assert the Blazor error UI never shows and no page errors surface.

import { test, expect } from './fixtures.js';
import { layoutWired, waitForMapReady, watchNetwork } from './helpers.js';

// Relative paths so they compose with BASE_URL's subpath
// (e.g. https://openplotter.local/signalk-onaplotter/). Mirrors every
// @page in OnaPlotter/Components/Pages - when a page is added or
// renamed, this list updates so the smoke test exercises it.
const ROUTES = ['', 'map', 'sailsteer', 'wind', 'history', 'stats', 'resources', 'paths', 'raw', 'settings',
    'help/colregs'];

test('every top-level page renders without crashing', async ({ page, pageErrors }) => {
    // Each route is waited out until its network is quiet; WebKit needs
    // more than the 60 s default.
    test.setTimeout(180_000);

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
        await pageErrors.expectNone(`on '${route || '/'}'`);
        expect(await notFound.count(),
            `route '${route || "/"}' has no matching @page binding`).toBe(0);
    }
});

test('map control bar buttons all click without crashing', async ({ page, pageErrors }) => {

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
        await pageErrors.expectNone(`after '${target.label}'`);
    }
    expect(clicked.size).toBeGreaterThan(5);
});

test.describe('Pages on a phone', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true });

    test('every path takes the whole width of its table, under no column header', async ({ page }) => {
        await page.goto('paths');
        const table = page.locator('.paths-table').first();
        await expect(table).toBeVisible();
        await expect(table.locator('.paths-row-header')).toBeHidden();
        const narrowest = await table.evaluate(el => Math.min(
            ...[...el.querySelectorAll('.paths-row:not(.paths-row-header)')].map(row => row.getBoundingClientRect().width)));
        expect(narrowest).toBeGreaterThan((await table.boundingBox()).width - 4);
    });

    test('the Dashboard tiles read at the compact size', async ({ page }) => {
        await page.goto('');
        // Closed on a phone, once the page has measured it, and built only
        // while open.
        const wind = page.locator('.dashboard-section', { hasText: 'Wind' }).first();
        await expect(wind).not.toHaveAttribute('open');
        await wind.locator('summary').click();
        // WebKit computes 19.200001px.
        await expect(page.locator('.card .display-6').first()).toHaveCSS('font-size', /^19\.2\d*px$/);
    });
});
