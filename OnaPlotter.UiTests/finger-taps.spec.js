// A finger on what answers a click and is no button, link or field: beside a
// dialog or a menu, on a row, on a HUD card. WebKit makes a click of a tap only
// for an element that has a handler of its own or takes the focus; Blazor's
// handlers are on the document. What does neither has an empty `onmousedown`
// (Backdrop.razor).
//
// No SignalK server: the stream, the resources and the trip are the test's own.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test finger-taps.spec.js --project webkit

import { test, expect, popup, POPUP } from './fixtures.js';
import { blockBaseTiles, expectWeather, mockWeather, serveResources, stopFollowing, tapUntilOpen, waitForMapReady } from './helpers.js';
import { openLayersAt, toast } from './editScene.js';
import { STREAM, fulfillJson } from './serverModes.js';

test.use({ viewport: { width: 1180, height: 820 }, hasTouch: true });
test.skip(({ browserName }) => browserName !== 'webkit', 'WebKit only: the others make a click of every tap');

// What a tap does comes at once; a toast would go by itself a little later.
const AT_ONCE = { timeout: 4_000 };

const BOAT = { latitude: 43.2, longitude: -7.6 };
const VESSEL = { urn: 'urn:mrn:imo:mmsi:211999990', name: 'NORTHERN LIGHT', latitude: 43.206, longitude: -7.6 };
const NORTH = 0, SOUTH = Math.PI;
const PIN = { path: 'navigation.anchor.position', value: { latitude: 43.2001, longitude: -7.6 } };

/** Serves the own boat on its way north and a vessel ahead of it on `course`,
 * every second. Returns `send`, for more path/value pairs of the own boat. */
async function serveBoats(page, course = NORTH) {
    let socket = null;
    const send = (context, values) => socket.send(JSON.stringify({
        context, updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values }],
    }));
    const underWay = ({ latitude, longitude }, cog) => [
        { path: 'navigation.position', value: { latitude, longitude } },
        { path: 'navigation.speedOverGround', value: 4 },
        { path: 'navigation.courseOverGroundTrue', value: cog },
        { path: 'navigation.headingTrue', value: cog },
    ];
    await page.routeWebSocket(STREAM, (ws) => {
        socket = ws;
        ws.onMessage(() => { /* ignore subscribe messages */ });
        const sendBoth = () => {
            send('vessels.self', [...underWay(BOAT, NORTH), { path: 'environment.depth.belowTransducer', value: 12 }]);
            send(`vessels.${VESSEL.urn}`,
                [{ path: '', value: { name: VESSEL.name, mmsi: '211999990' } }, ...underWay(VESSEL, course)]);
        };
        sendBoth();
        const repeat = setInterval(sendBoth, 1_000);
        ws.onClose(() => clearInterval(repeat));
    });
    return (values) => send('vessels.self', values);
}

async function openChart(page) {
    await blockBaseTiles(page);
    await page.goto('map');
    await waitForMapReady(page);
}

const button = (page, name) => page.getByRole('button', { name, exact: true });
const onBar = (page, name) => page.locator('.map-controls .ctrl-btn', { hasText: name }).first();

async function chooseFromMore(page, item) {
    await onBar(page, 'More').tap();
    await page.locator('.ctrl-more-item:visible', { hasText: item }).tap();
}

/** Taps `backdrop` where it is furthest from all else, 20 px at least: a tap
 * on what WebKit finds nothing to click in goes to something near it. */
async function tapBeside(page, backdrop) {
    const spot = await backdrop.evaluate((el) => {
        const within = (x, y) => document.elementFromPoint(x, y) === el;
        const room = (x, y) => {
            let r = 0;
            while (r < 100 && Array.from({ length: 12 }, (_, i) => i * Math.PI / 6)
                .every((a) => within(x + (r + 10) * Math.cos(a), y + (r + 10) * Math.sin(a)))) r += 10;
            return within(x, y) ? r : 0;
        };
        const box = el.getBoundingClientRect();
        let best = { r: 0 };
        for (let x = box.left + 10; x < box.right; x += 20) {
            for (let y = box.top + 10; y < box.bottom; y += 20) {
                const r = room(x, y);
                if (r > best.r) best = { x, y, r };
            }
        }
        return best;
    });
    expect(spot.r, 'room for a finger').toBeGreaterThanOrEqual(20);
    await page.touchscreen.tap(spot.x, spot.y);
}

