// Layout matrix: the chart page on every device class the boat uses.
//
// Phones (portrait and landscape, Pro Max sizes included), iPad mini /
// portrait / landscape, notebooks and the 24" helm touchscreen. For
// each viewport the map's own overlays must:
//   - never overlap each other (HUD corner stacks, bottom-centre stack,
//     control bar, chart chip row),
//   - stay inside the map container (which clips with overflow:hidden,
//     so anything outside is silently unreachable),
//   - offer touch targets of at least 44 px on touch viewports,
//   - keep MOB visible in the control bar.
// A document-overflow check can't catch any of this: the clipping all
// happens inside the map container.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test layout-matrix.spec.js

import { test, expect } from '@playwright/test';
import { collectErrors, mockWeather, stubSelfDelta, waitForMapReady } from './helpers.js';

const VIEWPORTS = [
    { name: 'phone-375',           width: 375,  height: 667,  touch: true },
    { name: 'phone-390',           width: 390,  height: 844,  touch: true },
    { name: 'phone-412',           width: 412,  height: 915,  touch: true },
    { name: 'phone-landscape',     width: 844,  height: 390,  touch: true },
    { name: 'phone-promax-land',   width: 932,  height: 430,  touch: true },
    { name: 'ipad-mini-portrait',  width: 744,  height: 1133, touch: true },
    { name: 'ipad-portrait',       width: 820,  height: 1180, touch: true },
    { name: 'ipad-landscape',      width: 1180, height: 820,  touch: true },
    { name: 'notebook-1366',       width: 1366, height: 768,  touch: false },
    { name: 'notebook-1920',       width: 1920, height: 1080, touch: false },
    { name: 'helm-1920',           width: 1920, height: 1080, touch: true },
    { name: 'helm-2560',           width: 2560, height: 1080, touch: true },
];

// Overlays that must not overlap one another. Each selector may match
// nothing (a stack with no cards, no chips configured).
const OVERLAYS = [
    '.hud-stack-tl', '.hud-stack-tr', '.hud-stack-bl', '.hud-stack-br',
    '.hud-stack-bc', '.map-controls', '.chart-quick-bar',
];

// Collects border boxes (ignoring empty / hidden ones) inside the page.
async function boxes(page, selectors) {
    return page.evaluate((sels) => {
        const out = [];
        for (const sel of sels) {
            for (const el of document.querySelectorAll(sel)) {
                const r = el.getBoundingClientRect();
                if (r.width < 1 || r.height < 1) continue;
                if (getComputedStyle(el).visibility === 'hidden') continue;
                out.push({ sel, x: r.left, y: r.top, w: r.width, h: r.height });
            }
        }
        return out;
    }, selectors);
}

function intersects(a, b) {
    // 1 px tolerance for sub-pixel rounding on shared edges.
    return a.x + a.w > b.x + 1 && b.x + b.w > a.x + 1
        && a.y + a.h > b.y + 1 && b.y + b.h > a.y + 1;
}

