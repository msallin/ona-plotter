// The pages beside the chart, and the dialogs, panels and edit bars over it, on
// touch screens from a small phone to the helm's: every control is at least
// 44 px each way, no page is wider than its screen, and History's controls stay
// on its map, clear of the map's credit. A checkbox or radio is tapped on its
// label too, so the two count as one target.
// layout-matrix.spec.js measures the chart's own controls.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test page-targets.spec.js

import { test, expect } from './fixtures.js';
import {
    controllableStream, fulfillJson, resizeTo, serveResources, twoFrames, waitForMapReady,
} from './helpers.js';
import { solidPng } from './chartPixels.js';
import { toggleLayers } from './editScene.js';

const VIEWPORTS = [
    { name: 'phone', width: 390, height: 844 },
    { name: 'small phone', width: 320, height: 568 },
    { name: 'landscape phone', width: 667, height: 375 },
    { name: 'wide phone', width: 844, height: 390 },
    { name: 'iPad', width: 820, height: 1180 },
    { name: 'helm', width: 1920, height: 1080 },
];

const BOAT = { latitude: 54.36, longitude: 10.16 };

const line = { type: 'LineString', coordinates: [[10.1, 54.3], [10.2, 54.4]] };
const point = { type: 'Point', coordinates: [10.16, 54.36] };
const RESOURCES = {
    routes: { r1: { name: 'Round the island', feature: { type: 'Feature', properties: {}, geometry: line } } },
    waypoints: { w1: { name: 'Anchorage', feature: { type: 'Feature', properties: {}, geometry: point } } },
    notes: {},
    regions: {},
};
const CHARTS = { sea: { identifier: 'sea', name: 'Sea chart', format: 'png', tilemapUrl: '/charts/sea/{z}/{x}/{y}' } };
// Two, for the picker of the radar card.
const RADARS = {
    version: '3.4.0',
    radars: {
        bow: { name: 'Bow radar', status: 'transmit', range: 1852 },
        mast: { name: 'Mast radar', status: 'standby', range: 926 },
    },
};

// Ten minutes under way, as the History API answers.
function track() {
    const start = Date.now() - 3_600_000;
    return {
        context: 'vessels.self',
        range: { from: new Date(start).toISOString(), to: new Date(start + 600_000).toISOString() },
        values: [{ path: 'navigation.position', method: 'first' }, { path: 'navigation.speedOverGround', method: 'average' }],
        data: Array.from({ length: 20 }, (_, i) => [new Date(start + i * 30_000).toISOString(), [10.16 + i * 0.002, 54.36], 3]),
    };
}

/** "Refresh 61x38" of every control under `root` that is smaller than 44 px,
 * and how many were measured. A link within a line of text is none. */
function measure(root) {
    const CONTROLS = 'a[href], button, input, select, textarea, summary, label.map-btn:not([for]), [role="button"], [role="tab"], '
        + '.path-chip, .rawstream-row';
    const small = [];
    let count = 0;
    for (const el of root.querySelectorAll(CONTROLS)) {
        if (el.matches('input[type="hidden"], input[type="file"]')) continue;
        if (el.matches('a') && getComputedStyle(el).display === 'inline') continue;
        const label = el.matches('input[type="checkbox"], input[type="radio"]') ? el.labels[0] : null;
        if (!(label ?? el).checkVisibility({ visibilityProperty: true })) continue;
        // A slider that leaves its track to the scrolling takes the finger on its
        // thumb alone: that has to be 44 px, which only a hit test can tell.
        if (el.matches('input[type="range"]') && getComputedStyle(el).pointerEvents === 'none') {
            el.scrollIntoView({ block: 'center' });
            const r = el.getBoundingClientRect();
            const min = Number(el.min || 0);
            const share = (el.valueAsNumber - min) / (Number(el.max || 100) - min);
            const x = r.left + 22 + share * (r.width - 44), y = r.top + r.height / 2;
            count++;
            if (![[-21, 0], [21, 0], [0, -21], [0, 21]].every(([dx, dy]) => document.elementFromPoint(x + dx, y + dy) === el)) {
                small.push(`thumb of "${el.ariaLabel || el.className}"`);
            }
            continue;
        }
        // A segment of a segmented control draws no radio: its label is all there is.
        const boxes = [el, label].filter(e => e && getComputedStyle(e).pointerEvents !== 'none')
            .map(e => e.getBoundingClientRect()).filter(r => r.width > 1 && r.height > 1);
        if (boxes.length === 0) continue;
        const width = Math.max(...boxes.map(r => r.right)) - Math.min(...boxes.map(r => r.left));
        const height = Math.max(...boxes.map(r => r.bottom)) - Math.min(...boxes.map(r => r.top));
        count++;
        if (Math.round(width) < 44 || Math.round(height) < 44) {
            const name = (label ?? el).textContent.trim().slice(0, 30) || el.ariaLabel || el.id || el.className;
            small.push(`${el.tagName.toLowerCase()} "${name}" ${Math.round(width)}x${Math.round(height)}`);
        }
    }
    return { count, small };
}

