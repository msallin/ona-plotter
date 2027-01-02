// Popups on the chart: the canvas has no element per feature, so the spec
// finds a feature by where the chart draws it (window.__onaMap.screenPointOf,
// README "DOM hooks") and taps there. A tap on an AIS target opens its popup
// ([data-ona-popup]) with its name and figures, placed over the target; the
// popup follows the target and the camera; a tap on open chart closes it. An
// AtoN's popup closes on a second tap on the mark and on Escape (in the popup
// or on the page). On a touch screen every control of a popup takes a finger.
//
//   BASE_URL=http://localhost:5282/ npx playwright test popups.spec.js

import { test, expect, popup, POPUP } from './fixtures.js';
import {
    waitForMapReady, screenPointOf, onCanvas, tapUntilOpen, blockBaseTiles, centreOn, controllableStream,
    expectTouchTargets, mockWeatherAbsent, serveResources,
    expectInReach,
} from './helpers.js';
import { startAt } from './chartPixels.js';
import { STREAM } from './serverModes.js';

const ZOOM = 15;
// PopupPlacement.TipPx plus the marker gap: the tip's point over the anchor.
const TIP_PX = 14;

/** The popup's box (without its tip) in client px. */
const boxOf = (page, kind) => page.locator(popup(kind)).evaluate((el) => {
    const r = el.getBoundingClientRect();
    const side = (el.getAttribute('data-ona-side') ?? '').split(' ');
    return { x: r.x, y: r.y, w: r.width, h: r.height, below: side.includes('below') };
});

// The own boat and a vessel ahead of it, from the test.
const boat = { latitude: 43.2, longitude: -7.6 };
const ahead = { latitude: 43.206, longitude: -7.6 };
const NORTH = 0, SOUTH = Math.PI;

/**
 * Serves the own boat, on its way north, and an AIS target `ahead` of it on
 * `course` (radians), each every second. Returns the target, whose position
 * the test may set. Call before page.goto.
 */
async function serveTarget(page, course) {
    const target = { ...ahead, name: 'NORTHERN LIGHT' };
    const under = ({ latitude, longitude }, cog) => [
        { path: 'navigation.position', value: { latitude, longitude } },
        { path: 'navigation.speedOverGround', value: 4 },
        { path: 'navigation.courseOverGroundTrue', value: cog },
        { path: 'navigation.headingTrue', value: cog },
    ];
    await page.routeWebSocket(STREAM, (ws) => {
        const send = (context, values) => ws.send(JSON.stringify({
            context, updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values }],
        }));
        ws.onMessage(() => { /* ignore subscribe messages */ });
        const sendBoth = () => {
            send('vessels.self', under(boat, NORTH));
            send('vessels.urn:mrn:imo:mmsi:211999990',
                [{ path: '', value: { name: target.name, mmsi: '211999990' } }, ...under(target, course)]);
        };
        sendBoth();
        const repeat = setInterval(sendBoth, 1_000);
        ws.onClose(() => clearInterval(repeat));
    });
    return target;
}

