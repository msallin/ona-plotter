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

import { test, expect } from './fixtures.js';
import {
    atEachViewport, expectWeather, layoutWired, mockCurrents, mockWeather, stubSelfDelta, waitForMapReady, watchNetwork, weatherForecast,
} from './helpers.js';

// The app's service worker controls the page from its second load on, and
// WebKit does not show a worker's requests to page.route.
test.use({ serviceWorkers: 'block' });

// Each test has a page and a mocked server of its own.
test.describe.configure({ mode: 'parallel' });

// One app start per device: its viewports share the touch, the text size and
// the state of the sidebar (a rail of icons under 1024 px) it starts with.
const DEVICES = [
    {
        // Touch with the mobile user agent, in either orientation.
        name: 'phone', touch: true, mobile: true,
        viewports: [
            { name: 'phone-375',         width: 375, height: 667 },
            { name: 'phone-390',         width: 390, height: 844 },
            { name: 'phone-412',         width: 412, height: 915 },
            { name: 'phone-landscape',   width: 844, height: 390 },
            { name: 'phone-promax-land', width: 932, height: 430 },
        ],
    },
    {
        name: 'iPad upright', touch: true, mobile: false,
        viewports: [
            { name: 'ipad-mini-portrait', width: 744, height: 1133 },
            { name: 'ipad-portrait',      width: 820, height: 1180 },
        ],
    },
    {
        name: 'iPad on its side', touch: true, mobile: false,
        viewports: [{ name: 'ipad-landscape', width: 1180, height: 820 }],
    },
    {
        name: 'notebook', touch: false, mobile: false,
        viewports: [
            { name: 'notebook-1366', width: 1366, height: 768 },
            { name: 'notebook-1920', width: 1920, height: 1080 },
        ],
    },
    {
        name: 'helm', touch: true, mobile: false,
        viewports: [
            { name: 'helm-1920', width: 1920, height: 1080 },
            { name: 'helm-2560', width: 2560, height: 1080 },
        ],
    },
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

async function expectOverlaysFit(page) {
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
}

async function expectTouchTargets(page) {
    const small = await page.evaluate(() => {
        const sel = '.map-controls .ctrl-btn, .chart-quick-chip, .harbor-chip, .top-row button, .hud-wx-card, '
            + '.forecast-bar-btn, .forecast-bar-slider';
        return [...document.querySelectorAll(sel)]
            .filter(el => el.offsetParent !== null)
            .map(el => ({ t: (el.textContent || el.getAttribute('aria-label') || '').trim(), r: el.getBoundingClientRect() }))
            .filter(x => x.r.width > 0 && (x.r.width < 44 || x.r.height < 44))
            .map(x => `${x.t} ${Math.round(x.r.width)}x${Math.round(x.r.height)}`);
    });
    expect(small, 'touch targets under 44 px').toEqual([]);
}

/** Opens the More menu, measures its rows and closes it again. */
async function expectTouchSizedMoreMenu(page) {
    const more = page.locator('.map-controls .ctrl-more-wrap > .ctrl-btn', { hasText: 'More' });
    const menu = page.locator('.ctrl-more-menu');
    await more.click();
    await expect(menu).toBeVisible();
    const small = await page.evaluate(() =>
        [...document.querySelectorAll('.ctrl-more-menu .ctrl-more-item')]
            .filter(el => el.offsetParent !== null)
            // Layout height: the menu's open animation scales
            // it, so a bounding box can read short mid-flight.
            .map(el => ({ t: el.textContent.trim(), h: el.offsetHeight }))
            .filter(x => x.h < 44)
            .map(x => `${x.t} ${x.h}`));
    expect(small, 'More rows under 44 px').toEqual([]);
    await more.click();
    await expect(menu).toBeHidden();
}

for (const { name, touch, mobile, viewports } of DEVICES) {
    test.describe(name, () => {
        const [{ width, height }] = viewports;
        test.use({ viewport: { width, height }, hasTouch: touch, isMobile: mobile });

        test(`chart overlays fit${touch ? ' and are touch-sized' : ''}`, async ({ page }) => {
            // A weather provider and a position, so the bottom-right
            // weather card is on the chart with a real forecast summary.
            // Both forecasts are on, for their time bar at its tallest: one
            // of them says what is wrong.
            await page.addInitScript(() => {
                localStorage.setItem('ona.windForecastVisible.v1', 'true');
                localStorage.setItem('ona.tidalCurrentVisible.v1', 'true');
            });
            await page.clock.install();
            await mockWeather(page, { forecast: weatherForecast(50) });
            await mockCurrents(page, null);
            await stubSelfDelta(page, [{ path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } }]);
            await page.goto('map');
            await waitForMapReady(page);

            await atEachViewport(page, viewports, async () => {
                await expectWeather(page, 'kn');
                await expect(page.locator('.forecast-bar-problem')).toBeVisible();
                await expectOverlaysFit(page);
                if (touch) {
                    await expectTouchTargets(page);
                    await expectTouchSizedMoreMenu(page);
                }
            });
        });
    });
}

test('leaving the chart mid-load never shows the error UI', async ({ page }) => {
    // Navigating away from /map before the chart has mounted must not
    // surface "Map container not found" in Blazor's error bar.
    const network = watchNetwork(page);
    await page.goto('map');
    await page.waitForFunction(() => window.Blazor?.navigateTo);
    // In-app navigation (not a reload), as a tap on the nav would do.
    await page.evaluate(() => window.Blazor.navigateTo('settings'));
    await expect(page.locator('h1', { hasText: 'Settings' })).toBeVisible();
    // The aborted map bootstrap settles after the new page renders;
    // give its pending interop call a round trip before asserting.
    await layoutWired(page);
    await network.quiet();
});

test.describe('phone navigation drawer', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });

    test('opens from the menu button, closes on backdrop and on navigation', async ({ page }) => {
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
    });
});