/** The controls under `selector` are big enough on every screen, and `also`
 * holds there. */
async function expectTargets(page, selector, atLeast, also = async () => {}) {
    for (const viewport of VIEWPORTS) {
        await resizeTo(page, viewport);
        const at = `${selector} at ${viewport.name}`;
        // A dialog that pops up is measured at its full size.
        await page.evaluate(() => Promise.all(document.getAnimations()
            .filter(a => a.effect.getComputedTiming().endTime < Infinity).map(a => a.finished.catch(() => {}))));
        const { count, small } = await page.locator(selector).evaluate(measure);
        expect.soft(small, `${at}: controls under 44 px`).toEqual([]);
        expect.soft(count, `${at}: controls measured`).toBeGreaterThanOrEqual(atLeast);
        await also(at);
    }
}

/** A finger on a Layers slider's track, away from the thumb, sets nothing: a
 * swipe that starts there scrolls the panel. The thumb still drags. */
async function expectSliderLeftToScrolling(page) {
    const slider = page.locator('.chart-panel input[type="range"]').first();
    await slider.scrollIntoViewIfNeeded();
    const box = await slider.boundingBox();
    const before = await slider.inputValue();
    const share = await slider.evaluate(e => (e.valueAsNumber - Number(e.min || 0)) / (Number(e.max || 100) - Number(e.min || 0)));
    const y = box.y + box.height / 2;
    const thumb = box.x + 22 + share * (box.width - 44);
    const track = share > 0.5 ? box.x + 10 : box.x + box.width - 10;
    await page.touchscreen.tap(track, y);
    expect(await slider.inputValue(), 'after a tap on the track').toBe(before);
    await page.mouse.move(thumb, y);
    await page.mouse.down();
    await page.mouse.move(track, y, { steps: 5 });
    await page.mouse.up();
    expect(await slider.inputValue(), 'after a drag of the thumb').not.toBe(before);
}

// Within the running app: a reload would start it anew for every page.
const open = (page, path) => page.evaluate(to => window.Blazor.navigateTo(to), path);

/** As expectTargets for a whole page, which nothing pushes sideways. */
const expectPage = (page, atLeast, also = async () => {}) => expectTargets(page, 'main > article', atLeast, async at => {
    const overflow = await page.evaluate(() => [document.documentElement, document.querySelector('main > article')]
        .map(el => el.scrollWidth - el.clientWidth));
    expect.soft(overflow, `${at}: wider than the screen by [document, page] px`).toEqual([0, 0]);
    await also(at);
});

/** History's controls over the map are all on it, none under the top bars. With
 * the chart list open they may scroll, and then the row that shuts it is on the
 * map. */