test.describe('AIS popup', () => {
    test('a tap on an AIS target opens its popup over it, the popup follows the target and the camera, a tap on open chart closes it',
        async ({ page }) => {
            test.setTimeout(120_000);
            await blockBaseTiles(page);
            const target = await serveTarget(page, NORTH);
            await startAt(page, target, ZOOM);
            await page.goto('map');
            await waitForMapReady(page);
            await tapUntilOpen(page, POPUP.ais, () => target, { zoom: ZOOM });

            const ais = page.locator(popup(POPUP.ais));
            await expect(ais.locator('.ais-popup-title')).toHaveText(target.name);
            await expect(ais.locator('.popup-table')).toContainText('SOG');
            // Over its target: centred on it, the tip's point on it, once
            // placed at the size it settled to (the flag image comes in after
            // the first render), the chart panned for it where the HUD left
            // no room.
            let box = null;
            const overTarget = async () => {
                const at = await screenPointOf(page, target);
                box = await boxOf(page, POPUP.ais);
                const tipY = box.below ? box.y - TIP_PX : box.y + box.h + TIP_PX;
                return Math.abs(box.x + box.w / 2 - at.x) < 4 && Math.abs(tipY - at.y) < 6;
            };
            await expect.poll(overTarget, { message: 'the popup over its target' }).toBe(true);

            // The target sails on, about 50 px at this zoom.
            target.longitude += 0.002;
            await expect.poll(overTarget, { message: 'the popup followed its target' }).toBe(true);

            // The camera moves 80 px left and 40 px up (away from the top
            // band the auto-pan may have left it against): the popup moves the
            // other way with its target.
            await page.evaluate(() => window.__onaMap.panBy(-80, -40));
            await expect.poll(async () => {
                const moved = await boxOf(page, POPUP.ais);
                return Math.abs(moved.x - (box.x + 80)) < 6 && Math.abs(moved.y - (box.y + 40)) < 6;
            }, { message: 'the popup followed the pan' }).toBe(true);

            // A tap on open chart: a point the canvas takes, far from both
            // vessels.
            const map = await page.locator('#mapDiv').boundingBox();
            const marks = await Promise.all([boat, target].map((f) => screenPointOf(page, f)));
            const popupBox = await boxOf(page, POPUP.ais);
            let empty = null;
            for (let gy = 0.2; gy <= 0.8 && !empty; gy += 0.1) {
                for (let gx = 0.1; gx <= 0.9 && !empty; gx += 0.1) {
                    const p = { x: map.x + map.width * gx, y: map.y + map.height * gy };
                    const clearOfPopup = p.x < popupBox.x - 20 || p.x > popupBox.x + popupBox.w + 20
                        || p.y < popupBox.y - 40 || p.y > popupBox.y + popupBox.h + 40;
                    if (clearOfPopup && marks.every((m) => Math.hypot(m.x - p.x, m.y - p.y) > 90)
                        && await onCanvas(page, p.x, p.y)) empty = p;
                }
            }
            expect(empty, 'an empty chart point').not.toBeNull();
            await page.mouse.click(empty.x, empty.y);
            await expect(ais).toHaveCount(0);
        });

    test.describe('on a phone held sideways', () => {
        test.use({ viewport: { width: 568, height: 320 }, hasTouch: true });

        test('its close cross is in reach', async ({ page }) => {
            await blockBaseTiles(page);
            const target = await serveTarget(page, NORTH);
            await startAt(page, target, ZOOM);
            await page.goto('map');
            await waitForMapReady(page);
            await tapUntilOpen(page, POPUP.ais, () => target, { zoom: ZOOM });
            await expectInReach(page, `${popup(POPUP.ais)} .ona-popup-close-button`);
        });
    });

    test.describe('on a touch screen', () => {
        test.use({ viewport: { width: 1180, height: 820 }, hasTouch: true });

        test('every link takes a finger, those of a vessel on a collision course too', async ({ page }) => {
            test.setTimeout(120_000);
            await blockBaseTiles(page);
            const target = await serveTarget(page, SOUTH);
            await startAt(page, target, ZOOM);
            await page.goto('map');
            await waitForMapReady(page);
            await tapUntilOpen(page, POPUP.ais, () => target, { zoom: ZOOM });
            const ais = page.locator(popup(POPUP.ais));
            await expect(ais.locator('.ais-popup-colregs-help')).toBeVisible();
            await expect(ais.locator('.ais-popup-snooze')).toBeVisible();

            await expectFingerSizedPopup(page, POPUP.ais);
        });
    });
});

// An AtoN the test sends itself.
test.describe('AtoN popup', () => {
    const aton = { name: 'NORTH ROCK', latitude: 43.215, longitude: -7.6 };

    test('a tap on an AtoN opens its popup with its name; a second tap and Escape close it', async ({ page }) => {
        test.setTimeout(120_000);
        await blockBaseTiles(page);
        await page.routeWebSocket(STREAM, (ws) => {
            ws.onMessage(() => { /* ignore subscribe messages */ });
            ws.send(JSON.stringify({
                context: 'atons.urn:mrn:imo:mmsi:992111001',
                updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values: [
                    { path: '', value: { name: aton.name, mmsi: '992111001' } },
                    { path: 'navigation.position', value: { latitude: aton.latitude, longitude: aton.longitude } },
                    { path: 'atonType', value: { id: 9, name: 'Cardinal Mark N' } },
                ] }],
            }));
        });
        await startAt(page, aton, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);

        const open = () => tapUntilOpen(page, POPUP.aton, () => aton, { zoom: ZOOM });
        await open();
        const box = page.locator(popup(POPUP.aton));
        await expect(box.locator('.aton-popup strong')).toHaveText(aton.name);
        await expect(box.locator('.ona-popup-close-button')).toHaveAttribute('aria-label', 'Close');

        // The mark again: its popup closes.
        const mark = await screenPointOf(page, aton);
        await page.mouse.click(mark.x, mark.y);
        await expect(box).toHaveCount(0);

        // Escape with the focus in the popup, then on the page.
        await open();
        await box.locator('.ona-popup-close-button').focus();
        await page.keyboard.press('Escape');
        await expect(box).toHaveCount(0);
        await open();
        await page.keyboard.press('Escape');
        await expect(box).toHaveCount(0);
    });
});