/** `open` brings up `what` over the backdrop `selector`, and a tap beside it
 * closes it. */
function expectTapBesideCloses(page, what, selector, open) {
    return test.step(`beside ${what}`, async () => {
        await open();
        const backdrop = page.locator(selector);
        await expect(backdrop).toBeVisible();
        await tapBeside(page, backdrop);
        await expect(backdrop, `${what} closed by a tap beside it`).toHaveCount(0, AT_ONCE);
    });
}

const MODAL = '.shortcuts-overlay';

test('a tap beside a menu, a panel or a dialog of the chart closes it', async ({ page }) => {
    await page.clock.install();
    await mockWeather(page);
    await serveResources(page, {
        routes: {
            passage: {
                name: 'Passage',
                feature: {
                    type: 'Feature', properties: { name: 'Passage' },
                    geometry: { type: 'LineString', coordinates: [[-7.6, 43.2], [-7.55, 43.25]] },
                },
            },
        },
    });
    await serveBoats(page);
    await openChart(page);
    const onRoute = async (name) => (await openLayersAt(page, 'Routes', 'Passage')).getByRole('button', { name }).tap();

    await expectTapBesideCloses(page, 'the More menu', '.menu-backdrop', () => onBar(page, 'More').tap());
    await expectTapBesideCloses(page, 'the Add menu', '.menu-backdrop', () => onBar(page, 'Add').tap());
    await expectTapBesideCloses(page, 'the legend', MODAL, () => chooseFromMore(page, 'Legend'));
    await expectTapBesideCloses(page, 'the shortcuts', MODAL, () => chooseFromMore(page, 'Shortcuts'));
    await expectTapBesideCloses(page, 'the notifications', '.alarm-log-backdrop', () => page.locator('.alarm-log-btn').tap());
    await expectTapBesideCloses(page, 'the route\'s points', MODAL, () => onRoute('Points'));
    await expectTapBesideCloses(page, 'a question', '.confirm-backdrop', () => onRoute('Delete'));
    await expectTapBesideCloses(page, 'the layers', '.panel-backdrop', async () => { /* open since the routes */ });

    await expectWeather(page, 'kn');
    await expectTapBesideCloses(page, 'the forecast', MODAL, async () => {
        const { x, y, width, height } = await page.locator('#mapDiv').boundingBox();
        await page.mouse.click(x + width / 3, y + height / 2, { button: 'right' });
        await button(page, 'Forecast here').tap();
    });
});

test('a tap beside the COLREGS card closes it', async ({ page }) => {
    await serveBoats(page, SOUTH);
    await openChart(page);
    await stopFollowing(page);
    await tapUntilOpen(page, POPUP.ais, () => VESSEL, { zoom: 15 });
    await expectTapBesideCloses(page, 'the COLREGS card', MODAL,
        () => page.locator(`${popup(POPUP.ais)} .ais-popup-colregs-help`).tap());
});

test('a tap beside the navigation drawer of a phone closes it', async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await openChart(page);
    await expectTapBesideCloses(page, 'the drawer', '.nav-drawer-backdrop', () => button(page, 'Open menu').tap());
});

test.describe('on the first visit', () => {
    test.use({ storageState: { cookies: [], origins: [] } });

    test('a tap beside the welcome card closes it', async ({ page }) => {
        await page.goto('map');
        await page.waitForSelector('#mapDiv[data-map-ready="1"]', { state: 'attached', timeout: 30_000 });
        await expectTapBesideCloses(page, 'the welcome card', '.welcome-backdrop', async () => { /* open by itself */ });
    });
});

