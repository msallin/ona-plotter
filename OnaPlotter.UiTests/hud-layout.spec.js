// HUD layout spec.
//
// Captures screenshots of the chartplotter HUD across the device matrix
// (phone portrait/landscape, iPad portrait/landscape, notebook, helm
// console proxy) on Chromium + WebKit. Mocks the SignalK WebSocket so
// the cards render with deterministic values rather than `--`.
//
// The Blazor app connects to ws://localhost:3000/signalk/v1/stream by
// default. We intercept that WS via routeWebSocket() and reply with a
// canned delta containing realistic numbers (~5 kn SOG, 8.4 m depth,
// AWA 35deg / 9 kn AWS, etc). The HUDs read these and render normally.
//
// Run with: BASE_URL=http://localhost:5282 npx playwright test hud-layout.spec.js
// Screenshots land in ./screenshots/. Compare visually before/after a CSS
// change to evaluate the design.

import { test, expect } from '@playwright/test';
import { collectErrors } from './helpers.js';

// Viewport + variant matrix. The first six are the device targets at
// default density (.density-comfortable, no expand-all). The last two
// are 21.5" helm-console variants the user picks via Settings: bigger
// type via .density-helm-console, plus an "expand all HUDs" mode that
// shows every corner card in its expanded state. */
const VIEWPORTS = [
    { name: 'iphone-portrait',           width: 393,  height: 852 },
    { name: 'iphone-landscape',          width: 852,  height: 393 },
    { name: 'ipad-portrait',             width: 834,  height: 1194 },
    { name: 'ipad-landscape',            width: 1194, height: 834 },
    { name: 'notebook',                  width: 1440, height: 900 },
    { name: 'helm-console',              width: 1920, height: 1200 },
    { name: 'helm-console-big',          width: 1920, height: 1200, density: 'density-helm-console' },
    { name: 'helm-console-big-details',  width: 1920, height: 1200, density: 'density-helm-console', expandAll: true },
];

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
                // warning glyph, depth-danger digit colour. Path matches
                // SignalkClient.SelfFastTierPaths (belowTransducer, not
                // belowKeel which the app doesn't subscribe to).
                { path: 'environment.depth.belowTransducer', value: depth },
                { path: 'environment.wind.angleApparent', value: 0.61 },       // ~35 deg STBD
                { path: 'environment.wind.speedApparent', value: 9.0 },        // ~17.5 kn
                { path: 'environment.wind.angleTrueWater', value: 0.96 },      // ~55 deg STBD
                { path: 'environment.wind.speedTrue', value: 7.5 },            // ~14.6 kn
                // Autopilot engaged in heading mode tracking 140 deg true,
                // current heading 135 deg -> 5 deg HDG err, rudder 3 deg
                // starboard. Lights up the expanded HDG card with AP / AP
                // tgt / HDG err / Rudder rows so the helm-console-big-
                // details screenshot shows them.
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
// boots with the canned delta. Returns `send(delta)`, which pushes a
// further delta down the same socket.
async function stubSignalk(page, delta) {
    // Pre-set the first-run dismissal flags so the Welcome card +
    // touch coachmark don't show up in any screenshot. Keys match
    // OnaPlotter.Services.LocalStorageKeyValueStore prefix
    // ("ona.") + the keys defined in Map.FirstRun.razor.cs.
    // Also set the depth alarm threshold to 3.0 m so the mocked
    // 2.0 m depth crosses below it and the depth card renders its
    // alarm variant. Sidebar collapsed by default so the map
    // gets the full viewport width. The server track overlay stays off:
    // without a history provider it toasts "No history points", and on
    // a phone that toast lands on the chart the tests tap.
    await page.addInitScript(() => {
        localStorage.setItem('ona.hints.welcome.v1.dismissed', '1');
        localStorage.setItem('ona.hints.mapLongPress.dismissed', '1');
        localStorage.setItem('ona.depthAlarmThreshold.v1', '3.0');
        localStorage.setItem('ona.sidebarCollapsed.v1', 'true');
        localStorage.setItem('ona.serverTrackVisible.v1', 'false');
    });

    // Stub the SignalK HTTP API endpoints the app fetches on
    // boot (resources/routes, /waypoints, /notes, /regions, etc.).
    // Without these the fetches throw and the toast-stack pile up
    // four error toasts per page load - they obscure the bottom
    // of the screenshot.
    await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, route => {
        route.fulfill({
            status: 200,
            contentType: 'application/json',
            body: JSON.stringify({}),
        });
    });

    // Server notifications come from the stubbed stream only: a
    // SignalK server left running on the dev port would otherwise add
    // its own alarms (a MOB raised by another session) to the banner.
    await page.route(/\/signalk\/v2\/api\/notifications(\/.*)?$/, route => {
        route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
    });

    // Mock the SignalK WebSocket: the app sends a subscribe payload,
    // we just push the canned delta back. Keep the connection open
    // so the app doesn't enter the reconnect loop that prevents the
    // page from settling.
    let socket = null;
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        socket = ws;
        ws.onMessage(() => { /* ignore subscribe acks */ });
        // Brief delay so the app sees the connection established
        // before deltas arrive (matches real-server timing).
        setTimeout(() => ws.send(JSON.stringify(delta)), 100);
    });
    return {
        send(next) {
            if (!socket) throw new Error('the app has not opened the SignalK stream');
            socket.send(JSON.stringify(next));
        },
    };
}