for (const vp of VIEWPORTS) {
    test.describe(vp.name, () => {
        test.use({
            viewport: { width: vp.width, height: vp.height },
            hasTouch: vp.touch,
            // Phones in either orientation; tablets and the helm are
            // touch without the mobile user agent.
            isMobile: vp.touch && Math.min(vp.width, vp.height) < 500,
        });

        test(`chart overlays fit (${vp.width}x${vp.height})`, async ({ page }) => {
            const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
            // A weather provider and a position, so the bottom-right
            // weather card is on the chart with a real forecast summary.
            await mockWeather(page);
            await stubSelfDelta(page, [{ path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } }]);
            await page.goto('map');
            await waitForMapReady(page);
            await expect(page.locator('.hud-wx-summary')).toContainText('kn', { timeout: 25_000 });
            await assertBlazorErrorNotVisible();

            const map = (await boxes(page, ['.map-container']))[0];
            expect(map, 'map container rendered').toBeTruthy();

            const overlays = await boxes(page, OVERLAYS);
            for (const o of overlays) {
                expect(o.x >= map.x - 1 && o.y >= map.y - 1
                    && o.x + o.w <= map.x + map.w + 1 && o.y + o.h <= map.y + map.h + 1,
                    `${o.sel} lies inside the map`).toBe(true);
            }
            for (let i = 0; i < overlays.length; i++) {
                for (let j = i + 1; j < overlays.length; j++) {
                    const a = overlays[i], b = overlays[j];
                    expect(intersects(a, b), `${a.sel} overlaps ${b.sel}`).toBe(false);
                }
            }

            // MOB is one tap away on every device.
            await expect(page.locator('.map-controls .ctrl-btn-mob')).toBeVisible();

            if (vp.touch) {
                const small = await page.evaluate(() => {
                    const sel = '.map-controls .ctrl-btn, .chart-quick-chip, .harbor-chip, .top-row button, .hud-wx-card';
                    return [...document.querySelectorAll(sel)]
                        .filter(el => el.offsetParent !== null)
                        .map(el => ({ t: (el.textContent || el.getAttribute('aria-label') || '').trim(), r: el.getBoundingClientRect() }))
                        .filter(x => x.r.width > 0 && (x.r.width < 44 || x.r.height < 44))
                        .map(x => `${x.t} ${Math.round(x.r.width)}x${Math.round(x.r.height)}`);
                });
                expect(small, 'touch targets under 44 px').toEqual([]);
            }

            if (errors.length > 0) {
                throw new Error('Console errors:\n' + errors.join('\n'));
            }
        });

        if (vp.touch) {
            test(`More menu rows are touch-sized (${vp.width}x${vp.height})`, async ({ page }) => {
                await page.goto('map');
                await waitForMapReady(page);
                await page.locator('.map-controls .ctrl-more-wrap > .ctrl-btn', { hasText: 'More' }).click();
                await expect(page.locator('.ctrl-more-menu')).toBeVisible();
                const small = await page.evaluate(() =>
                    [...document.querySelectorAll('.ctrl-more-menu .ctrl-more-item')]
                        .filter(el => el.offsetParent !== null)
                        // Layout height: the menu's open animation scales
                        // it, so a bounding box can read short mid-flight.
                        .map(el => ({ t: el.textContent.trim(), h: el.offsetHeight }))
                        .filter(x => x.h < 44)
                        .map(x => `${x.t} ${x.h}`));
                expect(small, 'More rows under 44 px').toEqual([]);
            });
        }

        test(`Layers panel stays inside the map (${vp.width}x${vp.height})`, async ({ page }) => {
            await page.goto('map');
            await waitForMapReady(page);
            await page.locator('.map-controls .ctrl-btn', { hasText: 'Layers' }).click();
            const panel = page.locator('.chart-panel');
            await expect(panel).toBeVisible();
            const [m] = await boxes(page, ['.map-container']);
            const [p] = await boxes(page, ['.chart-panel']);
            expect(p.y >= m.y - 1 && p.y + p.h <= m.y + m.h + 1, 'panel height fits the map').toBe(true);
            expect(p.x >= m.x - 1 && p.x + p.w <= m.x + m.w + 1, 'panel width fits the map').toBe(true);
            // Never over the control bar: MOB stays one tap away.
            const [bar] = await boxes(page, ['.map-controls']);
            expect(intersects(p, bar), 'panel covers the control bar').toBe(false);
            // Docked right, it opens above the bottom-right HUD cards
            // (HDG, depth) instead of over them. A compact map's bottom
            // sheet covers the corners by design.
            if (m.w >= 720 && m.h >= 440) {
                for (const card of await boxes(page, ['.hud-stack-br .hud-card'])) {
                    expect(intersects(p, card), 'panel covers a bottom-right HUD card').toBe(false);
                }
            }
        });
    });
}

test('leaving the chart mid-load never shows the error UI', async ({ page }) => {
    // Navigating away from /map before Leaflet has mounted must not
    // surface "Map container not found" in Blazor's error bar.
    const { assertBlazorErrorNotVisible } = collectErrors(page);
    await page.goto('map');
    await page.waitForFunction(() => window.Blazor?.navigateTo);
    // In-app navigation (not a reload), as a tap on the nav would do.
    await page.evaluate(() => window.Blazor.navigateTo('settings'));
    await expect(page.locator('h1', { hasText: 'Settings' })).toBeVisible();
    // The aborted map bootstrap settles after the new page renders;
    // give its pending interop call a round trip before asserting.
    await page.waitForLoadState('networkidle');
    await assertBlazorErrorNotVisible();
});

test.describe('phone navigation drawer', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

    test('opens from the menu button, closes on backdrop and on navigation', async ({ page }) => {
        const { assertBlazorErrorNotVisible } = collectErrors(page);
        await page.goto('map');
        await waitForMapReady(page);
        const menu = page.locator('.top-row .topbar-menu-btn');
        const drawer = page.locator('.sidebar');

        await expect(drawer).toBeHidden();
        await menu.click();
        await expect(drawer).toBeVisible();
        // Links show their labels and are full touch targets.
        await expect(page.locator('.sidebar .nav-label').first()).toBeVisible();
        const small = await page.evaluate(() =>
            [...document.querySelectorAll('.sidebar .nav-link')]
                .filter(el => el.offsetParent !== null)
                .filter(el => el.offsetHeight < 44)
                .map(el => el.textContent.trim()));
        expect(small, 'drawer links under 44 px').toEqual([]);

        // Tap the dimmed chart to the right of the drawer.
        await page.locator('.nav-drawer-backdrop').click({ position: { x: 370, y: 400 } });
        await expect(drawer).toBeHidden();

        await menu.click();
        await page.locator('.sidebar .nav-link[href="settings"]').click();
        await expect(page.locator('h1', { hasText: 'Settings' })).toBeVisible();
        await expect(drawer).toBeHidden();
        await assertBlazorErrorNotVisible();
    });
});