test('the cards of the HUD, a vessel\'s row and a toast answer a tap', async ({ page }) => {
    await page.clock.install();
    await mockWeather(page);
    await serveResources(page, { buddies: { [VESSEL.urn]: { name: VESSEL.name } } });
    const send = await serveBoats(page);
    await openChart(page);
    await expectWeather(page, 'kn');

    // On the edge, clear of what a card has inside.
    const tapCard = (card) => card.tap({ position: { x: 8, y: 8 } });
    for (const label of [/^Speed/, /^Wind/, /^Depth/, /^Heading/, /^Weather/]) {
        const card = page.locator('.hud-card').and(page.getByRole('button', { name: label }));
        const was = await card.getAttribute('aria-expanded');
        await tapCard(card);
        await expect(card, `${label}`).toHaveAttribute('aria-expanded', was === 'true' ? 'false' : 'true', AT_ONCE);
    }

    for (const [section, row] of [['Vessels', '.vessel-row:not(.vessel-buddy)'], ['Buddies', '.vessel-buddy']]) {
        await onBar(page, 'Layers').tap();
        await page.locator('.chart-panel .section-toggle', { hasText: section }).tap();
        await page.locator(row).tap();
        // The chart goes to the vessel and lets go of the boat.
        await expect(onBar(page, 'Free'), section).toBeVisible(AT_ONCE);
        await onBar(page, 'Free').tap();
        await expect(onBar(page, 'Follow')).toBeVisible();
    }

    const radiusPanel = page.getByRole('dialog', { name: 'Set alarm radius' });
    const closePanel = async () => {
        await radiusPanel.getByRole('button', { name: 'Close' }).tap();
        await expect(radiusPanel).toHaveCount(0);
    };
    send([PIN, { path: 'navigation.anchor.maxRadius', value: 40 }]);
    await tapCard(page.locator('.anchor-panel:not(.anchor-incomplete)'));
    await expect(radiusPanel, 'of an armed anchor').toBeVisible(AT_ONCE);
    await closePanel();

    // Without a radius the panel opens by itself, once.
    send([{ path: 'navigation.anchor.maxRadius', value: null }]);
    await closePanel();
    await tapCard(page.locator('.anchor-incomplete'));
    await expect(radiusPanel, 'of an anchor without a radius').toBeVisible(AT_ONCE);
    await closePanel();

    // Stays for 8 s by itself.
    await onBar(page, 'MOB').tap();
    await toast(page, 'MOB dropped').tap();
    await expect(toast(page, 'MOB dropped')).toHaveCount(0, AT_ONCE);
});

test('a trip, a row and a path of the data stream, and the help of SailSteer answer a tap', async ({ page }) => {
    await serveBoats(page);
    const start = Date.parse('2026-12-19T08:00:00Z');
    const at = (i) => new Date(start + i * 30_000).toISOString();
    await page.route(/\/signalk\/v2\/api\/history\/values/, (route) => fulfillJson(route, 200, {
        context: 'vessels.self',
        range: { from: at(0), to: at(300) },
        values: [{ path: 'navigation.position', method: 'first' }, { path: 'navigation.speedOverGround', method: 'average' }],
        data: Array.from({ length: 300 }, (_, i) => [at(i), [10.16 + i * 0.001, 54.36], 3.2]),
    }));

    await page.goto('history');
    await page.getByText('Table', { exact: true }).tap();
    await page.locator('.history-trip-row').first().tap();
    await expect(page.getByRole('dialog', { name: 'Trip detail' })).toBeVisible(AT_ONCE);

    await page.goto('raw');
    await page.locator('.rawstream-row').first().waitFor();
    await button(page, 'Pause').tap();
    await page.locator('.rawstream-row').first().tap();
    await expect(page.locator('.rawstream-json')).toBeVisible(AT_ONCE);
    await page.locator('.rawstream-filter summary').tap();
    await button(page, 'None').tap();
    await page.locator('.path-chip').first().tap();
    await expect(page.locator('.path-chip.active')).toHaveCount(1, AT_ONCE);

    await page.goto('sailsteer');
    await button(page, 'Toggle help labels').tap();
    await expect(page.getByRole('region', { name: 'Symbol legend' })).toBeVisible(AT_ONCE);
});