test.describe('HUD layout', () => {
    for (const vp of VIEWPORTS) {
        test(`${vp.name} (${vp.width}x${vp.height})`, async ({ page }) => {
            const { errors, assertBlazorErrorNotVisible } = collectErrors(page);

            await stubSignalk(page, buildDelta());

            await page.setViewportSize({ width: vp.width, height: vp.height });
            await page.goto('/map');
            // Wait for the actual HUD card inside the TL stack to render.
            // Waiting on the stack itself flakes because flex-end-aligned
            // containers can report 0 width to Playwright's visibility
            // check; the card has content and is reliably visible.
            await page.waitForSelector('.hud-stack-tl .hud-card',
                { state: 'attached', timeout: 15000 });

            // First-run modals are pre-suppressed via addInitScript above;
            // no dismissal needed.

            // Apply optional helm-console variants. The density class is
            // a CSS hook the user picks via Settings; we add it directly
            // for the screenshot. ExpandAllHud is wired via its own KV
            // flag set in addInitScript - but we set it per-test here so
            // the same helm-console viewport produces both variants.
            if (vp.density) {
                await page.evaluate((cls) => {
                    document.querySelector('.map-container')?.classList.add(cls);
                }, vp.density);
            }
            if (vp.expandAll) {
                await page.evaluate(() => {
                    localStorage.setItem('ona.expandAllHud.v1', 'true');
                });
                // Reload so the Settings service reads the flag.
                await page.reload();
                await page.waitForSelector('.hud-stack-tl .hud-card',
                    { state: 'attached', timeout: 15000 });
                if (vp.density) {
                    await page.evaluate((cls) => {
                        document.querySelector('.map-container')?.classList.add(cls);
                    }, vp.density);
                }
                await page.waitForTimeout(500);
            }

            // Wait for at least one HUD value to populate from the mocked
            // delta. If the WS mock isn't wired up correctly, the page
            // still renders with '--' placeholders - screenshot anyway
            // and let the human reviewer spot the empty card.
            await page.waitForFunction(() => {
                const v = document.querySelector('.hud-stack-tl .hud-value');
                return v && !v.textContent.trim().startsWith('-');
            }, { timeout: 5000 }).catch(() => { /* fall through with --s */ });

            // Settle leaflet tile loading + Blazor render.
            await page.waitForTimeout(800);

            await page.screenshot({
                path: `screenshots/${test.info().project.name}/hud-${vp.name}.png`,
                fullPage: false,
                animations: 'disabled',
            });


            // Layout assertion: the four corner stacks plus bottom-center
            // are all in the DOM. Bottom-center has no children unless
            // route or anchor is active; that's fine, it just has h=0.
            const stackClasses = await page.$$eval('.hud-stack', els =>
                els.map(e => e.className.replace(/^hud-stack /, ''))
            );
            expect(stackClasses).toEqual(expect.arrayContaining([
                'hud-stack-tl', 'hud-stack-tr',
                'hud-stack-bl', 'hud-stack-br',
                'hud-stack-bc',
            ]));

            // Blazor error UI must NOT be visible. Console errors are
            // logged but not asserted against - the WS mock handshake
            // and Leaflet tile noise produce benign chatter that varies
            // by browser engine; the visual + layout asserts above are
            // what catch real regressions.
            await assertBlazorErrorNotVisible();
            if (errors.length) console.log(`[${vp.name}] console errors:`, errors);
        });
    }
});