// A note, a waypoint, a MOB and the own boat of a stubbed server, on a touch
// screen.
test.describe('Popup controls on a touch screen', () => {
    test.use({ viewport: { width: 1180, height: 820 }, hasTouch: true });

    const noteAt = { latitude: 43.1975, longitude: -7.602 };
    const buoyAt = { latitude: 43.1975, longitude: -7.597 };
    const mobAt = { latitude: 43.2015, longitude: -7.597 };
    const mob = {
        name: 'MOB', createdAt: '2026-01-01T12:00:00Z',
        feature: {
            type: 'Feature', properties: { isMob: true, isActive: true },
            geometry: { type: 'Point', coordinates: [mobAt.longitude, mobAt.latitude] },
        },
    };

    const buoy = {
        name: 'Fairway buoy', feature: {
            type: 'Feature', properties: {},
            geometry: { type: 'Point', coordinates: [buoyAt.longitude, buoyAt.latitude] },
        },
    };

    test.beforeEach(async ({ page }) => {
        test.setTimeout(120_000);
        await blockBaseTiles(page);
        await serveResources(page, {
            notes: { rock: { title: 'Rock', description: 'Dries at low water; keep well to the south of it. '.repeat(3), position: noteAt } },
            waypoints: { mob, buoy },
        });
        await mockWeatherAbsent(page);
        await controllableStream(page, [{ path: 'navigation.position', value: boat }]);
        await startAt(page, boat, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, boat, ZOOM);
    });

    // A note's pin stands above its position, the other marks are centred on
    // theirs.
    const marks = [
        [POPUP.note, { ...noteAt, latitude: noteAt.latitude + 0.0004 }], [POPUP.mob, mobAt],
        [POPUP.waypoint, buoyAt], [POPUP.ownBoat, boat],
    ];

    // The chips stand where the cross would be; the popup lies over them.
    for (const [kind, onMark] of marks.filter(([kind]) => kind !== POPUP.ownBoat)) {
        test(`the cross of a ${kind} popup is in reach on a phone held sideways`, async ({ page }) => {
            await page.setViewportSize({ width: 568, height: 320 });
            // The mark in the middle, clear of the cards and the control bar.
            await centreOn(page, onMark, ZOOM);
            await tapUntilOpen(page, kind, () => onMark);
            await expectInReach(page, `${popup(kind)} .ona-popup-close-button`);
        });
    }

    for (const [kind, onMark] of marks) {
        test(`every control of a ${kind} popup takes a finger, the cross beside the content, on a phone too`, async ({ page }) => {
            await tapUntilOpen(page, kind, () => onMark);
            await expectFingerSizedPopup(page, kind);
            await page.setViewportSize({ width: 360, height: 740 });
            expect((await page.locator(popup(kind)).boundingBox()).width, 'wider than a phone').toBeLessThanOrEqual(360);
        });
    }
});

/** Every button and link of the open popup is touch sized and its cross
 * stands beside the content. */
async function expectFingerSizedPopup(page, kind) {
    await expectTouchTargets(page, `${popup(kind)} a, ${popup(kind)} button`);
    const gap = await page.locator(popup(kind)).evaluate((el) => {
        const cross = el.querySelector(':scope > .ona-popup-close-button').getBoundingClientRect();
        return cross.left - el.querySelector('.ona-popup-content').getBoundingClientRect().right;
    });
    expect(gap, 'content under the cross').toBeGreaterThanOrEqual(-0.5);
}