async function expectHistoryControlsInView(page, at, { listOpen = false } = {}) {
    await twoFrames(page);
    const outside = await page.evaluate(only => {
        const body = document.querySelector('.history-body').getBoundingClientRect();
        document.querySelector('.history-controls').scrollTop = 0;
        return [...document.querySelectorAll(only)]
            .filter(e => e.checkVisibility())
            .map(e => [e.textContent.trim() || e.ariaLabel, e.getBoundingClientRect()])
            .filter(([, r]) => r.top < body.top - 0.5 || r.bottom > body.bottom + 0.5)
            .map(([name, r]) => `${name} ${Math.round(r.top - body.top)}..${Math.round(r.bottom - body.top)} of ${Math.round(body.height)}`);
    }, listOpen ? '.history-controls, .history-controls > div:first-child button' : '.history-controls :is(button, input, select, label)');
    expect.soft(outside, `${at}: history controls outside the map`).toEqual([]);
    // The credit is the map's licence: nothing lies on it.
    const covered = await page.evaluate(() => {
        const credit = document.querySelector('.history-body [data-ona-attribution]').getBoundingClientRect();
        const controls = document.querySelector('.history-controls').getBoundingClientRect();
        const width = Math.min(credit.right, controls.right) - Math.max(credit.left, controls.left);
        const height = Math.min(credit.bottom, controls.bottom) - Math.max(credit.top, controls.top);
        return { shown: credit.width > 0 && credit.height > 0, covered: width > 0 && height > 0 ? `${width}x${height}` : '' };
    });
    expect.soft(covered, `${at}: the map's credit under the controls`).toEqual({ shown: true, covered: '' });
}

test.use({ viewport: VIEWPORTS[0], hasTouch: true });

test('the controls of the pages beside the chart are touch-sized', async ({ page }) => {
    // Every page at six sizes.
    test.setTimeout(150_000);
    // The settings that show the most fields.
    await page.addInitScript(() => {
        localStorage.setItem('ona.cpaSailingArea.v1', 'custom');
        localStorage.setItem('ona.standaloneMode.v1', 'true');
    });
    await serveResources(page, RESOURCES);
    await page.route(/\/signalk\/v[12]\/api\/resources\/charts$/, route => fulfillJson(route, 200, CHARTS));
    await page.route(/\/signalk\/v2\/api\/history\/values.*/, route => fulfillJson(route, 200, track()));
    // Rows for the raw stream and the path list.
    const send = await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);

    await page.goto('settings');
    await expect(page.locator('#cpa-warn-nm')).toBeVisible();
    await expectPage(page, 110);

    await open(page, 'wind');
    await page.getByTitle("What's in the rose / chips / charts?").click();
    await expectPage(page, 4);

    await open(page, 'sailsteer');
    await expectPage(page, 1);
    await open(page, 'paths');
    await expect(page.locator('.paths-row:not(.paths-row-header)').first()).toBeVisible();
    await expectPage(page, 1);

    await open(page, 'history');
    await expect(page.locator('.history-scrub')).toBeVisible({ timeout: 30_000 });
    // The list of charts holds those in view: its button comes with the map.
    await page.getByRole('button', { name: /^Charts/ }).click();
    await expectPage(page, 20, async at => {
        await expect(page.locator('.history-charts-item', { hasText: 'Sea chart' }), at).toBeVisible();
        await expectHistoryControlsInView(page, at, { listOpen: true });
    });
    await page.getByRole('button', { name: /^Charts/ }).click();
    await expectPage(page, 10, at => expectHistoryControlsInView(page, at));
    await page.getByText('Table', { exact: true }).click();
    await expect(page.locator('.history-trip-table')).toBeVisible();
    await expectPage(page, 10);
    await page.locator('.history-trip-row td').first().click();
    await expectTargets(page, '.history-trip-detail', 5);
    // The format, then the fields of the GPX.
    await page.locator('.history-trip-detail').getByRole('button', { name: /Export/ }).click();
    await expectTargets(page, '.confirm-dialog', 3);
    await page.getByRole('alertdialog').getByRole('button', { name: 'GPX' }).click();
    await expect(page.getByRole('checkbox', { name: 'Depth' })).toBeVisible();
    await expectTargets(page, '.confirm-dialog', 5);
    await page.getByRole('alertdialog').getByRole('button', { name: 'Cancel' }).click();
    await page.getByText('Map', { exact: true }).click();
    await page.getByLabel('Window mode').selectOption('custom');
    await expectPage(page, 22, at => expectHistoryControlsInView(page, at));

    await open(page, 'stats');
    await expect(page.locator('#stats-resolution')).toBeVisible();
    await expectPage(page, 4);

    await open(page, 'resources');
    await expect(page.getByText('Round the island')).toBeVisible();
    await expectPage(page, 10);
    await page.getByRole('button', { name: 'Export', exact: true }).click();
    await expectTargets(page, '.confirm-dialog', 3);
    await page.getByRole('alertdialog').getByRole('button', { name: 'Cancel' }).click();
    await page.getByRole('tab', { name: /Waypoints/ }).click();
    await page.getByRole('button', { name: 'Edit', exact: true }).click();
    await expectTargets(page, '.confirm-dialog', 3);
    await page.getByRole('alertdialog').getByRole('button', { name: 'Cancel' }).click();

    await open(page, 'raw');
    await page.getByText('Path filter').click();
    await expect(page.locator('.path-chip').first()).toBeVisible();
    send([{ path: 'environment.depth.belowTransducer', value: 4.2 }]);
    await expect(page.locator('.rawstream-row').first()).toBeVisible();
    await page.locator('.rawstream-row').first().press('Enter');
    await expect(page.locator('.rawstream-row').first()).toHaveAttribute('aria-expanded', 'true');
    await expectPage(page, 80);
});