// Route editing: the HUD steps aside for the edit overlay (hint banner,
// waypoint list, edit bar) and comes back on Cancel. A depth + SOG strip
// stays, at rest and underway, clear of every edit control. Both phone
// orientations (compact layouts) plus the iPad in portrait for the wide
// layout.
const EDIT_VIEWPORTS = VIEWPORTS.filter(vp =>
    ['iphone-portrait', 'iphone-landscape', 'ipad-portrait'].includes(vp.name));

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
    }, { timeout: 10000 });
    return signalk;
}

/**
 * Starts drawing a new route, or with `kind` 'Region' a new polygon
 * region (picked in the Add Region dialog).
 */
async function startEdit(page, kind = 'Route') {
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
    if (kind === 'Region') {
        await page.getByRole('tab', { name: 'Polygon' }).click();
        await page.locator('.map-btn', { hasText: 'Start drawing' }).click();
    }
    await expect(page.locator('.route-edit-bar')).toBeVisible();
}

// First point on a coarse grid over the map where a tap lands on bare
// chart: inside #mapDiv, not on a marker, popup, vector or control.
async function freeChartPoint(page) {
    return page.evaluate(() => {
        const r = document.getElementById('mapDiv').getBoundingClientRect();
        for (const fy of [0.3, 0.4, 0.5, 0.6, 0.2]) {
            for (const fx of [0.15, 0.3, 0.7, 0.85, 0.5]) {
                const x = r.x + r.width * fx;
                const y = r.y + r.height * fy;
                const el = document.elementFromPoint(x, y);
                if (el?.closest('#mapDiv')
                    && !el.closest('.leaflet-marker-pane, .leaflet-popup-pane, .leaflet-tooltip-pane, '
                        + '.leaflet-control-container, .leaflet-interactive')) {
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
    for (const vp of EDIT_VIEWPORTS) {
        test(`underway: corner cards hide, safety strip stays clear, Cancel restores (${vp.name})`, async ({ page }) => {
            const { assertBlazorErrorNotVisible } = collectErrors(page);
            await openMap(page, vp, buildDelta({ depth: 6.4 }));
            await expectCornerCardsVisible(page, true);

            await startEdit(page);
            await expectCornerCardsVisible(page, false);

            const strip = page.locator('.hud-safety-strip');
            await expect(strip).toBeVisible();
            await expect(strip.locator('.hud-safety-depth')).toContainText('6.4');
            await expect(strip.locator('.hud-safety-sog')).toContainText('5.0');

            // One waypoint so the waypoint list shows, then check the
            // strip clears every edit control.
            const map = await page.locator('#mapDiv').boundingBox();
            await page.mouse.click(map.x + map.width / 2, map.y + map.height / 2);
            await expect(page.locator('.route-edit-list')).toBeVisible();
            const stripBox = await strip.boundingBox();
            for (const sel of ['.route-edit-hint', '.route-edit-list', '.route-edit-bar']) {
                const box = await page.locator(sel).boundingBox();
                expect(overlaps(stripBox, box), `strip overlaps ${sel}`).toBe(false);
            }

            await page.locator('.route-edit-bar .map-btn', { hasText: 'Cancel' }).click();
            await page.locator('.confirm-dialog .confirm-btn', { hasText: 'Discard' }).click();
            await expect(page.locator('.route-edit-bar')).toHaveCount(0);

            await expect(strip).toHaveCount(0);
            await expectCornerCardsVisible(page, true);
            await assertBlazorErrorNotVisible();
        });
    }

    test('at rest: corner cards hide, strip shows, Cancel restores', async ({ page }) => {
        const { assertBlazorErrorNotVisible } = collectErrors(page);
        await openMap(page, EDIT_VIEWPORTS[0], buildDelta({ sog: 0, depth: 6.4 }));

        await startEdit(page);
        await expectCornerCardsVisible(page, false);
        const strip = page.locator('.hud-safety-strip');
        await expect(strip).toBeVisible();
        await expect(strip.locator('.hud-safety-depth')).toContainText('6.4');
        await expect(strip.locator('.hud-safety-sog')).toContainText('0.0');

        // No waypoints yet, so Cancel needs no confirmation.
        await page.locator('.route-edit-bar .map-btn', { hasText: 'Cancel' }).click();
        await expect(page.locator('.route-edit-bar')).toHaveCount(0);
        await expect(strip).toHaveCount(0);
        await expectCornerCardsVisible(page, true);
        await assertBlazorErrorNotVisible();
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
    for (const vp of AP_VIEWPORTS) {
        for (const withAnchor of [false, true]) {
            const label = withAnchor ? 'with anchor drag card' : 'alone';
            test(`engaged autopilot card ${label}: Stby tappable, chart clear (${vp.name})`, async ({ page }) => {
                const { assertBlazorErrorNotVisible } = collectErrors(page);
                await page.addInitScript(() => {
                    localStorage.setItem('ona.showAutopilotHud.v1', 'true');
                });
                await openMap(page, vp, buildDelta({
                    depth: 6.4,
                    extra: withAnchor ? ANCHOR_DRAGGING : [],
                }));
                const ap = page.locator('.hud-stack-br > .autopilot-panel.ap-engaged');
                await expect(ap).toBeVisible();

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
                await expect(stby).toBeVisible();
                // Hit test at the button's centre, then a trial click,
                // which fails when another element would receive the tap.
                const hit = await stby.evaluate(btn => {
                    const r = btn.getBoundingClientRect();
                    const el = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
                    return btn.contains(el) ? 'stby' : `${el?.tagName}.${el?.className}`;
                });
                expect(hit, 'element at the centre of Stby').toBe('stby');
                await stby.click({ trial: true, timeout: 2000 });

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
                const apBox = await ap.boundingBox();
                const mustClear = ['.route-edit-bar', '.route-edit-hint', '.hud-safety-strip'];
                if (vp.height > 440) mustClear.push('.route-edit-list');
                if (withAnchor) mustClear.push('.hud-stack-bc > .anchor-alarm');
                for (const sel of mustClear) {
                    const box = await page.locator(sel).boundingBox();
                    expect(overlaps(apBox, box), `autopilot card overlaps ${sel}`).toBe(false);
                }
                await assertBlazorErrorNotVisible();
            });
        }
    }

    // A short, narrow window (below the phone-landscape width) still
    // places the strip clear of the edit controls.
    test('safety strip clears the edit controls on a short narrow map (500x420)', async ({ page }) => {
        const { assertBlazorErrorNotVisible } = collectErrors(page);
        await openMap(page, { width: 500, height: 420 }, buildDelta({ depth: 6.4 }));
        await startEdit(page);
        const strip = page.locator('.hud-safety-strip');
        await expect(strip).toBeVisible();
        const stripBox = await strip.boundingBox();
        for (const sel of ['.route-edit-bar', '.route-edit-hint']) {
            const box = await page.locator(sel).boundingBox();
            expect(overlaps(stripBox, box), `strip overlaps ${sel}`).toBe(false);
        }
        await assertBlazorErrorNotVisible();
    });


    // A dragging anchor keeps its alarm card while editing, lifted above
    // the edit bar.
    for (const vp of EDIT_VIEWPORTS) {
        test(`anchor drag alarm card clears the edit bar (${vp.name})`, async ({ page }) => {
            const { assertBlazorErrorNotVisible } = collectErrors(page);
            await openMap(page, vp, buildDelta({
                depth: 6.4,
                extra: ANCHOR_DRAGGING,
            }));
            const card = page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm');
            await expect(card).toBeVisible();

            await startEdit(page);
            await expect(card).toBeVisible();
            const cardBox = await card.boundingBox();
            const barBox = await page.locator('.route-edit-bar').boundingBox();
            expect(overlaps(cardBox, barBox), 'anchor card overlaps .route-edit-bar').toBe(false);
            await assertBlazorErrorNotVisible();
        });
    }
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
    touch: true,
    compact: Math.min(vp.width, vp.height) < 500,
}));

/**
 * Asserts a tap at the centre of `locator` reaches it: the element
 * there is the control (or inside it), and Playwright's trial click
 * finds nothing intercepting it.
 */
async function expectTappable(locator, what) {
    await expect(locator, `${what} visible`).toBeVisible();
    const hit = await locator.evaluate(el => {
        const r = el.getBoundingClientRect();
        const at = document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2);
        return el.contains(at) ? 'self' : `${at?.tagName}.${at?.className}`;
    });
    expect(hit, `element at the centre of ${what}`).toBe('self');
    await locator.click({ trial: true, timeout: 2000 });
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
    for (const vp of BANNER_VIEWPORTS) {
        test.describe(vp.name, () => {
            test.use({
                viewport: { width: vp.width, height: vp.height },
                hasTouch: vp.touch,
                isMobile: vp.compact,
            });

            // SHALLOW (1.5 m under the 3.0 m threshold) with the
            // autopilot engaged in AUTO, drawing a route and a region
            // (which shares the edit bar). Save needs 2 route waypoints,
            // 3 region vertices.
            for (const { kind, points } of [{ kind: 'Route', points: 2 }, { kind: 'Region', points: 3 }]) {
                test(`${kind}: SHALLOW banner, edit bar and autopilot Stby all take a tap`, async ({ page }) => {
                    const { assertBlazorErrorNotVisible } = collectErrors(page);
                    await page.addInitScript(() => {
                        localStorage.setItem('ona.showAutopilotHud.v1', 'true');
                    });
                    await openMap(page, vp, buildDelta({ depth: 1.5 }));
                    const banner = page.locator('.alarm-banner-stack > .alarm-banner').first();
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

                    // The whole banner is on screen and clear of the edit bar.
                    const bannerBox = await page.locator('.alarm-banner-stack').boundingBox();
                    expect(bannerBox.y >= 0 && bannerBox.y + bannerBox.height <= vp.height,
                        'banner inside the viewport').toBe(true);
                    expect(overlaps(bannerBox, await bar.boundingBox()), 'banner overlaps .route-edit-bar').toBe(false);

                    // Back to its place once editing ends.
                    await bar.locator('.map-btn', { hasText: 'Cancel' }).click();
                    if (kind === 'Route') {
                        await page.locator('.confirm-dialog .confirm-btn', { hasText: 'Discard' }).click();
                    }
                    await expect(bar).toHaveCount(0);
                    expect(await bannerAtBottom(page, vp), 'banner at the bottom after editing').toBe(vp.compact);
                    await assertBlazorErrorNotVisible();
                });
            }

            // A dragging anchor: its alarm in the banner and its card
            // lifted above the edit bar. Alone, and with SHALLOW on top
            // (dragging into the shallows), which adds the "+1 more" row.
            for (const depth of [6.4, 1.5]) {
                const label = depth < 3 ? 'SHALLOW + anchor drag' : 'anchor drag';
                test(`${label}: banner clears the anchor card and the edit bar`, async ({ page }) => {
                    const { assertBlazorErrorNotVisible } = collectErrors(page);
                    await openMap(page, vp, buildDelta({
                        depth,
                        extra: ANCHOR_DRAGGING,
                    }));
                    const stack = page.locator('.alarm-banner-stack');
                    await expect(stack).toContainText('ANCHOR DRAG');
                    if (depth < 3) await expect(stack).toContainText('SHALLOW');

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
                    await assertBlazorErrorNotVisible();
                });
            }
        });
    }
});

// During an anchor-drag alarm a phone's banner would sit on the bottom
// band, over the anchor alarm card (the tap that opens the set-radius
// panel) and then over the panel itself. While the card is up the
// banner sits under the topbar instead: the card takes a real tap, and
// every radius chip, the chain input, Set, Close, the banner's own
// controls and the autopilot's Stby take one too.
test.describe('Alarm banner during an anchor drag', () => {
    for (const vp of BANNER_VIEWPORTS.filter(v => v.compact)) {
        test.describe(vp.name, () => {
            test.use({
                viewport: { width: vp.width, height: vp.height },
                hasTouch: true,
                isMobile: true,
            });

            // The anchor is set and holding first; the drag arrives
            // seconds later in its own delta, as on a boat, so the page
            // must pick it up from a data tick, not from its first render.
            test('anchor card opens set-radius; chips, Set, Close, banner and Stby take a tap', async ({ page }) => {
                const { assertBlazorErrorNotVisible } = collectErrors(page);
                await page.addInitScript(() => {
                    localStorage.setItem('ona.showAutopilotHud.v1', 'true');
                });
                const signalk = await openMap(page, vp, buildDelta({ depth: 6.4, extra: ANCHOR_HOLDING }));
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
                await assertBlazorErrorNotVisible();
            });

            // The drag ends (the boat swings back inside the radius) while
            // SHALLOW keeps a banner up: on a phone it returns to the
            // thumb zone.
            test('drag clears: the banner returns to the bottom', async ({ page }) => {
                const { assertBlazorErrorNotVisible } = collectErrors(page);
                const signalk = await openMap(page, vp, buildDelta({ depth: 1.5, extra: ANCHOR_DRAGGING }));
                const stack = page.locator('.alarm-banner-stack');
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
                await assertBlazorErrorNotVisible();
            });

            // Without an anchor alarm the phone banner stays in the thumb
            // zone (SHALLOW alone).
            test('without an anchor drag the banner stays at the bottom', async ({ page }) => {
                await openMap(page, vp, buildDelta({ depth: 1.5 }));
                await expect(page.locator('.alarm-banner-stack')).toContainText('SHALLOW');
                expect(await bannerAtBottom(page, vp), 'banner at the bottom').toBe(true);
            });
        });
    }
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
        const { assertBlazorErrorNotVisible } = collectErrors(page);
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
        const stop = page.locator('.ctrl-more-item', { hasText: /^\s*(Stop|Confirm stop\?)\s*$/ });
        await stop.click();
        await expect(stop).toContainText('Confirm stop?');
        await stop.click();

        const toast = page.locator('.toast-item', { hasText: 'Navigation stopped' });
        await expect(toast).toBeVisible();
        expect(overlaps(await toast.boundingBox(), await page.locator('.alarm-banner-stack').boundingBox()),
            'toast overlaps the alarm banner').toBe(false);
        await expectTappable(toast.locator('.toast-action', { hasText: 'Undo' }), 'Undo');
        await expectBannerTappable(page);
        await assertBlazorErrorNotVisible();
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
// open still draws over everything, the anchor card included. Portrait is the control, where
// the corner stack already sits above the anchor card.
const ANCHOR_BESIDE_AUTOPILOT = [
    { name: 'iphone-portrait', width: 393, height: 852, clearsLeft: true },
    { name: 'iphone-landscape', width: 852, height: 393, clearsLeft: true },
    { name: 'iphone-landscape-big', width: 852, height: 393, bigType: true, clearsLeft: true },
    { name: 'iphone-landscape-depth-expanded', width: 852, height: 393, expandDepth: true, clearsLeft: true },
    { name: 'phone-667-landscape', width: 667, height: 375, clearsLeft: false },
    { name: 'phone-667-landscape-big', width: 667, height: 375, bigType: true, clearsLeft: false },
    { name: 'phone-667-landscape-depth-expanded', width: 667, height: 375, expandDepth: true, clearsLeft: false },
];

test.describe('Anchor drag beside the autopilot card', () => {
    for (const vp of ANCHOR_BESIDE_AUTOPILOT) {
        test.describe(vp.name, () => {
            test.use({
                viewport: { width: vp.width, height: vp.height },
                hasTouch: true,
                isMobile: true,
            });

            test('anchor card and every autopilot control take a tap', async ({ page }) => {
                const { assertBlazorErrorNotVisible } = collectErrors(page);
                await page.addInitScript((bigType) => {
                    localStorage.setItem('ona.showAutopilotHud.v1', 'true');
                    if (bigType) localStorage.setItem('ona.bigType.v1', 'true');
                }, !!vp.bigType);
                await openMap(page, vp, buildDelta({ depth: 6.4, extra: ANCHOR_DRAGGING }));
                const card = page.locator('.hud-stack-bc > .anchor-panel.anchor-alarm');
                const ap = page.locator('.hud-stack-br > .autopilot-panel.ap-engaged');
                await expect(card).toBeVisible();
                await expect(ap).toBeVisible();
                if (vp.bigType) await expect(page.locator('.page')).toHaveClass(/\bpage-big-type\b/);
                if (vp.expandDepth) {
                    const depth = page.locator('.hud-stack-bl > .hud-card').first();
                    await depth.click();
                    await expect(depth).toHaveClass(/\bhud-panel-expanded\b/);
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
                await assertBlazorErrorNotVisible();
            });
        });
    }
});
