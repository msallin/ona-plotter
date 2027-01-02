// Walks every page with a boat on a stubbed server and looks at what each one
// shows of it, presses every button of the chart's bar, and checks two pages
// on a phone. Never the Blazor error UI, never a page error. Details of each
// page are bUnit's.

import { test, expect } from './fixtures.js';
import { controllableStream, drawnCamera, fulfillJson, layoutWired, serveResources, waitForMapReady, watchNetwork } from './helpers.js';

// Relative paths, so they compose with BASE_URL's subpath. One for every @page
// of OnaPlotter/Components/Pages (scripts/__tests__/uiTests.test.mjs).
const ROUTES = ['', 'map', 'sailsteer', 'wind', 'history', 'stats', 'resources', 'paths', 'raw', 'settings',
    'help/colregs'];

const BOAT = { latitude: 43.2, longitude: -7.6 };
const DEPTH = 'environment.depth.belowTransducer';
const SCENE = [
    { path: 'navigation.position', value: BOAT },
    { path: 'navigation.speedOverGround', value: 3 },
    { path: 'navigation.courseOverGroundTrue', value: 0.8 },
    { path: 'navigation.headingTrue', value: 0.8 },
    { path: DEPTH, value: 12 },
    { path: 'environment.wind.angleApparent', value: 0.61 },
    { path: 'environment.wind.speedApparent', value: 7 },
    { path: 'environment.wind.angleTrueWater', value: 0.96 },
    { path: 'environment.wind.speedTrue', value: 6 },
];

/** Streams SCENE every second, so that nothing of it goes stale. Returns
 * `send(values)`, which sends others as well. */
async function streamScene(page) {
    const send = await controllableStream(page, SCENE);
    const timer = setInterval(() => send(SCENE), 1_000);
    page.once('close', () => clearInterval(timer));
    return send;
}

/** A quarter of an hour under way, as a History provider answers it. */
function passage() {
    const start = Date.now() - 3_600_000;
    return {
        context: 'vessels.self',
        values: [{ path: 'navigation.position', method: 'first' }, { path: 'navigation.speedOverGround', method: 'max' }],
        data: Array.from({ length: 30 }, (_, i) =>
            [new Date(start + i * 30_000).toISOString(), [BOAT.longitude, BOAT.latitude + i * 0.001], 3]),
    };
}

test('every page shows the boat it is given', async ({ page, pageErrors }) => {
    // Blazor's <NotFound> (App.razor) renders this for a path no @page binds,
    // with status 200, so a typo in ROUTES would pass without this.
    const notFound = page.locator('p[role="alert"]:has-text("nothing at this address")');
    await streamScene(page);
    await serveResources(page, { waypoints: { w1: {
        name: 'Anchorage',
        feature: { type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [BOAT.longitude, BOAT.latitude] } },
    } } });
    await page.route(/\/signalk\/v2\/api\/history\/values/, route => fulfillJson(route, 200, passage()));
    const network = watchNetwork(page);
    const seen = [];
    // The size of each page's title, of those that have one.
    const titles = {};

    /** A deep link, once the page before has nothing under way. */
    const load = async (route) => {
        await network.quiet();
        await page.goto(route);
        await waitForMapReady(page);
        await layoutWired(page);
    };
    const menu = (name) => page.locator('.sidebar').getByRole('link', { name, exact: true }).click();
    const shows = async (route, landmark) => {
        await landmark();
        await expect(notFound, `route '${route}' has no matching @page`).toHaveCount(0);
        await pageErrors.expectNone(`on '${route}'`);
        const title = page.locator('main h1');
        if (await title.count() > 0) titles[route] = await title.evaluate(h => getComputedStyle(h).fontSize);
        seen.push(route);
    };

    await load('map');
    await shows('map', () => expect(page.locator('.hud-stack-bl .hud-value').first()).toContainText('12.0'));

    await menu('Dashboard');
    await shows('', () => expect(page.locator('.card', { hasText: 'Depth' }).first()).toContainText('12.0'));

    await menu('SailSteer');
    await shows('sailsteer', () => expect(page.locator('.sailsteer-dial text', { hasText: '55°' })).toBeVisible());

    await menu('Wind');
    await shows('wind', () => expect(page.locator('.wind-hero-value')).toHaveText('13.6'));

    await menu('History');
    await waitForMapReady(page);
    await shows('history', async () => {
        await expect(page.locator('[data-ona-map] [data-ona-zoom-out]')).toHaveCount(1);
        const { zoom } = await drawnCamera(page);
        await page.locator('[data-ona-map] [data-ona-zoom-in]').click();
        await expect.poll(async () => (await drawnCamera(page)).zoom).toBeGreaterThan(zoom);
        await page.getByText('Table', { exact: true }).click();
        await expect(page.locator('.history-page tbody tr')).toHaveCount(1);
    });

    // Stats has the totals of the track, not the paths of the stream.
    await menu('Stats');
    await shows('stats', async () => {
        await page.getByRole('button', { name: 'Compute' }).click();
        await expect(page.locator('.card', { hasText: 'Peak speed' })).toContainText('5.8');
    });

    await load('settings');
    // The page's script finds a setting by the markup, and opens the "More"
    // that names it (pageHelpers.test.js has its rules).
    await shows('settings', async () => {
        await page.getByLabel('Find a setting').fill('mayara');
        await expect(page.locator('.settings-highlight')).toHaveCount(1);
        await expect(page.locator('.setting-more[aria-expanded="true"]')).toHaveCount(1);
    });

    // The tools without a menu entry of their own, from Settings.
    const tool = async (href) => {
        await page.getByRole('button', { name: 'Advanced' }).click();
        await page.locator(`a[href="${href}"]`).click();
    };
    await tool('raw');
    await shows('raw', () => expect(page.locator('.rawstream-row', { hasText: DEPTH }).first()).toContainText('12'));

    await menu('Settings');
    await tool('paths');
    await shows('paths', () => expect(page.locator('.paths-row', { has: page.getByText(DEPTH, { exact: true }) }))
        .toContainText('12.0 m'));

    await load('resources');
    await shows('resources', async () => {
        await page.getByRole('tab', { name: /Waypoints/ }).click();
        await expect(page.getByRole('cell', { name: 'Anchorage' })).toBeVisible();
    });

    // The app opens it in a tab of its own.
    await load('help/colregs');
    await shows('help/colregs', () => expect(page.getByRole('heading', { level: 1, name: /COLREGS/ })).toBeVisible());

    expect(seen.sort()).toEqual([...ROUTES].sort());
    // One size; History, SailSteer, the Dashboard and the chart show no title.
    expect(titles).toEqual(Object.fromEntries(
        ['wind', 'stats', 'resources', 'paths', 'raw', 'settings', 'help/colregs'].map(route => [route, '24px'])));
});