test('the dialogs, panels and edit bars of the chart are touch-sized', async ({ page }) => {
    test.setTimeout(150_000);
    await page.addInitScript(() => localStorage.setItem('ona.showRadarHud.v1', 'true'));
    const tile = solidPng([24, 40, 56]);
    await page.route(/tile\.open(streetmap|seamap)\.org\//, route =>
        route.fulfill({ status: 200, contentType: 'image/png', headers: { 'access-control-allow-origin': '*' }, body: tile }));
    await page.route(/\/signalk\/v2\/api\/vessels\/self\/radars(\/.*)?$/, route =>
        /radars\/?$/.test(new URL(route.request().url()).pathname) ? fulfillJson(route, 200, RADARS) : fulfillJson(route, 404, {}));
    await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
    await page.goto('map');
    await waitForMapReady(page);

    await expect(page.locator('.radar-hud-picker')).toBeVisible();
    await expectTargets(page, '.radar-hud-panel', 4);

    await resizeTo(page, VIEWPORTS[0]);
    await toggleLayers(page);
    const charts = page.locator('.chart-panel .section-toggle', { hasText: 'Charts' });
    if (await charts.getAttribute('aria-expanded') !== 'true') await charts.click();
    await expect(page.locator('.chart-panel input[type="range"]').first()).toBeVisible();
    await expectTargets(page, '.chart-panel', 22);
    await expectSliderLeftToScrolling(page);
    await resizeTo(page, VIEWPORTS[0]);
    await toggleLayers(page);

    // A phone's bar folds the button away.
    await resizeTo(page, VIEWPORTS.at(-1));
    await page.locator('.ctrl-btn[title^="Drop anchor"]').click();
    await expectTargets(page, '.anchor-edit-bar', 2);
    await resizeTo(page, VIEWPORTS[0]);
    await page.locator('.anchor-edit-bar').getByRole('button', { name: /Cancel|Close/ }).click();

    const chart = page.locator('[data-ona-map] canvas');
    const choose = async item => {
        await resizeTo(page, VIEWPORTS[0]);
        const box = await chart.boundingBox();
        // Between the cards of the corners.
        await page.mouse.click(box.x + box.width / 2, box.y + box.height * 0.4, { button: 'right' });
        await page.locator('.ctx-menu-item', { hasText: item }).click();
    };
    const dialog = page.locator('.waypoint-dialog');
    const cancel = () => dialog.getByRole('button', { name: 'Cancel' }).click();

    for (const [item, atLeast] of [['Add waypoint', 10], ['Add note', 4], ['Add region', 12]]) {
        await choose(item);
        await expectTargets(page, '.waypoint-dialog', atLeast);
        await cancel();
        await expect(dialog).toHaveCount(0);
    }

    await choose('Add region');
    await dialog.getByText('Polygon', { exact: true }).click();
    await dialog.getByRole('button', { name: 'Start drawing' }).click();
    const bar = page.locator('.route-edit-bar');
    await expectTargets(page, '.route-edit-bar', 5);
    await bar.getByRole('button', { name: 'Cancel' }).click();

    await choose('Add route');
    await expectTargets(page, '.route-edit-bar', 6);
});