// A popup lies over the HUD, but for what must take a tap in an emergency.
test.describe('Popups and the HUD\'s emergency controls', () => {
    const buoyAt = { latitude: 43.1975, longitude: -7.597 };
    const noteAt = { latitude: 43.1975, longitude: -7.602 };
    const readings = [
        { path: 'navigation.position', value: boat },
        { path: 'navigation.speedOverGround', value: 3 },
        { path: 'navigation.headingTrue', value: 1 },
        { path: 'environment.depth.belowTransducer', value: 7 },
    ];
    const pilot = state => [
        { path: 'steering.autopilot.state', value: state },
        { path: 'steering.autopilot.target.headingTrue', value: 1 },
    ];
    const marks = {
        [POPUP.waypoint]: buoyAt,
        // A note's pin stands above its position.
        [POPUP.note]: { ...noteAt, latitude: noteAt.latitude + 0.0004 },
    };

    /** Opens the chart, then a popup in its middle, then sends `values`: the
     * cards they fill would take the tap. Every second, as instruments do: a
     * source is live from its second reading, and goes stale without more. */
    async function openPopupThen(page, kind, values) {
        test.setTimeout(120_000);
        await page.addInitScript(() => localStorage.setItem('ona.showAutopilotHud.v1', 'true'));
        await blockBaseTiles(page);
        await serveResources(page, {
            notes: { rock: { title: 'Rock', description: 'Dries at low water. '.repeat(3), position: noteAt } },
            waypoints: { buoy: {
                name: 'Fairway buoy',
                feature: { type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [buoyAt.longitude, buoyAt.latitude] } },
            } },
        });
        await mockWeatherAbsent(page);
        const send = await controllableStream(page, [{ path: 'navigation.position', value: boat }]);
        await startAt(page, boat, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, marks[kind], ZOOM);
        await tapUntilOpen(page, kind, () => marks[kind]);
        send(values);
        const feed = setInterval(() => send(values), 1_000);
        page.on('close', () => clearInterval(feed));
    }

    /** Pans so that the open popup, which follows its mark, lies across `card`. */
    async function layPopupOver(page, kind, card) {
        await expect(card).toBeVisible();
        const mark = marks[kind];
        const [map, box, here, there] = await Promise.all([
            page.locator('#mapDiv').boundingBox(), card.boundingBox(), screenPointOf(page, mark),
            screenPointOf(page, { latitude: mark.latitude + 0.001, longitude: mark.longitude + 0.001 }),
        ]);
        await centreOn(page, {
            latitude: mark.latitude + (map.y + map.height / 2 - box.y - box.height) * 0.001 / (there.y - here.y),
            longitude: mark.longitude + (map.x + map.width / 2 - box.x - box.width / 2) * 0.001 / (there.x - here.x),
        }, ZOOM);
        await expect.poll(async () => {
            const [a, b] = await Promise.all([page.locator(popup(kind)).boundingBox(), card.boundingBox()]);
            return a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height;
        }, { message: `the ${kind} popup lies across the card` }).toBe(true);
    }

    for (const [width, height, kind, state, look] of [
        [320, 568, POPUP.waypoint, 'auto', 'ap-engaged'],
        [568, 320, POPUP.waypoint, 'auto', 'ap-engaged'],
        [844, 390, POPUP.waypoint, 'auto', 'ap-engaged'],
        [568, 320, POPUP.note, 'auto', 'ap-engaged'],
        // The server lost the pilot, which may still steer.
        [320, 568, POPUP.waypoint, 'off-line', 'ap-unconfirmed'],
    ]) {
        test(`the buttons of a pilot in "${state}" take the tap over a ${kind} popup at ${width}x${height}`, async ({ page }) => {
            await page.setViewportSize({ width, height });
            await openPopupThen(page, kind, [...readings, ...pilot(state)]);
            await layPopupOver(page, kind, page.locator(`.autopilot-panel.${look}`));
            await expectInReach(page, '.autopilot-panel button');
        });
    }

    test('a pilot in standby leaves the popup its buttons, on the smallest phone in Big screen mode', async ({ page }) => {
        await page.setViewportSize({ width: 320, height: 568 });
        await page.addInitScript(() => localStorage.setItem('ona.bigType.v1', 'true'));
        await openPopupThen(page, POPUP.waypoint, [...readings, ...pilot('standby')]);
        await expect(page.locator('.autopilot-panel')).toBeVisible();
        await expectInReach(page, `${popup(POPUP.waypoint)} a, ${popup(POPUP.waypoint)} button`);
    });

    for (const [width, height] of [[320, 568], [568, 320]]) {
        test(`the dragging anchor's card takes the tap over a popup at ${width}x${height}`, async ({ page }) => {
            await page.setViewportSize({ width, height });
            await openPopupThen(page, POPUP.waypoint, [...readings,
                { path: 'navigation.anchor.position', value: { latitude: 43.2005, longitude: -7.6 } },
                { path: 'navigation.anchor.maxRadius', value: 30 },
                { path: 'navigation.anchor.currentRadius', value: 60 },
            ]);
            await layPopupOver(page, POPUP.waypoint, page.locator('.anchor-panel.anchor-alarm'));
            await expectInReach(page, '.anchor-panel.anchor-alarm');
        });
    }
});