test('every button of the chart\'s bar does its work', async ({ page, pageErrors }) => {
    const send = await streamScene(page);
    await page.goto('map');
    await waitForMapReady(page);

    const bar = page.locator('.map-controls');
    const button = (label) => bar.locator('.ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: label }) });
    const menu = bar.locator('.ctrl-more-menu');
    const atBoat = async () => {
        const c = await drawnCamera(page);
        return Math.abs(c.latitude - BOAT.latitude) < 0.01 && Math.abs(c.longitude - BOAT.longitude) < 0.01;
    };
    const lookAway = async () => {
        await page.evaluate(([la, lo]) => window.__onaMap.setView(la + 1, lo + 1, 12), [BOAT.latitude, BOAT.longitude]);
        await expect.poll(atBoat).toBe(false);
    };
    // A button added to the bar needs its step here.
    await expect(bar.locator(':scope > .ctrl-btn .ctrl-lbl, :scope > .ctrl-more-wrap > .ctrl-btn .ctrl-lbl'))
        .toHaveText(['More', 'Follow', 'Centre', 'Anchor', 'MOB', 'Fit', 'Add', 'Measure', 'Layers']);

    await button('More').click();
    await expect(menu).toContainText('Night');
    await button('More').click();
    await expect(menu).toHaveCount(0);

    await button('Follow').click();
    await expect(button('Free')).toBeVisible();

    await lookAway();
    await button('Centre').click();
    await expect.poll(atBoat).toBe(true);

    // The boat has moved, so there is a track to fit.
    send([{ path: 'navigation.position', value: { latitude: BOAT.latitude + 0.002, longitude: BOAT.longitude } }]);
    await lookAway();
    await button('Fit').click();
    await expect.poll(atBoat).toBe(true);

    await button('Free').click();
    await expect(button('Follow')).toHaveClass(/\bactive\b/);

    const anchorPanel = page.locator('.anchor-edit-bar');
    await button('Anchor').click();
    await expect(anchorPanel).toContainText('Drop anchor');
    await anchorPanel.getByRole('button', { name: 'Close', exact: true }).click();
    await expect(anchorPanel).toHaveCount(0);

    await button('Add').click();
    await expect(menu).toContainText('Waypoint');
    await button('Add').click();
    await expect(menu).toHaveCount(0);

    await button('Measure').click();
    await expect(button('Measure')).toHaveClass(/\bactive\b/);
    await button('Measure').click();
    await expect(button('Measure')).not.toHaveClass(/\bactive\b/);

    await button('Layers').click();
    await expect(page.locator('.chart-panel')).toBeVisible();
    await button('Layers').click();
    await expect(page.locator('.chart-panel')).toHaveCount(0);

    // Raised with one tap, cleared with two.
    const mob = bar.locator('.ctrl-btn-mob');
    await mob.click();
    await expect(mob).toHaveClass(/\bactive\b/);
    await mob.click();
    await expect(mob).toContainText('Confirm?');
    await mob.click();
    await expect(mob).not.toHaveClass(/\bactive\b/);
    await pageErrors.expectNone('after the bar');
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