for (const sidebar of ['folded', 'open']) test(`every action of a resource is in reach on a phone and a tablet, the sidebar ${sidebar}`, async ({ page }) => {
    await page.addInitScript(folded => localStorage.setItem('ona.sidebarCollapsed.v1', folded), String(sidebar === 'folded'));
    const name = 'Anchorage north of the island with the long name';
    const word = name.replaceAll(' ', '_');
    const description = 'Good holding in sand, open to the north west. '.repeat(4).trim();
    const area = { type: 'Polygon', coordinates: [[[10.1, 54.3], [10.2, 54.3], [10.2, 54.4], [10.1, 54.3]]] };
    const feature = geometry => ({ type: 'Feature', properties: {}, geometry });
    // One of each with a name that wraps, and one with a name that is one word.
    const two = make => ({ a1: make(name), b1: make(word) });
    await serveResources(page, {
        routes: two(n => ({ name: n, feature: feature(line) })),
        waypoints: two(n => ({ name: n, feature: feature(point) })),
        notes: two(n => ({ title: n, description, position: BOAT })),
        regions: two(n => ({ name: n, description, feature: feature(area) })),
    });
    await page.goto('resources');
    // And either side of where a table's rows become cards.
    const tablets = [
        { name: '601 px', width: 601, height: 900 }, { name: '768 px', width: 768, height: 1024 },
        { name: 'iPad held sideways', width: 1024, height: 768 },
    ];
    for (const viewport of [...VIEWPORTS, ...tablets]) {
        await resizeTo(page, viewport);
        for (const tab of ['Routes', 'Waypoints', 'Notes', 'Regions']) {
            await page.locator('.resources-tabs .nav-link', { hasText: tab }).click();
            const table = page.locator('.resources-body .table-responsive').first();
            const buttons = table.locator('tbody button');
            await expect(table.getByRole('button', { name: 'Delete' })).toHaveCount(2);
            await buttons.last().scrollIntoViewIfNeeded();
            const at = `${tab} at ${viewport.name}`;
            expect.soft(await table.evaluate(el => el.scrollWidth - el.clientWidth), `${at}: the table scrolls sideways by px`).toBe(0);
            const outside = await buttons.evaluateAll((all, width) => all.map(b => [b.textContent.trim(), b.getBoundingClientRect()])
                .filter(([, r]) => r.left < 0 || r.right > width)
                .map(([text, r]) => `${text} at ${Math.round(r.left)}..${Math.round(r.right)} px`), viewport.width);
            expect.soft(outside, `${at}: actions off the screen`).toEqual([]);
            if (viewport.width >= 768 && ['Routes', 'Waypoints'].includes(tab)) {
                const lines = await table.locator('tbody .item-actions').evaluateAll(all =>
                    all.map(row => new Set([...row.querySelectorAll('button')].map(b => Math.round(b.getBoundingClientRect().top))).size));
                expect.soft(lines, `${at}: lines the actions take`).toEqual([1, 1]);
            }
        }
    }
});

test('the Dashboard shows a position whole beside the menu of a tablet', async ({ page }) => {
    await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
    await resizeTo(page, { width: 820, height: 1180 });
    await page.goto('');
    const lines = page.locator('.dash-position');
    await expect(lines.first()).toContainText('54');
    const cut = await lines.evaluateAll(els => els.map(e => e.scrollWidth - e.closest('.card-body').clientWidth)
        .filter(px => px > 0));
    expect(cut, 'position wider than its card by px').toEqual([]);
});
