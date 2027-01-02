// The chart page's HUD next to the other chart overlays, on phones, tablets
// and larger screens: the HUD stepping aside for route and region editing, the
// planning sheets, the alarm banner and toasts around the edit bar and an
// anchor drag, and the Layers panel. Mocks the SignalK WebSocket so the
// cards render with deterministic values rather than `--`.
//
// The Blazor app connects to ws://localhost:3000/signalk/v1/stream by
// default. We intercept that WS via routeWebSocket() and reply with a
// canned delta containing realistic numbers (~5 kn SOG, 2.0 m depth,
// AWA 35deg / 9 kn AWS, etc). The HUDs read these and render normally.
//
// A page start is the dearest part of a case: cases that share the touch, the
// mobile viewport and the scene take their sizes in turn on one page
// (atEachViewport), and switch what differs in the app, as the helm would.
//
// Run with: BASE_URL=http://localhost:5282 npx playwright test hud-layout.spec.js

import { test, expect } from './fixtures.js';
import { answerDialog } from './editScene.js';
import { expectTouchTargets, atEachViewport, fulfillJson, resizeTo, seedMapView, twoFrames } from './helpers.js';

// Canned SignalK delta. Values picked so every HUD card has something to
// show - and shows the *interesting* state that takes the most space /
// widens the card the most. Depth is below the threshold (set via
// localStorage in the spec setup) so the depth card renders the bar in
// alarm colour + warning glyph + threshold label. SOG / COG / wind /
// heading values land in the realistic-cruising-sailboat range.
// `sog` (m/s) and `depth` (m) override speed and depth for the editing
// cases: a depth above the alarm threshold keeps the SHALLOW banner out
// of a case, a lower one raises it. `extra` appends further path/value
// pairs.
function buildDelta({ sog = 2.57, depth = 2.0, extra = [] } = {}) {
    return {
        context: 'vessels.self',
        updates: [{
            $source: 'mock',
            timestamp: new Date().toISOString(),
            values: [
                { path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } },
                { path: 'navigation.speedOverGround', value: sog },           // ~5.0 kn by default
                { path: 'navigation.courseOverGroundTrue', value: 2.42 },      // ~138 deg
                { path: 'navigation.headingTrue', value: 2.36 },               // ~135 deg (3 deg drift)
                // Depth 2.0 m - below the 3.0 m default alarm threshold so
                // the depth card shows its loudest variant: red bar fill,
                // warning glyph, depth-danger digit colour. The HUD
                // shows this path because nothing here sends belowKeel,
                // which it prefers.
                { path: 'environment.depth.belowTransducer', value: depth },
                { path: 'environment.wind.angleApparent', value: 0.61 },       // ~35 deg STBD
                { path: 'environment.wind.speedApparent', value: 9.0 },        // ~17.5 kn
                { path: 'environment.wind.angleTrueWater', value: 0.96 },      // ~55 deg STBD
                { path: 'environment.wind.speedTrue', value: 7.5 },            // ~14.6 kn
                // Autopilot engaged in heading mode tracking 140 deg true,
                // current heading 135 deg -> 5 deg HDG err, rudder 3 deg
                // starboard. Lights up the HDG card's AP / AP tgt / HDG
                // err / Rudder rows when it is expanded.
                { path: 'steering.autopilot.state', value: 'auto' },
                { path: 'steering.autopilot.target.headingTrue', value: 2.443 }, // ~140 deg
                { path: 'steering.rudderAngle', value: 0.0524 },                 // ~3 deg STBD
                // Tide - next high in 4 h, low after that. The depth
                // card surfaces a "HW 4h 3.2m" line when these values
                // are published. timeHigh/timeLow are ISO-8601 UTC.
                { path: 'environment.tide.heightNow',  value: 1.8 },
                { path: 'environment.tide.heightHigh', value: 3.2 },
                { path: 'environment.tide.heightLow',  value: 0.4 },
                { path: 'environment.tide.timeHigh',   value: new Date(Date.now() + 4 * 3600 * 1000).toISOString() },
                { path: 'environment.tide.timeLow',    value: new Date(Date.now() + 10 * 3600 * 1000).toISOString() },
                { path: 'environment.tide.stationName', value: 'Brest' },
                ...extra,
            ],
        }],
    };
}

// An anchor set with a 30 m alarm radius, `currentRadius` metres from
// the boat: past 30 m it drags.
function anchorAt(currentRadius) {
    return [
        { path: 'navigation.anchor.position', value: { latitude: 43.2005, longitude: -7.6 } },
        { path: 'navigation.anchor.maxRadius', value: 30 },
        { path: 'navigation.anchor.currentRadius', value: currentRadius },
    ];
}
const ANCHOR_DRAGGING = anchorAt(60);
const ANCHOR_HOLDING = anchorAt(10);

/** A later delta carrying only `values` (path/value pairs). */
function selfDelta(values) {
    return {
        context: 'vessels.self',
        updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values }],
    };
}

// Seeds local settings and stubs SignalK (REST + WebSocket) so the map
// boots with the canned delta, streamed every second as live instruments
// do, the first two closer together: a source counts as live from its second
// reading. Its values go stale after 10 s or more of silence. Returns
// `send(delta)`, which pushes a further delta down the same socket; its
// values are streamed from then on.
async function stubSignalk(page, delta) {
    // The depth alarm threshold is 3.0 m so the mocked 2.0 m depth
    // crosses below it and the depth card renders its alarm
    // variant. Sidebar collapsed by default so the map
    // gets the full viewport width. The server track overlay stays off:
    // without a history provider it toasts that the track could not be
    // read, and on a phone that toast lands on the chart the tests tap.
    await page.addInitScript(() => {
        localStorage.setItem('ona.depthAlarmThreshold.v1', '3.0');
        localStorage.setItem('ona.sidebarCollapsed.v1', 'true');
        localStorage.setItem('ona.serverTrackVisible.v1', 'false');
    });

    // Mock the SignalK WebSocket: the app sends a subscribe payload,
    // we just stream the values back. Keep the connection open
    // so the app doesn't enter the reconnect loop that prevents the
    // page from settling.
    let socket = null;
    const latest = new Map();
    const take = next => {
        for (const { path, value } of next.updates[0].values) latest.set(path, value);
    };
    take(delta);
    const reading = () => JSON.stringify(selfDelta([...latest].map(([path, value]) => ({ path, value }))));
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        socket = ws;
        ws.onMessage(() => { /* ignore subscribe acks */ });
        // Brief delay so the app sees the connection established
        // before deltas arrive (matches real-server timing).
        const first = [100, 200].map(ms => setTimeout(() => ws.send(reading()), ms));
        const timer = setInterval(() => ws.send(reading()), 1000);
        ws.onClose(() => {
            first.forEach(clearTimeout);
            clearInterval(timer);
        });
    });
    return {
        send(next) {
            if (!socket) throw new Error('the app has not opened the SignalK stream');
            take(next);
            socket.send(JSON.stringify(next));
        },
    };
}

// Route editing: the HUD steps aside for the edit overlay (hint banner,
// waypoint list, edit bar) and comes back on Cancel. A depth + SOG strip
// stays, at rest and underway, clear of every edit control. Both phone
// orientations (compact layouts) plus the iPad in portrait for the wide
// layout.
const EDIT_VIEWPORTS = [
    { name: 'iphone-portrait',  width: 393, height: 852 },
    { name: 'iphone-landscape', width: 852, height: 393 },
    { name: 'ipad-portrait',    width: 834, height: 1194 },
];

/** True when two DOMRect-like boxes share any area. */
function overlaps(a, b) {
    return a.x < b.x + b.width && b.x < a.x + a.width
        && a.y < b.y + b.height && b.y < a.y + a.height;
}

async function openMap(page, vp, delta) {
    const signalk = await stubSignalk(page, delta);
    await page.setViewportSize({ width: vp.width, height: vp.height });
    await page.goto('/map');
    await page.waitForSelector('.hud-stack-bl .hud-card', { state: 'attached', timeout: 15000 });
    // Wait for the mocked depth so the HUD shows live values.
    await page.waitForFunction(() => {
        const v = document.querySelector('.hud-stack-bl .hud-value');
        return v && !v.textContent.trim().startsWith('-');
    }, null, { timeout: 10000 });
    return signalk;
}

/**
 * Starts drawing a new route, or with `kind` 'Region' a new polygon
 * region (picked in the Add region dialog).
 */
async function startEdit(page, kind = 'Route') {
    await chooseAdd(page, kind);
    if (kind === 'Region') {
        await page.locator('.region-mode-toggle').getByText('Polygon').click();
        await page.locator('.map-btn', { hasText: 'Start drawing' }).click();
    }
    await expect(page.locator('.route-edit-bar')).toBeVisible();
}

/** Picks `kind` from the control bar's Add menu. */
async function chooseAdd(page, kind) {
    const barButton = label =>
        page.locator('.ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: label }) });
    const add = barButton('Add');
    if (await add.isVisible()) {
        await add.click();
        // The item text is its icon glyph (if any) plus the label.
        await page.locator('.ctrl-more-item', { hasText: new RegExp(`(^|\\s)${kind}\\s*$`) }).click();
    } else {
        // Phones fold Add into the More menu.
        await barButton('More').click();
        await page.locator('.ctrl-more-item', { hasText: `Add ${kind}` }).click();
    }
}

/**
 * Drops the points drawn so far and leaves editing; taps away the toast a
 * discarded route shows, which lies over the chart and the waypoint list.
 */
async function discardEdit(page, kind = 'Route') {
    await page.locator('.route-edit-bar .map-btn', { hasText: 'Cancel' }).click();
    await answerDialog(page, 'Discard');
    await expect(page.locator('.route-edit-bar')).toHaveCount(0);
    if (kind === 'Route') {
        const toast = page.locator('.toast-item', { hasText: 'Route edit cancelled' });
        await expect(toast).toBeVisible();
        await toast.evaluateAll(items => items.forEach(item => item.click()));
        await expect(toast).toHaveCount(0);
    }
}

/**
 * Waits for a dragging anchor's alarm card and for its banner, which comes up
 * after the card and moves what lies under the topbar: a control tapped in that
 * moment slips away from under the finger.
 */
async function expectAnchorDrag(page) {
    await expect(page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm')).toBeVisible();
    await expect(page.locator('.alarm-banner-stack')).toContainText('ANCHOR DRAG');
}

/** Leaves editing before the first point, which needs no confirmation. */
async function cancelEmptyEdit(page) {
    await page.locator('.route-edit-bar .map-btn', { hasText: 'Cancel' }).click();
    await expect(page.locator('.route-edit-bar')).toHaveCount(0);
}

// First point on a coarse grid over the map where a tap lands on bare
// chart: inside #mapDiv, not on a popup or the map's chrome
// (README "DOM hooks").
async function freeChartPoint(page) {
    return page.evaluate(() => {
        const r = document.getElementById('mapDiv').getBoundingClientRect();
        for (const fy of [0.3, 0.4, 0.5, 0.6, 0.2]) {
            for (const fx of [0.15, 0.3, 0.7, 0.85, 0.5]) {
                const x = r.x + r.width * fx;
                const y = r.y + r.height * fy;
                const el = document.elementFromPoint(x, y);
                if (el?.closest('#mapDiv')
                    && !el.closest('[data-ona-popup], [data-ona-attribution], [data-ona-zoom-in], [data-ona-zoom-out]')) {
                    return { x, y };
                }
            }
        }
        return null;
    });
}

async function expectCornerCardsVisible(page, visible) {
    for (const corner of ['tl', 'tr', 'bl', 'br']) {
        const card = page.locator(`.hud-stack-${corner} > .hud-card`).first();
        if (visible) await expect(card).toBeVisible();
        else await expect(card).toBeHidden();
    }
}

test.describe('HUD while editing a route', () => {
    test('corner cards hide, safety strip and anchor drag card stay clear, Cancel restores', async ({ page }) => {
        const signalk = await openMap(page, EDIT_VIEWPORTS[0], buildDelta({ depth: 6.4 }));
        const strip = page.locator('.hud-safety-strip');

        await atEachViewport(page, EDIT_VIEWPORTS, async () => {
            await expectCornerCardsVisible(page, true);

            await startEdit(page);
            await expectCornerCardsVisible(page, false);

            await expect(strip).toBeVisible();
            await expect(strip.locator('.hud-safety-depth')).toContainText('6.4');
            await expect(strip.locator('.hud-safety-sog')).toContainText('5.0');

            // The hint is up until the first waypoint; the strip clears it.
            const hintBox = await page.locator('.route-edit-hint').boundingBox();
            expect(overlaps(await strip.boundingBox(), hintBox), 'strip overlaps .route-edit-hint').toBe(false);

            // One waypoint so the waypoint list shows (and the hint goes),
            // then check the strip clears every edit control.
            const map = await page.locator('#mapDiv').boundingBox();
            await page.mouse.click(map.x + map.width / 2, map.y + map.height / 2);
            await expect(page.locator('.route-edit-list')).toBeVisible();
            await expect(page.locator('.route-edit-hint')).toHaveCount(0);
            const stripBox = await strip.boundingBox();
            for (const sel of ['.route-edit-list', '.route-edit-bar']) {
                const box = await page.locator(sel).boundingBox();
                expect(overlaps(stripBox, box), `strip overlaps ${sel}`).toBe(false);
            }

            await discardEdit(page);
            await expect(strip).toHaveCount(0);
            await expectCornerCardsVisible(page, true);
        });

        // A short, narrow window (below the phone-landscape width) still
        // places the strip clear of the edit controls.
        await atEachViewport(page, [{ name: 'short narrow map', width: 500, height: 420 }], async () => {
            await startEdit(page);
            await expect(strip).toBeVisible();
            const stripBox = await strip.boundingBox();
            for (const sel of ['.route-edit-bar', '.route-edit-hint']) {
                const box = await page.locator(sel).boundingBox();
                expect(overlaps(stripBox, box), `strip overlaps ${sel}`).toBe(false);
            }
            await cancelEmptyEdit(page);
        });

        signalk.send(selfDelta([{ path: 'navigation.speedOverGround', value: 0 }]));
        await atEachViewport(page, [{ ...EDIT_VIEWPORTS[0], name: 'at rest' }], async () => {
            await startEdit(page);
            await expectCornerCardsVisible(page, false);
            await expect(strip).toBeVisible();
            await expect(strip.locator('.hud-safety-depth')).toContainText('6.4');
            await expect(strip.locator('.hud-safety-sog')).toContainText('0.0');

            await cancelEmptyEdit(page);
            await expect(strip).toHaveCount(0);
            await expectCornerCardsVisible(page, true);
        });

        // A dragging anchor keeps its alarm card while editing, lifted above
        // the edit bar.
        signalk.send(selfDelta(ANCHOR_DRAGGING));
        const card = page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm');
        const anchorViewports = EDIT_VIEWPORTS.map(vp => ({ ...vp, name: `${vp.name}, anchor drag` }));
        await atEachViewport(page, anchorViewports, async () => {
            await expectAnchorDrag(page);
            await startEdit(page);
            await expect(card).toBeVisible();
            const cardBox = await card.boundingBox();
            const barBox = await page.locator('.route-edit-bar').boundingBox();
            expect(overlaps(cardBox, barBox), 'anchor card overlaps .route-edit-bar').toBe(false);
            await cancelEmptyEdit(page);
        });
    });

    // The mocked delta has the autopilot in AUTO. An engaged autopilot
    // card stays on screen while editing, lifted above the edit bar and
    // cut down to state, target and Stby. Stby must take a tap (not just
    // be painted: the edit bar or waypoint list on top would swallow
    // it), and on a portrait phone the chart where the helm taps to
    // place waypoints must stay chart, not a card. Run on the edit
    // viewports plus the two smallest portrait phones of the matrix,
    // with and without an anchor drag alarm card in the same column.
    const AP_VIEWPORTS = [
        ...EDIT_VIEWPORTS,
        { name: 'phone-375', width: 375, height: 667 },
        { name: 'phone-390', width: 390, height: 844 },
    ];
    test('engaged autopilot card, alone and with anchor drag card: Stby tappable, chart clear', async ({ page }) => {
        test.setTimeout(120_000);
        await page.addInitScript(() => {
            localStorage.setItem('ona.showAutopilotHud.v1', 'true');
        });
        const signalk = await openMap(page, AP_VIEWPORTS[0], buildDelta({ depth: 6.4 }));
        const ap = page.locator('.hud-stack-br > .autopilot-panel.ap-engaged');
        await expect(ap).toBeVisible();

        const check = async ({ withAnchor, ...vp }) => {
            if (withAnchor) await expectAnchorDrag(page);
            await startEdit(page);
            // One waypoint so the list shows as well, placed on open
            // chart (no marker, card or control in the way).
            const map = await page.locator('#mapDiv').boundingBox();
            const spot = await freeChartPoint(page);
            expect(spot, 'an open chart point to add a waypoint').not.toBeNull();
            await page.mouse.click(spot.x, spot.y);
            await expect(page.locator('.route-edit-list')).toBeVisible();
            await expect(page.locator('.hud-stack-tl > .hud-card').first()).toBeHidden();

            // Compact card: no nudge or mode-engage buttons to hit.
            await expect(ap.locator('.ap-btn, .ap-engage-btn')).toHaveCount(0);
            const stby = ap.locator('.ap-mode-btn', { hasText: 'Stby' });
            await expectTappable(stby, 'autopilot Stby');

            // Portrait: the map centre and the lower middle, where a
            // helm plots the next waypoints, still hit the chart, never
            // the autopilot card. With an anchor drag alarm its card
            // (lifted to the centre on purpose) may take them instead.
            // (Landscape has the edit bar across its lower middle.)
            if (vp.height > 440) {
                for (const [fx, fy] of [[0.5, 0.5], [0.5, 0.6], [0.5, 0.65]]) {
                    const onMap = await page.evaluate(([x, y]) => {
                        const el = document.elementFromPoint(x, y);
                        if (document.getElementById('mapDiv').contains(el)) return 'map';
                        if (el?.closest('.hud-stack-bc > .anchor-alarm')) return 'anchor-alarm';
                        return `${el?.tagName}.${el?.className}`;
                    }, [map.x + map.width * fx, map.y + map.height * fy]);
                    const allowed = withAnchor ? ['map', 'anchor-alarm'] : ['map'];
                    expect(allowed, `element at (${fx}, ${fy}) of the map: ${onMap}`).toContain(onMap);
                }
            }

            // Phone landscape has no free height on the right above
            // the edit bar; there the card draws over the waypoint list
            // by design (app.css), so only the other controls must
            // stay clear.
            // A compact map starts the list collapsed: open it, so the
            // sheet itself is checked, not just its header chip.
            const list = page.locator('.route-edit-list');
            if (vp.height > 440 && /\bcollapsed\b/.test(await list.getAttribute('class'))) {
                await page.locator('.route-edit-list-header').click();
                await expect(page.locator('.route-edit-wp-row')).toHaveCount(1);
            }
            // Where the map leaves the open list only its floor (a
            // small phone with the anchor card and the alarm banner
            // up too), the card draws over it by design as well.
            const apBox = await ap.boundingBox();
            // No hint once a waypoint is down.
            const mustClear = ['.route-edit-bar', '.hud-safety-strip'];
            if (vp.height > 440 && !await listAtFloor(page)) mustClear.push('.route-edit-list');
            if (withAnchor) mustClear.push('.hud-stack-bc > .anchor-alarm');
            for (const sel of mustClear) {
                const box = await page.locator(sel).boundingBox();
                expect(overlaps(apBox, box), `autopilot card overlaps ${sel}`).toBe(false);
            }
            await discardEdit(page);
        };
        await atEachViewport(page, AP_VIEWPORTS.map(vp => ({ ...vp, withAnchor: false })), check);
        signalk.send(selfDelta(ANCHOR_DRAGGING));
        await atEachViewport(page,
            AP_VIEWPORTS.map(vp => ({ ...vp, name: `${vp.name}, with anchor drag card`, withAnchor: true })), check);
    });
});

// Planning a route on a portrait phone: the chart is the work surface.
// While editing on a compact map the chart chips step aside (Layers still
// toggles charts), the hint shows only until the first waypoint, the
// waypoint list starts as a small chip at the top and opens as a sheet of
// 44 px rows, and the edit bar is opaque with the full name field. Runs
// with touch and the mobile viewport, as on a real phone. A tablet in
// portrait keeps the wide-map behaviour.
const PLANNING_PHONE = { name: 'phone-412', width: 412, height: 915 };
const PLANNING_TABLET = { name: 'ipad-portrait', width: 834, height: 1194 };

// A stored ten-waypoint route around the mocked boat (43.2 N, 7.6 W).
const STORED_ROUTE_ID = 'urn:mrn:signalk:uuid:4f3c2a10-0000-4000-8000-00000000a001';
const STORED_ROUTE_COORDS = [
    [-7.640, 43.170], [-7.625, 43.180], [-7.610, 43.188], [-7.596, 43.195],
    [-7.582, 43.203], [-7.570, 43.212], [-7.561, 43.222], [-7.552, 43.232],
    [-7.545, 43.243], [-7.538, 43.255],
];

/** Shows both built-in charts on the map and as quick chips. */
async function seedQuickBarCharts(page) {
    await page.addInitScript(() => {
        localStorage.setItem('ona.enabledChartIds.v1', 'osm\nopenseamap');
        localStorage.setItem('ona.quickBarChartIds.v1', 'osm\nopenseamap');
    });
}

/**
 * Serves STORED_ROUTE from the routes resource (after stubSignalk, so it
 * wins) and opens the chart over it. Layers lists the routes in the view
 * the chart last reported, and following the boat there from the view it
 * opened on (the equator, without a fix) reports none.
 */
async function stubStoredRoute(page) {
    await seedMapView(page, { latitude: 43.2, longitude: -7.6 }, 13);
    await page.route(/\/signalk\/v2\/api\/resources\/routes\/?(\?.*)?$/, route => {
        route.fulfill({
            status: 200,
            contentType: 'application/json',
            body: JSON.stringify({
                [STORED_ROUTE_ID]: {
                    name: 'Ria de Ares out and back',
                    feature: {
                        type: 'Feature',
                        geometry: { type: 'LineString', coordinates: STORED_ROUTE_COORDS },
                        properties: {},
                    },
                },
            }),
        });
    });
}

function layersButton(page) {
    return page.locator('.map-controls .ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'Layers' }) });
}

/**
 * Waits for the seeded chart chips. The chart page draws them on its
 * next render after the settings load, and the stubbed stream alone
 * re-renders only the HUD, so opening and closing Layers (which keeps
 * the chips on screen) provides that render.
 */
async function expectQuickChips(page) {
    await layersButton(page).click();
    await expect(page.locator('.chart-panel')).toBeVisible();
    await expect(page.locator('.chart-quick-chip')).toHaveCount(2);
    await layersButton(page).click();
    await expect(page.locator('.chart-panel')).toHaveCount(0);
    await expect(page.locator('.chart-quick-chip').first()).toBeVisible();
}

/** Opens the stored route for editing from the Layers panel. */
async function editStoredRoute(page) {
    await layersButton(page).click();
    await page.locator('.chart-panel .section-toggle', { hasText: 'Routes' }).click();
    await page.locator('.chart-panel').getByRole('button', { name: 'Edit', exact: true }).click();
    await expect(page.locator('.route-edit-bar')).toBeVisible();
}

// Floor of the open waypoint list's height on a compact map: the header
// and one whole 44 px row with the list's borders and item padding,
// --edit-list-floor in app.css (44 + 2 + 8 + 44).
const LIST_FLOOR = '98px';

/**
 * True when the open waypoint list is held at its floor (LIST_FLOOR):
 * the map has no room left above the lifted cards.
 */
async function listAtFloor(page) {
    const maxHeight = await page.locator('.route-edit-list').evaluate(el => getComputedStyle(el).maxHeight);
    return maxHeight === LIST_FLOOR;
}

/** Alpha of a computed CSS colour ("rgb(...)" is opaque). */
function cssAlpha(color) {
    const m = /rgba?\(([^)]+)\)/.exec(color);
    if (!m) return Number.NaN;
    const parts = m[1].split(/[\s,/]+/).filter(Boolean);
    return parts.length > 3 ? Number(parts[3]) : 1;
}

/** Asserts no two of the given (visible) overlays share any area. */
async function expectNoOverlaps(page, selectors) {
    const present = [];
    for (const sel of selectors) {
        const el = page.locator(sel);
        if (await el.count() === 0) continue;
        const box = await el.first().boundingBox();
        if (box && box.width > 0 && box.height > 0) present.push({ sel, box });
    }
    for (let i = 0; i < present.length; i++) {
        for (let j = i + 1; j < present.length; j++) {
            expect(overlaps(present[i].box, present[j].box),
                `${present[i].sel} overlaps ${present[j].sel}`).toBe(false);
        }
    }
}

const PLANNING_OVERLAYS = [
    '.route-edit-hint', '.route-edit-list', '.route-edit-bar',
    '.hud-safety-strip', '.map-controls', '.chart-quick-bar',
];

test.describe('Planning on a portrait phone', () => {
    test.use({
        viewport: { width: PLANNING_PHONE.width, height: PLANNING_PHONE.height },
        // At night, as the bar and list must be opaque over a dark chart.
        colorScheme: 'dark',
        deviceScaleFactor: 1,
        hasTouch: true,
        isMobile: true,
    });

    test('new route: chips step aside, hint until the first waypoint, chart stays clear, also with Harbour mode', async ({ page }) => {
        await seedQuickBarCharts(page);
        await openMap(page, PLANNING_PHONE, buildDelta({ depth: 6.4 }));
        await expectQuickChips(page);
        const chips = page.locator('.chart-quick-chip');

        await startEdit(page);
        await expect(page.locator('.chart-quick-bar')).toBeHidden();
        const map = await page.locator('#mapDiv').boundingBox();
        const hint = page.locator('.route-edit-hint');
        await expect(hint).toBeVisible();
        expect((await hint.boundingBox()).y - map.y, 'hint at the top edge').toBeLessThan(40);
        await expectNoOverlaps(page, PLANNING_OVERLAYS);

        const spot = await freeChartPoint(page);
        expect(spot, 'an open chart point to add a waypoint').not.toBeNull();
        await page.mouse.click(spot.x, spot.y);
        await expect(page.locator('.route-edit-list-count')).toHaveText('1');
        await expect(hint).toHaveCount(0);

        // The list is a chip at the top until the helm opens it.
        const list = page.locator('.route-edit-list');
        await expect(list).toHaveClass(/\bcollapsed\b/);
        await expect(page.locator('.route-edit-wp-row')).toHaveCount(0);
        const listBox = await list.boundingBox();
        expect(listBox.y - map.y, 'list chip at the top edge').toBeLessThan(40);
        expect(listBox.height, 'list chip height').toBeLessThanOrEqual(60);

        // The chart down the middle, where the route goes, is chart.
        for (const fy of [0.2, 0.35, 0.5, 0.65]) {
            const hit = await page.evaluate(([x, y]) => {
                const el = document.elementFromPoint(x, y);
                return document.getElementById('mapDiv').contains(el) ? 'map' : `${el?.tagName}.${el?.className}`;
            }, [map.x + map.width / 2, map.y + map.height * fy]);
            expect(hit, `element at (0.5, ${fy}) of the map`).toBe('map');
        }

        // The edit bar keeps to the lower 30 % of the map, opaque, with
        // the name field readable and every action a full touch target.
        const bar = page.locator('.route-edit-bar');
        const barBox = await bar.boundingBox();
        expect(barBox.y, 'edit bar in the lower 30 % of the map')
            .toBeGreaterThanOrEqual(map.y + map.height * 0.7);
        const barBg = await bar.evaluate(el => getComputedStyle(el).backgroundColor);
        expect(cssAlpha(barBg), `edit bar background ${barBg}`).toBe(1);
        const listBg = await list.evaluate(el => getComputedStyle(el).backgroundColor);
        expect(cssAlpha(listBg), `list background ${listBg}`).toBe(1);
        const nameBox = await bar.locator('.route-name-input').boundingBox();
        expect(nameBox.width, 'name input width').toBeGreaterThanOrEqual(160);
        for (const label of ['Save', 'Save & navigate', 'Cancel']) {
            const box = await bar.getByRole('button', { name: label, exact: true }).boundingBox();
            expect(box.height, `${label} height`).toBeGreaterThanOrEqual(44);
        }
        const reverse = bar.locator('.route-edit-reverse');
        await expect(reverse).toHaveAttribute('aria-label', 'Reverse waypoint order');
        await expect(reverse.locator('.route-edit-glyph')).toBeVisible();
        await expect(reverse.locator('.route-edit-word')).toBeHidden();
        expect((await reverse.boundingBox()).width, 'Reverse width').toBeGreaterThanOrEqual(44);
        await expectNoOverlaps(page, PLANNING_OVERLAYS);

        // Cancel brings the chart chips back.
        await discardEdit(page);
        await expect(chips.first()).toBeVisible();

        await test.step('Harbour mode: its chip stays, the edit overlay below it', async () => {
            await page.locator('.ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'More' }) }).click();
            await page.locator('.ctrl-more-item:has(.ctrl-harbor-label)').click();
            const harbor = page.locator('.chart-quick-bar > .harbor-chip');
            await expect(harbor).toBeVisible();

            await startEdit(page);
            await expect(harbor).toBeVisible();
            await expect(page.locator('.chart-quick-chip').first()).toBeHidden();
            const harborBox = await harbor.boundingBox();
            const hintBox = await page.locator('.route-edit-hint').boundingBox();
            expect(hintBox.y, 'hint below the Harbour chip').toBeGreaterThanOrEqual(harborBox.y + harborBox.height);

            const free = await freeChartPoint(page);
            expect(free, 'an open chart point to add a waypoint').not.toBeNull();
            await page.mouse.click(free.x, free.y);
            await expect(page.locator('.route-edit-list-count')).toHaveText('1');
            const listBox = await page.locator('.route-edit-list').boundingBox();
            expect(listBox.y, 'list below the Harbour chip').toBeGreaterThanOrEqual(harborBox.y + harborBox.height);
            await expectNoOverlaps(page, PLANNING_OVERLAYS);
        });
    });

    // A landscape phone has the least height: with a Harbour chip up the open
    // waypoint list still stops above the edit bar, so Save and Cancel take
    // a tap.
    test('stored route: a sheet of touch-sized rows, and on its side with Harbour mode it stops above the bar', async ({ page }) => {
        await seedQuickBarCharts(page);
        await stubSignalk(page, buildDelta({ depth: 6.4 }));
        await stubStoredRoute(page);
        await page.goto('/map');
        await page.waitForSelector('.hud-stack-bl .hud-card', { state: 'attached', timeout: 15000 });
        await expectQuickChips(page);
        await editStoredRoute(page);

        const list = page.locator('.route-edit-list');
        await expect(page.locator('.route-edit-list-count')).toHaveText(String(STORED_ROUTE_COORDS.length));
        await expect(list).toHaveClass(/\bcollapsed\b/);
        await expect(page.locator('.route-edit-hint')).toHaveCount(0);
        await expect(page.locator('.chart-quick-bar')).toBeHidden();
        await page.locator('.route-edit-list-header').click();
        const rows = page.locator('.route-edit-wp-row');
        await expect(rows).toHaveCount(STORED_ROUTE_COORDS.length);
        const map = await page.locator('#mapDiv').boundingBox();
        const listBox = await list.boundingBox();
        expect(listBox.height, 'open list height').toBeLessThanOrEqual(map.height * 0.5 + 1);
        for (const row of (await rows.all()).slice(0, 3)) {
            const box = await row.boundingBox();
            expect(box.height, 'row height').toBeGreaterThanOrEqual(44);
            expect(box.height, 'row height').toBeLessThanOrEqual(48);
            const remove = await row.locator('.route-edit-wp-remove').boundingBox();
            expect(remove.width, 'remove width').toBeGreaterThanOrEqual(44);
            expect(remove.height, 'remove height').toBeGreaterThanOrEqual(44);
        }
        await expectNoOverlaps(page, PLANNING_OVERLAYS);

        await page.locator('.route-edit-list-header').click();
        await expect(rows).toHaveCount(0);

        await test.step('on its side, with Harbour mode', async () => {
            await cancelEmptyEdit(page);
            await resizeTo(page, { width: PLANNING_PHONE.height, height: PLANNING_PHONE.width });
            await page.locator('.ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'More' }) }).click();
            await page.locator('.ctrl-more-item:has(.ctrl-harbor-label)').click();
            await expect(page.locator('.chart-quick-bar > .harbor-chip')).toBeVisible();
            await editStoredRoute(page);

            await page.locator('.route-edit-list-header').click();
            await expect(rows).toHaveCount(STORED_ROUTE_COORDS.length);
            const bar = page.locator('.route-edit-bar');
            expect(overlaps(await list.boundingBox(), await bar.boundingBox()),
                'open list overlaps .route-edit-bar').toBe(false);
            await expectTappable(bar.getByRole('button', { name: 'Save', exact: true }), 'Save');
            await expectTappable(bar.getByRole('button', { name: 'Cancel', exact: true }), 'Cancel');
        });
    });

    // The smallest phone with everything lifted above the edit bar: an
    // engaged autopilot and an anchor drag alarm card, with the anchor
    // drag alarm in the banner. Nothing is left for the open list above
    // the lifted cards, so it holds at its floor, clear of the edit bar
    // and the anchor card. The autopilot card and the depth + SOG strip
    // draw over its one row and, with a tall alarm banner (how tall
    // depends on the fonts), over the right end of the header (app.css),
    // so the header takes the tap at its left end while collapsed and
    // at its centre once open.
    test.describe('375x667', () => {
        test.use({ viewport: { width: 375, height: 667 } });

        test('stored route, autopilot and anchor drag: the open list clears the bar and the anchor card', async ({ page }) => {
            await page.addInitScript(() => {
                localStorage.setItem('ona.showAutopilotHud.v1', 'true');
            });
            await stubSignalk(page, buildDelta({ depth: 6.4, extra: ANCHOR_DRAGGING }));
            await stubStoredRoute(page);
            await page.goto('/map');
            await page.waitForSelector('.hud-stack-bl .hud-card', { state: 'attached', timeout: 15000 });
            const anchor = page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm');
            const ap = page.locator('.hud-stack-br > .autopilot-panel.ap-engaged');
            await expect(ap).toBeVisible();
            // The banner takes the room that leaves the open list only its floor.
            await expectAnchorDrag(page);
            await editStoredRoute(page);

            const header = page.locator('.route-edit-list-header');
            await header.click({ position: { x: 12, y: 22 } });
            await expect(page.locator('.route-edit-wp-row')).toHaveCount(STORED_ROUTE_COORDS.length);
            await expect.poll(() => listAtFloor(page), 'open list held at its floor').toBe(true);
            // At the floor the first row, remove button included, is
            // whole inside the scrolling items.
            const firstRow = await page.locator('.route-edit-list-items').evaluate(ol => {
                const view = ol.getBoundingClientRect();
                const top = view.top + ol.clientTop;
                const row = ol.querySelector('.route-edit-wp-row').getBoundingClientRect();
                const remove = ol.querySelector('.route-edit-wp-remove').getBoundingClientRect();
                return { inView: row.top >= top && row.bottom <= top + ol.clientHeight, row: row.height, remove: remove.height };
            });
            expect(firstRow.row, 'row height').toBeGreaterThanOrEqual(44);
            expect(firstRow.remove, 'remove button height').toBeGreaterThanOrEqual(44);
            expect(firstRow.inView, 'first row whole in the list at its floor').toBe(true);
            await expectTappable(header, 'open list header');
            await expectNoOverlaps(page, [
                ...PLANNING_OVERLAYS.filter(sel => sel !== '.hud-safety-strip'),
                '.hud-stack-bc > .anchor-panel.anchor-alarm',
            ]);
            // The strip stays clear of the bar and the anchor card, and
            // draws over the list it shares the height with.
            await expectNoOverlaps(page, ['.hud-safety-strip', '.route-edit-bar', '.hud-stack-bc > .anchor-panel.anchor-alarm']);
            const z = sel => page.locator(sel).evaluate(el => Number(getComputedStyle(el).zIndex));
            expect(await z('.hud-safety-strip'), 'strip above the list').toBeGreaterThan(await z('.route-edit-list'));
            // The anchor card (it opens set-radius), Stby and the edit
            // bar's actions take a tap.
            await expectTappable(anchor, 'anchor alarm card');
            await expectTappable(ap.locator('.ap-mode-btn', { hasText: 'Stby' }), 'autopilot Stby');
            const bar = page.locator('.route-edit-bar');
            await expectTappable(bar.getByRole('button', { name: 'Save', exact: true }), 'Save');
            await expectTappable(bar.getByRole('button', { name: 'Cancel', exact: true }), 'Cancel');
        });
    });
});

test.describe('Planning on a portrait tablet', () => {
    test.use({
        viewport: { width: PLANNING_TABLET.width, height: PLANNING_TABLET.height },
        hasTouch: true,
    });

    test('chips stay, the list opens expanded, Reverse keeps its word', async ({ page }) => {
        await seedQuickBarCharts(page);
        await openMap(page, PLANNING_TABLET, buildDelta({ depth: 6.4 }));
        await expectQuickChips(page);
        await startEdit(page);
        await expect(page.locator('.chart-quick-chip').first()).toBeVisible();

        const spot = await freeChartPoint(page);
        expect(spot, 'an open chart point to add a waypoint').not.toBeNull();
        await page.mouse.click(spot.x, spot.y);
        await expect(page.locator('.route-edit-wp-row')).toHaveCount(1);
        await expect(page.locator('.route-edit-list')).not.toHaveClass(/\bcollapsed\b/);
        const reverse = page.locator('.route-edit-bar .route-edit-reverse');
        await expect(reverse.locator('.route-edit-word')).toBeVisible();
        await expect(reverse.locator('.route-edit-glyph')).toBeHidden();
    });
});

// Every button of the edit bar is on screen and takes a tap, whatever the width
// of the map: with a stored route it has the most of them, and while a save hangs
// one more. A bar that scrolls instead hides Cancel.
const EDIT_BAR_WIDTHS = [
    { name: 'phone-320', width: 320, height: 568 },
    { name: 'phone-390', width: 390, height: 844 },
    { name: 'phone-landscape', width: 844, height: 390 },
    { name: 'tablet-768', width: 768, height: 1024 },
    { name: 'tablet-820', width: 820, height: 1180 },
    { name: 'tablet-landscape', width: 1180, height: 820 },
    { name: 'notebook', width: 1366, height: 768 },
];

test.describe('The route edit bar', () => {
    test.use({ hasTouch: true });

    test('keeps every button in reach at any width', async ({ page }) => {
        await stubSignalk(page, buildDelta({ depth: 6.4 }));
        await stubStoredRoute(page);
        await page.goto('/map');
        await page.waitForSelector('.hud-stack-bl .hud-card', { state: 'attached', timeout: 15000 });
        await editStoredRoute(page);
        const bar = page.locator('.route-edit-bar');
        for (const { name, width, height } of EDIT_BAR_WIDTHS) {
            await page.setViewportSize({ width, height });
            await sidebarSettled(page);
            const outside = () => bar.evaluate(el => {
                const map = document.querySelector('.map-container').getBoundingClientRect();
                const box = el.getBoundingClientRect();
                return [...el.querySelectorAll('button, input')].map(c => ({ c, r: c.getBoundingClientRect() }))
                    .filter(({ r }) => r.left < box.left || r.right > box.right || r.top < box.top || r.bottom > box.bottom
                        || r.left < map.left || r.right > map.right || r.top < map.top || r.bottom > map.bottom)
                    .map(({ c }) => c.getAttribute('aria-label') ?? c.textContent.trim());
            });
            await expect.poll(outside, { message: `out of the bar or the map at ${name}` }).toEqual([]);
            for (const label of ['Save', 'Save copy', 'Save & navigate', 'Cancel'])
                await expectTappable(bar.getByRole('button', { name: label, exact: true }), `${label} at ${name}`);
        }
    });
});

// Alarm banner while editing a route or region. On a phone the banner normally
// sits at the bottom, above the control bar, which is where the edit bar
// and the safety cards lifted above it are; while editing it moves under
// the topbar. Every control of the banner, the edit bar and an engaged
// autopilot must take a tap. The phones run with touch (coarse pointer)
// and the mobile viewport so landscape gets the compact tier, as on a
// real phone.
const BANNER_VIEWPORTS = EDIT_VIEWPORTS.map(vp => ({
    ...vp,
    compact: Math.min(vp.width, vp.height) < 500,
}));

/**
 * Asserts a tap at the centre of `locator` reaches it: the element
 * there is the control (or inside it), and Playwright's trial click
 * finds nothing intercepting it.
 */
async function expectTappable(locator, what) {
    await expect(locator, `${what} visible`).toBeVisible();
    // An alarm that has just come up or moved takes no taps for a moment.
    await expect.poll(() => locator.evaluate(el => {
        const r = el.getBoundingClientRect();
        const at = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
        return el.contains(at) ? 'self' : `${at?.tagName}.${at?.className}`;
    }), { message: `element at the centre of ${what}` }).toBe('self');
    await locator.click({ trial: true, timeout: 2000 });
}

/** On a phone the sidebar is a drawer, which slides off the chart when a wide
 * window becomes that narrow. */
async function sidebarSettled(page) {
    await twoFrames(page);
    await page.locator('.sidebar').evaluate(el =>
        Promise.allSettled(el.getAnimations({ subtree: true }).map(a => a.finished)));
}

/** Switches a HUD option in the Layers panel: the chart takes it at once. */
async function setHudOption(page, name, on) {
    await layersButton(page).click();
    const panel = page.locator('.chart-panel');
    await panel.locator('.section-toggle', { hasText: 'HUDs' }).click();
    await panel.getByRole('checkbox', { name: new RegExp(`^${name}`) }).setChecked(on);
    await layersButton(page).click();
    await expect(panel).toHaveCount(0);
}

/** Every visible control in the alarm banner stack takes a tap. */
async function expectBannerTappable(page) {
    const controls = page.locator('.alarm-banner-stack').locator('button, [role="button"]');
    let checked = 0;
    for (const control of await controls.all()) {
        if (!await control.isVisible()) continue;
        await expectTappable(control, `banner control "${(await control.textContent()).trim().slice(0, 40)}"`);
        checked++;
    }
    expect(checked, 'banner controls checked').toBeGreaterThan(0);
}

/**
 * Adds points on the left of the chart, spread over the band between
 * the alarm banner and the edit bar so no tap lands on either (the
 * waypoint list and the lifted cards sit on the right).
 */
async function addPoints(page, count) {
    const map = await page.locator('#mapDiv').boundingBox();
    const banner = await page.locator('.alarm-banner-stack').boundingBox();
    const bar = await page.locator('.route-edit-bar').boundingBox();
    const top = Math.max(map.y, banner ? banner.y + banner.height : 0) + 24;
    const bottom = Math.min(map.y + map.height, bar.y) - 24;
    for (let i = 0; i < count; i++) {
        const y = bottom - (bottom - top) * (i + 0.5) / count;
        await page.mouse.click(map.x + map.width * (0.15 + 0.05 * i), y);
    }
    await expect(page.locator('.route-edit-list-count')).toHaveText(String(count));
}

/**
 * Waits until the map page has rendered `state` (none / holding /
 * dragging) from its own data tick (Map.razor's data-anchor-state), so
 * a later delta is a separate tick rather than part of the page start.
 */
async function expectPageAnchorState(page, state) {
    await expect(page.locator('.map-container')).toHaveAttribute('data-anchor-state', state);
}

/** True when the banner stack sits in the lower half of the viewport. */
async function bannerAtBottom(page, vp) {
    const box = await page.locator('.alarm-banner-stack').boundingBox();
    return box.y > vp.height / 2;
}

test.describe('Alarm banner while editing a route or region', () => {
    for (const { name, compact } of [{ name: 'phone', compact: true }, { name: 'iPad', compact: false }]) {
        const viewports = BANNER_VIEWPORTS.filter(vp => vp.compact === compact);
        test.describe(name, () => {
            const [{ width, height }] = viewports;
            test.use({ viewport: { width, height }, hasTouch: true, isMobile: compact });

            // First SHALLOW (1.5 m under the 3.0 m threshold) with the
            // autopilot engaged in AUTO, drawing a route and a region
            // (which shares the edit bar). Save needs 2 route waypoints,
            // 3 region vertices. Then, without the autopilot card, a
            // dragging anchor: its alarm in the banner and its card lifted
            // above the edit bar, alone and with SHALLOW on top (dragging
            // into the shallows), which adds the "+1 more" row.
            test('SHALLOW and anchor drag: banner, edit bar, anchor card and autopilot Stby', async ({ page }) => {
                test.setTimeout(120_000);
                const signalk = await openMap(page, viewports[0], buildDelta({ depth: 1.5 }));
                await setHudOption(page, 'Autopilot card', true);
                const banner = page.locator('.alarm-banner-stack > .alarm-banner').first();
                const cases = viewports.flatMap(vp => [
                    { ...vp, name: `${vp.name}, Route`, kind: 'Route', points: 2 },
                    { ...vp, name: `${vp.name}, Region`, kind: 'Region', points: 3 },
                ]);

                await atEachViewport(page, cases, async ({ kind, points, ...vp }) => {
                    await expect(banner).toContainText('SHALLOW');
                    // Outside editing a phone keeps the banner in the thumb zone.
                    expect(await bannerAtBottom(page, vp), 'banner at the bottom before editing').toBe(vp.compact);

                    await startEdit(page, kind);
                    await addPoints(page, points);
                    await expect(banner).toContainText('SHALLOW');

                    const bar = page.locator('.route-edit-bar');
                    await expectTappable(bar.locator('.map-btn', { hasText: 'Cancel' }), 'Cancel');
                    await expectTappable(bar.locator('.map-btn', { hasText: /^\s*Save\s*$/ }), 'Save');
                    await expectBannerTappable(page);
                    const stby = page.locator('.hud-stack-br > .autopilot-panel.ap-engaged .ap-mode-btn', { hasText: 'Stby' });
                    await expectTappable(stby, 'autopilot Stby');
                    // The waypoint list starts below the banner, so its
                    // header (the only way to open it) takes a tap. On a
                    // landscape phone the autopilot card draws over the
                    // list by design (Stby wins, see app.css).
                    if (kind === 'Route' && vp.height > 440) {
                        await expectTappable(page.locator('.route-edit-list-header'), 'waypoint list header');
                    }

                    // The whole banner is on screen and clear of the edit bar.
                    const bannerBox = await page.locator('.alarm-banner-stack').boundingBox();
                    expect(bannerBox.y >= 0 && bannerBox.y + bannerBox.height <= vp.height,
                        'banner inside the viewport').toBe(true);
                    expect(overlaps(bannerBox, await bar.boundingBox()), 'banner overlaps .route-edit-bar').toBe(false);

                    // Back to its place once editing ends.
                    await discardEdit(page, kind);
                    expect(await bannerAtBottom(page, vp), 'banner at the bottom after editing').toBe(vp.compact);
                });

                await setHudOption(page, 'Autopilot card', false);
                signalk.send(selfDelta([...ANCHOR_DRAGGING, { path: 'environment.depth.belowTransducer', value: 6.4 }]));
                const stack = page.locator('.alarm-banner-stack');
                const bannerClears = async ({ depth, ...vp }) => {
                    await expect(stack).toContainText('ANCHOR DRAG');
                    if (depth < 3) await expect(stack).toContainText('SHALLOW');
                    else await expect(stack).not.toContainText('SHALLOW');

                    await startEdit(page);
                    const card = page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm');
                    await expectTappable(card, 'anchor alarm card');
                    await expectTappable(page.locator('.route-edit-bar .map-btn', { hasText: 'Cancel' }), 'Cancel');
                    await expectBannerTappable(page);

                    const bannerBox = await stack.boundingBox();
                    expect(overlaps(bannerBox, await page.locator('.route-edit-bar').boundingBox()),
                        'banner overlaps .route-edit-bar').toBe(false);
                    // A landscape phone has about 200 px above the edit
                    // bar. Two alarms (banner plus "+1 more") and the
                    // anchor card need a little more, so there the banner
                    // draws over the card's top edge; the card still
                    // takes a tap (checked above). The depth strip stacks
                    // above the anchor card, which lifts it into the
                    // banner's band there.
                    if (!(depth < 3 && vp.height <= 440)) {
                        expect(overlaps(bannerBox, await card.boundingBox()), 'banner overlaps the anchor card').toBe(false);
                    }
                    if (vp.height > 440) {
                        expect(overlaps(bannerBox, await page.locator('.hud-safety-strip').boundingBox()),
                            'banner overlaps .hud-safety-strip').toBe(false);
                    }
                    await cancelEmptyEdit(page);
                };
                await atEachViewport(page, viewports.map(vp => ({ ...vp, depth: 6.4 })), bannerClears);
                signalk.send(selfDelta([{ path: 'environment.depth.belowTransducer', value: 1.5 }]));
                await atEachViewport(page, viewports.map(vp => ({ ...vp, name: `${vp.name}, with SHALLOW`, depth: 1.5 })), bannerClears);
            });
        });
    }
});

// A chart dialog has its buttons at its foot, where a phone keeps the banner:
// the banner goes under the topbar and the dialog keeps below it. A banner
// that jumps takes no taps for a moment, which its ::before shows.
test.describe('Alarm banner while a chart dialog is open', () => {
    const viewports = [
        { name: 'phone-portrait', width: 375, height: 667 },
        { name: 'phone-landscape', width: 667, height: 375 },
    ];
    const [{ width, height }] = viewports;
    test.use({ viewport: { width, height }, hasTouch: true, isMobile: true });

    test('two alarms: Hazard, Save and the banner take a tap, and a refused save is told in view', async ({ page, pageErrors }) => {
        pageErrors.allow(/status of 500 .*\/resources\/regions/);
        await page.route(/\/signalk\/v2\/api\/resources\/regions(\/[^?]*)?$/, route =>
            route.request().method() === 'GET' ? fulfillJson(route, 200, {}) : fulfillJson(route, 500, { message: 'disk full' }));
        // The guard's animations as they start, by name: it lasts half a second,
        // too short to be caught by looking.
        await page.addInitScript(() => {
            window.guards = [];
            document.addEventListener('animationstart', e => {
                if (e.pseudoElement === '::before' && e.animationName.startsWith('alarm-settle')) window.guards.push(e.animationName);
            });
        });
        await openMap(page, viewports[0], buildDelta({
            depth: 1.5,
            extra: [{ path: 'notifications.environment.wind', value: { state: 'alarm', method: ['visual'], message: 'Gale' } }],
        }));

        await atEachViewport(page, viewports, async () => {
            const stack = page.locator('.alarm-banner-stack');
            await expect(stack.locator('.alarm-banner')).toHaveCount(2);
            // By where it starts: the two rows of a landscape phone begin above the middle.
            const underTopbar = async () => (await stack.boundingBox()).y < 60;
            expect(await underTopbar(), 'banner under the topbar before the dialog').toBe(false);

            await page.evaluate(() => { window.guards.length = 0; });
            await chooseAdd(page, 'Region');
            const dialog = page.locator('.waypoint-dialog');
            await expect(dialog).toBeVisible();
            await expect.poll(() => page.evaluate(() => window.guards), { message: 'guard after opening' }).toContain('alarm-settle-7');
            expect(await underTopbar(), 'banner under the topbar with the dialog up').toBe(true);

            const save = dialog.getByRole('button', { name: 'Save', exact: true });
            await expectTappable(dialog.locator('.route-edit-hazard'), 'Hazard');
            await expectTappable(save, 'Save');
            await expectBannerTappable(page);

            await save.click();
            const toast = page.locator('.toast-item', { hasText: 'disk full' });
            await expect(toast).toBeVisible();
            await expect.poll(async () => overlaps(await toast.boundingBox(), await stack.boundingBox()),
                { message: 'toast under the banner' }).toBe(false);
            await toast.click();
            await expect(toast).toHaveCount(0);

            await page.evaluate(() => { window.guards.length = 0; });
            await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
            await expect(dialog).toHaveCount(0);
            await expect.poll(() => page.evaluate(() => window.guards), { message: 'guard after closing' }).toContain('alarm-settle');
            expect(await underTopbar(), 'banner under the topbar after the dialog').toBe(false);
        });
    });
});

// On a low chart an open dialog reaches up to where the chips of snoozed alarms
// are. The dialog has the taps there, and the chips are back once it is closed.
test.describe('Snooze chips while a chart dialog is open', () => {
    const vp = { name: 'phone-landscape-low', width: 844, height: 300 };
    test.use({ viewport: { width: vp.width, height: vp.height }, hasTouch: true, isMobile: true });

    test('the dialog is over the chips, and its buttons line up with its fields', async ({ page }) => {
        const alarms = ['Engine temperature high', 'Engine oil pressure low'];
        await openMap(page, vp, buildDelta({
            depth: 12,
            extra: alarms.map((message, i) => ({
                path: `notifications.propulsion.main.sensor${i}`, value: { state: 'alarm', method: ['visual'], message },
            })),
        }));
        const chips = page.locator('.snooze-chip');
        for (let i = 0; i < alarms.length; i++) {
            await page.locator('.alarm-banner-stack .alarm-snooze', { hasText: 'Snooze' }).first().click();
            await expect(chips).toHaveCount(i + 1);
        }
        await expectTappable(chips.last(), 'chip');

        await chooseAdd(page, 'Region');
        const dialog = page.locator('.waypoint-dialog');
        await expect(dialog).toBeVisible();
        // What takes a tap in the middle of each piece of a chip that the dialog shares.
        const onTop = await chips.evaluateAll(els => {
            const box = document.querySelector('.waypoint-dialog').getBoundingClientRect();
            return els.map(el => el.getBoundingClientRect()).flatMap(r => {
                const [left, right] = [Math.max(r.left, box.left), Math.min(r.right, box.right)];
                const [top, bottom] = [Math.max(r.top, box.top), Math.min(r.bottom, box.bottom)];
                if (right - left < 4 || bottom - top < 4) return [];
                const at = document.elementFromPoint((left + right) / 2, (top + bottom) / 2);
                return [at?.closest('.waypoint-dialog, .snooze-chip')?.classList[0]];
            });
        });
        expect(onTop.length, 'chips that reach into the dialog').toBeGreaterThan(0);
        expect(new Set(onTop)).toEqual(new Set(['waypoint-dialog']));

        const cancel = dialog.getByRole('button', { name: 'Cancel', exact: true });
        const left = async locator => (await locator.boundingBox()).x;
        expect(await left(cancel)).toBeCloseTo(await left(dialog.getByLabel('Region name')), 0);

        await cancel.click();
        await expect(dialog).toHaveCount(0);
        await expectTappable(chips.last(), 'chip after the dialog');
    });
});

// During an anchor-drag alarm a phone's banner would sit on the bottom
// band, over the anchor alarm card (the tap that opens the set-radius
// panel) and then over the panel itself. While the card is up the
// banner sits under the topbar instead: the card takes a real tap, and
// every radius chip, the chain input, Set, Close, the banner's own
// controls and the autopilot's Stby take one too.
test.describe('Alarm banner during an anchor drag', () => {
    const viewports = BANNER_VIEWPORTS.filter(vp => vp.compact);
    const [{ width, height }] = viewports;
    test.use({ viewport: { width, height }, hasTouch: true, isMobile: true });

    // The anchor is set and holding first; the drag arrives
    // seconds later in its own delta, as on a boat, so the page
    // must pick it up from a data tick, not from its first render.
    test('anchor card opens set-radius; chips, Set, Close, banner and Stby take a tap', async ({ page }) => {
        await page.addInitScript(() => {
            localStorage.setItem('ona.showAutopilotHud.v1', 'true');
        });
        const signalk = await openMap(page, viewports[0], buildDelta({ depth: 6.4, extra: ANCHOR_HOLDING }));

        await atEachViewport(page, viewports, async (vp) => {
            signalk.send(selfDelta(ANCHOR_HOLDING));
            await expect(page.locator('.hud-stack-bc > .anchor-panel')).toBeVisible();
            await expect(page.locator('.alarm-banner')).toHaveCount(0);
            await expectPageAnchorState(page, 'holding');
            signalk.send(selfDelta(ANCHOR_DRAGGING));

            const stack = page.locator('.alarm-banner-stack');
            await expect(stack).toContainText('ANCHOR DRAG');
            await expect(page.locator('.page')).toHaveClass(/\bpage-map-anchor-dragging\b/);
            expect(await bannerAtBottom(page, vp), 'banner at the bottom with the anchor card up').toBe(false);

            const stby = page.locator('.hud-stack-br > .autopilot-panel.ap-engaged .ap-mode-btn', { hasText: 'Stby' });
            const depthCard = page.locator('.hud-stack-bl > .hud-card').first();
            const expectBannerClear = async (what) => {
                const bannerBox = await stack.boundingBox();
                expect(overlaps(bannerBox, await stby.boundingBox()), `banner overlaps Stby (${what})`).toBe(false);
                expect(overlaps(bannerBox, await depthCard.boundingBox()), `banner overlaps the depth card (${what})`).toBe(false);
            };
            await expectBannerTappable(page);
            await expectBannerClear('card up');
            await expectTappable(stby, 'autopilot Stby');

            const card = page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm');
            await expectTappable(card, 'anchor alarm card');
            await card.click();
            const panel = page.locator('.anchor-edit-bar');
            await expect(panel).toBeVisible();

            const chips = panel.locator('.anchor-edit-chips > .map-btn');
            expect(await chips.count(), 'radius chips').toBeGreaterThan(1);
            for (const chip of await chips.all()) {
                await expectTappable(chip, `radius chip "${(await chip.textContent()).trim()}"`);
            }
            await expectTappable(panel.locator('.anchor-edit-chain-input'), 'chain length');
            await expectTappable(panel.locator('.anchor-edit-set'), 'Set');
            const close = panel.locator('.map-btn', { hasText: /^\s*Close\s*$/ });
            await expectTappable(close, 'Close');
            await expectBannerTappable(page);
            expect(overlaps(await stack.boundingBox(), await panel.boundingBox()),
                'banner overlaps the anchor panel').toBe(false);
            await expectBannerClear('panel open');

            // Still dragging after Close: the banner stays up top and
            // the card stays reachable.
            await close.click();
            await expect(panel).toHaveCount(0);
            expect(await bannerAtBottom(page, vp), 'banner at the bottom after Close').toBe(false);
            await expectTappable(card, 'anchor alarm card after Close');
        });
    });

    // The drag ends (the boat swings back inside the radius) while
    // SHALLOW keeps a banner up: on a phone it returns to the
    // thumb zone.
    test('drag clears: the banner returns to the bottom', async ({ page }) => {
        const signalk = await openMap(page, viewports[0], buildDelta({ depth: 1.5, extra: ANCHOR_DRAGGING }));
        const stack = page.locator('.alarm-banner-stack');

        await atEachViewport(page, viewports, async (vp) => {
            signalk.send(selfDelta(ANCHOR_DRAGGING));
            await expect(stack).toContainText('SHALLOW');
            await expect(page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm')).toBeVisible();
            await expectPageAnchorState(page, 'dragging');
            await expect(page.locator('.page')).toHaveClass(/\bpage-map-anchor-dragging\b/);
            expect(await bannerAtBottom(page, vp), 'banner at the bottom while dragging').toBe(false);
            signalk.send(selfDelta(ANCHOR_HOLDING));

            await expect(page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm')).toHaveCount(0);
            await expect(page.locator('.page')).not.toHaveClass(/\bpage-map-anchor-dragging\b/);
            await expect(stack).toContainText('SHALLOW');
            expect(await bannerAtBottom(page, vp), 'banner at the bottom once the drag clears').toBe(true);
        });
    });
});

// While the phone banner sits under the topbar (here: editing a route
// with SHALLOW up), toasts drop in below it instead of behind it: the
// "Navigation stopped" toast and its Undo stay visible and tappable.
test.describe('Toasts below the alarm banner', () => {
    const vp = BANNER_VIEWPORTS.find(v => v.name === 'iphone-portrait');
    test.use({
        viewport: { width: vp.width, height: vp.height },
        hasTouch: true,
        isMobile: true,
    });

    test(`Undo toast clears the banner while editing (${vp.name})`, async ({ page }) => {
        // An active destination so Stop navigation (and its Undo toast)
        // is offered.
        await openMap(page, vp, buildDelta({
            depth: 1.5,
            extra: [{ path: 'navigation.course.nextPoint.position', value: { latitude: 43.25, longitude: -7.55 } }],
        }));
        await expect(page.locator('.alarm-banner-stack')).toContainText('SHALLOW');
        await startEdit(page);
        expect(await bannerAtBottom(page, vp), 'banner at the bottom while editing').toBe(false);

        await page.locator('.ctrl-btn', { has: page.locator('.ctrl-lbl', { hasText: 'More' }) }).click();
        const stop = page.locator('.ctrl-more-item', { hasText: /^\s*(Stop navigation|Confirm stop\?)\s*$/ });
        await stop.click();
        await expect(stop).toContainText('Confirm stop?');
        await stop.click();

        const toast = page.locator('.toast-item', { hasText: 'Navigation stopped' });
        await expect(toast).toBeVisible();
        expect(overlaps(await toast.boundingBox(), await page.locator('.alarm-banner-stack').boundingBox()),
            'toast overlaps the alarm banner').toBe(false);
        await expectTappable(toast.locator('.toast-action', { hasText: 'Undo' }), 'Undo');
        await expectBannerTappable(page);
    });
});

// On a tablet held upright the banner, the snooze chips and the toasts share
// the band under the topbar, and the banner grows with every alarm.
test.describe('Toasts and snooze chips below the alarm banner on an upright tablet', () => {
    const vp = { name: 'ipad-air-portrait', width: 820, height: 1180 };
    test.use({ viewport: { width: vp.width, height: vp.height }, hasTouch: true });

    test('two alarms, a snooze chip and an Undo toast keep clear of each other', async ({ page }) => {
        const signalk = await openMap(page, vp, buildDelta({
            depth: 1.5,
            extra: [{ path: 'navigation.course.nextPoint.position', value: { latitude: 43.25, longitude: -7.55 } }],
        }));
        const banner = page.locator('.alarm-banner-stack');
        await expect(banner).toContainText('SHALLOW');
        signalk.send(selfDelta([{ path: 'notifications.propulsion.main.temperature',
            value: { state: 'alarm', method: ['visual'], message: 'Engine temperature high' } }]));
        await banner.locator('.alarm-banner', { hasText: 'Engine temperature high' })
            .locator('.alarm-snooze', { hasText: 'Snooze' }).click();
        const chips = page.locator('.snooze-chips');
        await expect(chips.locator('.snooze-chip')).toHaveCount(1);
        signalk.send(selfDelta(ANCHOR_DRAGGING));
        await expect(banner.locator('.alarm-banner')).toHaveCount(2);

        // Held to a second tap, which the title announces.
        const stop = page.locator('.map-controls .ctrl-btn[title*="stop navigation" i]');
        await stop.click();
        await expect(stop).toHaveAttribute('title', /Tap again/);
        await stop.click();

        const toast = page.locator('.toast-item', { hasText: 'Navigation stopped' });
        await expect(toast).toBeVisible();
        // The toast slides in from the side; measure it at rest.
        await toast.evaluate(el => Promise.all(el.getAnimations().map(a => a.finished)));
        const boxes = {
            banner: await banner.boundingBox(),
            chip: await chips.locator('.snooze-chip').boundingBox(),
            toast: await toast.boundingBox(),
        };
        expect(overlaps(boxes.chip, boxes.banner), 'chip under the banner').toBe(false);
        expect(overlaps(boxes.toast, boxes.banner), 'toast under the banner').toBe(false);
        expect(overlaps(boxes.toast, boxes.chip), 'toast over the chip').toBe(false);
        await expectTouchTargets(page, '.toast-action, .snooze-chip, .alarm-banner-stack button');
        await expectTappable(toast.locator('.toast-action', { hasText: 'Undo' }), 'Undo');
    });
});

// An anchor drag with the full autopilot card up, not editing. The
// centred anchor card and the bottom-right autopilot card share the
// lower half of the map; on a landscape phone neither may cover the
// other: every autopilot control (Stby, the engage modes, the nudges)
// and the whole anchor card take a tap, and both stay on the map. The
// anchor card also keeps clear of the left corner cards (SOG / COG, and
// depth, also in big type or expanded) wherever the room between the
// corners allows. On a 667 px landscape phone it does not; there the
// anchor card runs over the left corners by design (app.css), so only
// the autopilot and anchor checks apply. A corner card the helm taps
// open still draws over everything, the anchor card included. Portrait is
// the control, where the corner stack already sits above the anchor card.
const ANCHOR_BESIDE_AUTOPILOT = [
    { name: 'iphone-portrait', width: 393, height: 852, clearsLeft: true },
    { name: 'iphone-landscape', width: 852, height: 393, clearsLeft: true },
    { name: 'iphone-landscape-depth-expanded', width: 852, height: 393, expandDepth: true, clearsLeft: true },
    { name: 'phone-667-landscape', width: 667, height: 375, clearsLeft: false },
    { name: 'phone-667-landscape-depth-expanded', width: 667, height: 375, expandDepth: true, clearsLeft: false },
];
const BIG_ANCHOR_BESIDE_AUTOPILOT = [
    { name: 'iphone-landscape-big', width: 852, height: 393, clearsLeft: true },
    { name: 'phone-667-landscape-big', width: 667, height: 375, clearsLeft: false },
];

test.describe('Anchor drag beside the autopilot card', () => {
    const [{ width, height }] = ANCHOR_BESIDE_AUTOPILOT;
    test.use({ viewport: { width, height }, hasTouch: true, isMobile: true });

    test('anchor card and every autopilot control take a tap, in normal and big type', async ({ page }) => {
        test.setTimeout(120_000);
        await page.addInitScript(() => {
            localStorage.setItem('ona.showAutopilotHud.v1', 'true');
        });
        await openMap(page, ANCHOR_BESIDE_AUTOPILOT[0], buildDelta({ depth: 6.4, extra: ANCHOR_DRAGGING }));
        const card = page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm');
        const ap = page.locator('.hud-stack-br > .autopilot-panel.ap-engaged');
        const depth = page.locator('.hud-stack-bl > .hud-card').first();

        const check = async (vp) => {
            await expectAnchorDrag(page);
            await expect(ap).toBeVisible();
            if (vp.expandDepth) {
                await depth.click();
                await expect(depth).toHaveClass(/\bhud-panel-expanded\b/);
                // The anchor card moves clear of the wider card shortly after.
                await twoFrames(page);
                await twoFrames(page);
            }

            const map = await page.locator('.map-container').boundingBox();
            for (const [what, locator] of [['anchor card', card], ['autopilot card', ap]]) {
                const box = await locator.boundingBox();
                expect(box.x >= map.x - 1 && box.y >= map.y - 1
                    && box.x + box.width <= map.x + map.width + 1
                    && box.y + box.height <= map.y + map.height + 1,
                    `${what} lies inside the map`).toBe(true);
            }
            const cardBox = await card.boundingBox();
            expect(overlaps(cardBox, await ap.boundingBox()),
                'anchor card overlaps the autopilot card').toBe(false);
            if (vp.clearsLeft) {
                for (const corner of ['bl', 'tl']) {
                    for (const other of await page.locator(`.hud-stack-${corner} > *`).all()) {
                        const box = await other.boundingBox();
                        if (!box || box.width < 1) continue;
                        expect(overlaps(cardBox, box), `anchor card overlaps a .hud-stack-${corner} card`).toBe(false);
                    }
                }
            }

            // The whole card shows: its corners (inset past the
            // rounding) and centre hit the card, not a card over it.
            // A corner card the helm expanded draws over everything
            // until tapped closed (app.css), so it may cover a corner
            // of the anchor card, never its centre.
            const covered = await card.evaluate(el => {
                const r = el.getBoundingClientRect();
                const points = [[8, 8], [r.width - 8, 8], [8, r.height - 8],
                    [r.width - 8, r.height - 8], [r.width / 2, r.height / 2]];
                return points
                    .map(([x, y], i) => [x, y, document.elementFromPoint(r.x + x, r.y + y), i === points.length - 1])
                    .filter(([, , at, centre]) => !el.contains(at)
                        && (centre || !at?.closest('.hud-panel-expanded')))
                    .map(([x, y, at]) => `(${Math.round(x)}, ${Math.round(y)}): ${at?.tagName}.${at?.className}`);
            });
            expect(covered, 'points of the anchor card covered by another element').toEqual([]);

            await expectTappable(ap.locator('.ap-mode-btn', { hasText: 'Stby' }), 'autopilot Stby');
            for (const mode of ['Auto', 'Wind', 'Route']) {
                await expectTappable(ap.locator('.ap-engage-btn', { hasText: mode }), `autopilot ${mode}`);
            }
            for (const nudge of await ap.locator('.ap-btn').all()) {
                await expectTappable(nudge, `autopilot nudge "${(await nudge.textContent()).trim()}"`);
            }
            await expectTappable(card, 'anchor alarm card');

            if (vp.expandDepth) {
                await depth.click();
                await expect(depth).not.toHaveClass(/\bhud-panel-expanded\b/);
            }
        };
        await atEachViewport(page, ANCHOR_BESIDE_AUTOPILOT, check);
        await setHudOption(page, 'Big screen mode', true);
        await expect(page.locator('.page')).toHaveClass(/\bpage-big-type\b/);
        await atEachViewport(page, BIG_ANCHOR_BESIDE_AUTOPILOT, check);
    });
});

// The Layers panel opens from the control bar's Layers button, not from
// the map's right edge. With anchor watch on, a notebook or tablet has
// room to open it above the anchor card, and above the bottom-right
// cards (heading, autopilot) wherever the bar runs under them (the
// tablets in portrait); without room above those (a 1024 px iPad, a
// small window) it slides left clear of them, never over the
// bottom-left depth card; a landscape phone has not, so it pops over
// flush above the bar; a map under 720 px (a portrait phone, a small
// tablet) gets a bottom sheet over at most 60 % of the map. The panel
// stays inside the map, and opening it leaves the chart where it is. An
// alarm still draws over the open panel and takes a tap.
// iPads are touch (coarse pointer: the wider bar and larger cards that
// bring the two together), phones touch with the mobile viewport.
// One app start per scene: its viewports share the device and the type size.
const LAYERS_SCENES = [
    {
        name: 'window', touch: false, phone: false, viewports: [
            { name: 'notebook', width: 1440, height: 900 },
            // A small desktop window (756 x 652 map beside the collapsed
            // sidebar): no room above the right corner, so the panel slides
            // left, and the depth card bounds how far. Its sections are opened
            // so it is as wide as it gets and has to narrow.
            { name: 'window-820', width: 820, height: 700, expand: true },
        ],
    },
    {
        // A slightly narrower window in Big screen mode: the wider panel
        // still slides all the way clear of the bottom-right cards,
        // narrowing between the corners rather than stopping short.
        name: 'window in Big screen mode', touch: false, phone: false, bigType: true,
        viewports: [{ name: 'window-800-big', width: 800, height: 700, expand: true }],
    },
    {
        name: 'tablet', touch: true, phone: false, viewports: [
            { name: 'ipad-landscape', width: 1194, height: 834 },
            { name: 'ipad-portrait', width: 834, height: 1194 },
            { name: 'ipad-1024', width: 1024, height: 768 },
            // Its map is narrow enough for the sheet.
            { name: 'ipad-mini-portrait', width: 744, height: 1133 },
        ],
    },
    {
        // The widest map. A touchscreen this wide starts in Big screen mode.
        name: 'helm', touch: true, phone: false,
        viewports: [{ name: 'helm-2560', width: 2560, height: 1080 }],
    },
    {
        name: 'phone', touch: true, phone: true, viewports: [
            { name: 'iphone-landscape', width: 852, height: 393 },
            { name: 'iphone-portrait', width: 393, height: 852 },
            { name: 'phone-375', width: 375, height: 667 },
        ],
    },
];

/** Where the chart is and its size. Not the pan transform: Follow pans
 * after a moving boat. */
const chartPosition = page => page.evaluate(() => {
    const { x, y, width, height } = document.querySelector('.map-viewport').getBoundingClientRect();
    const chart = document.getElementById('mapDiv');
    return { x, y, width, height, chartWidth: chart.offsetWidth, chartHeight: chart.offsetHeight };
});

/**
 * Opens the Layers panel (with `expand`, every section in it too), checks
 * that the chart stays where it is, and returns the boxes the checks need.
 */
async function openLayers(page, { expand = false } = {}) {
    const chartBefore = await chartPosition(page);
    await layersButton(page).click();
    await expect(page.locator('.chart-panel')).toBeVisible();
    expect(await chartPosition(page), 'the chart stays where it is').toEqual(chartBefore);
    await expect(layersButton(page)).toHaveClass(/\bactive\b/);
    if (expand) {
        for (const toggle of await page.locator('.chart-panel .section-toggle').all()) {
            await toggle.click();
        }
    }
    return {
        panel: await page.locator('.chart-panel').boundingBox(),
        button: await layersButton(page).boundingBox(),
        bar: await page.locator('.map-controls').boundingBox(),
        map: await page.locator('.map-container').boundingBox(),
    };
}

/** Closes the Layers panel with the button that opened it. */
async function closeLayers(page) {
    await layersButton(page).click();
    await expect(page.locator('.chart-panel')).toHaveCount(0);
}

test.describe('Layers panel opens from its button', () => {
    for (const { name, touch, phone, bigType, viewports } of LAYERS_SCENES) {
        test.describe(name, () => {
            const [{ width, height }] = viewports;
            test.use({ viewport: { width, height }, hasTouch: touch, isMobile: phone });
            if (bigType) {
                test.beforeEach(({ page }) => page.addInitScript(() => localStorage.setItem('ona.bigType.v1', 'true')));
                test.afterEach(({ page }) => expect(page.locator('.page')).toHaveClass(/\bpage-big-type\b/));
            }

            test('it opens from the button with anchor watch on, and an alarm draws over it', async ({ page }) => {
                test.setTimeout(120_000);
                const signalk = await openMap(page, viewports[0], buildDelta({ depth: 8 }));
                const sendDepth = value => signalk.send(selfDelta([{ path: 'environment.depth.belowTransducer', value }]));
                const banner = page.locator('.alarm-banner-stack > .alarm-banner').first();

                await atEachViewport(page, viewports.map(vp => ({ ...vp, name: `${vp.name}, alarm` })), async () => {
                    // Under the 3.0 m threshold.
                    sendDepth(2.0);
                    await expect(banner).toContainText('SHALLOW');
                    await openLayers(page);

                    await expectBannerTappable(page);
                    await banner.locator('.alarm-mute').click();
                    await expect(banner.locator('.alarm-muted')).toBeVisible();
                    await expect(page.locator('.chart-panel')).toBeVisible();

                    // Mute ends with the alarm.
                    await closeLayers(page);
                    sendDepth(8);
                    await expect(banner).toHaveCount(0);
                });

                // The full autopilot card widens the bottom-right corner,
                // so on a 1024 px iPad the bar reaches under it too.
                if (!phone) await setHudOption(page, 'Autopilot card', true);
                signalk.send(selfDelta(ANCHOR_HOLDING));
                const anchorCard = page.locator('.hud-stack-bc > .anchor-panel');

                await atEachViewport(page, viewports, async (vp) => {
                    await expect(anchorCard).toBeVisible();
                    // The page publishes the button's offset, which places the
                    // panel, as the button stands (hudLayout.js).
                    await expect.poll(() => page.evaluate(() => {
                        const map = document.querySelector('.map-container');
                        const button = map.querySelector('.ctrl-btn-layers').getBoundingClientRect();
                        const offset = Math.max(0, map.getBoundingClientRect().right - button.right);
                        return Math.abs(parseFloat(map.style.getPropertyValue('--layers-btn-right')) - offset);
                    }), 'the published Layers button offset').toBeLessThanOrEqual(1);
                    const { panel, button, bar, map } = await openLayers(page, { expand: !!vp.expand });
                    const visibleBoxes = async (selector) => {
                        const out = [];
                        for (const el of await page.locator(selector).all()) {
                            const box = await el.boundingBox();
                            if (box && box.width >= 1) out.push(box);
                        }
                        return out;
                    };
                    const cornerBoxes = await visibleBoxes('.hud-stack-br > .hud-card');
                    const leftCornerBoxes = await visibleBoxes('.hud-stack-bl > .hud-card');

                    expect(overlaps(panel, bar), 'panel covers the control bar').toBe(false);
                    const panelBottom = panel.y + panel.height;
                    const panelRight = panel.x + panel.width;
                    expect(panel.y >= map.y - 1 && panelBottom <= map.y + map.height + 1, 'panel height fits the map').toBe(true);
                    expect(panel.x >= map.x - 1 && panelRight <= map.x + map.width + 1, 'panel width fits the map').toBe(true);
                    // The layout follows the map's width (the sidebar takes
                    // some of the viewport), never the viewport's. A bar wider
                    // than the map (ipad-portrait) puts the button past the map
                    // edge; the panel then stays clamped inside the map.
                    const barInMap = bar.x >= map.x - 1 && bar.x + bar.width <= map.x + map.width + 1;
                    // With no room above the bottom-right cards the panel slides
                    // left just clear of them instead of staying on the button.
                    const slidClear = cornerBoxes.length > 0
                        && cornerBoxes.every(box => panelRight <= box.x + 1);
                    if (map.width >= 720 && barInMap) {
                        // Over the button with its right edge on the button's.
                        const onButton = Math.abs(panelRight - (button.x + button.width)) <= 2
                            && panel.x < button.x + button.width;
                        expect(onButton || slidClear, 'panel neither on the button nor slid clear of the corner').toBe(true);
                    } else {
                        // Sliding happens only from 720 px up; a phone's panel
                        // is always over the button.
                        const overButton = panel.x < button.x + button.width && panelRight > button.x;
                        expect(overButton || (map.width >= 720 && slidClear),
                            'panel neither over the Layers button nor slid clear of the corner').toBe(true);
                    }
                    if (!phone && map.width >= 720) {
                        const card = await anchorCard.boundingBox();
                        expect(panelBottom, 'panel opens above the anchor card').toBeLessThanOrEqual(card.y + 1);
                        // Depth, heading, autopilot: the bottom corner
                        // readouts stay in view beside or below the open panel.
                        expect(cornerBoxes.length, 'bottom-right cards shown').toBeGreaterThan(0);
                        for (const box of cornerBoxes) {
                            expect(overlaps(panel, box), 'panel covers a bottom-right card').toBe(false);
                        }
                        expect(leftCornerBoxes.length, 'bottom-left cards shown').toBeGreaterThan(0);
                        for (const box of leftCornerBoxes) {
                            expect(overlaps(panel, box), 'panel covers a bottom-left card').toBe(false);
                        }
                    } else if (vp.width > vp.height) {
                        expect(bar.y - panelBottom, 'panel flush above the bar').toBeLessThanOrEqual(8);
                        expect(bar.y - panelBottom).toBeGreaterThanOrEqual(0);
                    } else {
                        expect(panel.height, 'sheet taller than 60 % of the map').toBeLessThanOrEqual(0.6 * map.height + 1);
                        expect(bar.y - panelBottom, 'sheet flush above the bar').toBeLessThanOrEqual(8);
                        // Full width: the same HUD edge inset on both sides.
                        const leftInset = panel.x - map.x;
                        const rightInset = map.x + map.width - (panel.x + panel.width);
                        expect(Math.abs(leftInset - rightInset), 'sheet spans the map').toBeLessThanOrEqual(1);
                        expect(leftInset, 'sheet spans the map').toBeLessThanOrEqual(16);
                    }
                    await closeLayers(page);
                });
            });
        });
    }
});

test.describe('The control bar in Big screen mode', () => {
    test.use({ hasTouch: true });

    test('has every control in reach on a tablet, and the chart never shifts', async ({ page }) => {
        await page.addInitScript(() => {
            localStorage.setItem('ona.bigType.v1', 'true');
            // Its button would change its word when the boat's position comes.
            localStorage.setItem('ona.followBoat.v1', 'false');
            // With the race timer: as many buttons as there are.
            localStorage.setItem('ona.sailingMode.v1', 'race');
        });
        await openMap(page, { width: 1600, height: 1180 }, buildDelta({ depth: 6.4, extra: [
            { path: 'navigation.course.nextPoint.position', value: { latitude: 54.5, longitude: 10.2 } },
        ] }));
        const controls = page.locator('.map-controls');
        const shown = () => controls.locator('.ctrl-btn:visible').locator('.ctrl-lbl').allTextContents();
        await expect.poll(shown).toContain('Stop nav');
        const label = text => text.replace(/\s*\(\w\)$/, '');
        const all = (await shown()).map(label).filter(l => l !== 'More');
        expect(all).toEqual(expect.arrayContaining(['Free', 'Centre', 'Anchor', 'MOB', 'Fit', 'Add', 'Measure', 'Race', 'Layers']));
        // The names they have in the menu.
        const inMenu = { Anchor: 'Drop anchor', 'Stop nav': 'Stop navigation', Fit: 'Fit track', Add: 'Add waypoint' };
        const map = page.locator('.map-container');

        for (const width of [768, 784, 820, 834, 868, 900, 1024]) {
            await page.setViewportSize({ width, height: 1180 });
            await twoFrames(page);
            const box = await map.boundingBox();
            const inside = r => r.x >= box.x && r.x + r.width <= box.x + box.width && r.y >= box.y;
            const bar = (await shown()).map(label);
            await controls.locator('.ctrl-btn', { hasText: 'More' }).click();
            const menu = page.locator('.ctrl-more-menu');
            for (const name of all) {
                const control = bar.includes(name) ? controls.locator('.ctrl-btn:visible', { hasText: name })
                    : menu.locator('.ctrl-more-item:visible', { hasText: new RegExp(`${inMenu[name] ?? name}\\s*$`) });
                // On a compact map these two are left out.
                if (box.width < 720 && ['Centre', 'Fit'].includes(name)) continue;
                await control.scrollIntoViewIfNeeded();
                expect(inside(await control.boundingBox()), `${name} at ${width}`).toBe(true);
                await expectTappable(control, `${name} at ${width}`);
            }
            await controls.locator('.ctrl-btn', { hasText: 'More' }).click();
        }

        // Whatever lies over the chart's edge and takes the focus, the chart
        // stays.
        await controls.evaluate(el => { el.style.left = '100%'; });
        await controls.locator('.ctrl-btn-layers').focus();
        expect(await map.evaluate(el => el.scrollLeft), 'the chart has shifted').toBe(0);
    });
});
