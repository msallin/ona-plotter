// The measure tool on either engine, driven the way the helm does: the
// Measure button, clicks, taps and drags on the chart, and "Measure to
// here" / "Measure from here" of the right-click menu. The boat's fix comes
// from a stubbed stream; no SignalK server. The ruler is read as the engine
// draws it (editScene.js).
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test measure-tool.spec.js

import { test, expect, chromiumOnly, EXPECTED_ENGINE } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { centreOn, controllableStream, screenPointOf, stubEmptyServer, waitForMapReady } from './helpers.js';
import { startAt } from './glPixels.js';
import {
    between, clickAt, cursorAt, darkChart, expectNoRuler, expectRuler, measureButton, mouseDrag, touchDrag, turnTo,
} from './editScene.js';

const ZOOM = 14;
const at = (latitude, longitude) => ({ latitude, longitude });
const onBoat = position => ({ ...position, vessel: true });
const BOAT = at(48.0, 7.85);
// Within 150 px of the boat: clear of the HUD in the corners.
const EAST = at(48.004, 7.862);
const SOUTH = at(47.995, 7.856);
const WEST = at(48.003, 7.839);

test.describe('Measure tool', () => {
    /** Sends values of the own boat (helpers.js, controllableStream). */
    let send;

    test.beforeEach(async ({ page }) => {
        await darkChart(page);
        await stubEmptyServer(page);
        send = await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
        await startAt(page, BOAT, ZOOM);
        await page.goto('map');
        await waitForMapReady(page);
        await centreOn(page, BOAT, ZOOM);
    });

    /** Picks `item` of the menu a right-click on `position` opens. */
    async function chooseAt(page, position, item) {
        await clickAt(page, position, { button: 'right' });
        await page.locator('.ctx-menu-item', { hasText: item }).click();
        await expect(page.locator('.map-context-menu')).toHaveCount(0);
    }

    /** "Measure to here" on EAST, once the boat has a live fix to measure from. */
    async function measureFromBoat(page) {
        const fix = page.locator('.hud-position');
        await expect(fix).toContainText('48');
        await expect(fix).not.toHaveClass(/\bhud-value-dead\b/);
        await chooseAt(page, EAST, 'Measure to here');
        await expectRuler(page, [onBoat(BOAT), EAST]);
    }

    /** A ruler from WEST to EAST. */
    async function measureAcross(page) {
        await chooseAt(page, WEST, 'Measure from here');
        await clickAt(page, EAST);
        await expectRuler(page, [WEST, EAST]);
    }

    test('"Measure to here" runs from the boat to the spot and turns the tool on', async ({ page }) => {
        await measureFromBoat(page);

        await expect(measureButton(page)).toHaveClass(/\bactive\b/);
        expect(await cursorAt(page, await screenPointOf(page, SOUTH))).toBe('crosshair');
    });

    test('the leg from the boat follows it', async ({ page }) => {
        await measureFromBoat(page);

        send([{ path: 'navigation.position', value: SOUTH }]);

        await expectRuler(page, [onBoat(SOUTH), EAST]);
    });

    test('a click on a leg adds a point in it, and a drag moves one', async ({ page }) => {
        await measureAcross(page);

        const middle = between(WEST, EAST);
        await clickAt(page, middle);
        await expectRuler(page, [WEST, middle, EAST]);

        await mouseDrag(page, middle, SOUTH);
        await expectRuler(page, [WEST, SOUTH, EAST]);
    });

    test('a right-click clears the ruler and keeps the tool on, its button ends it', async ({ page }) => {
        await measureAcross(page);
        const open = await screenPointOf(page, SOUTH);

        await clickAt(page, SOUTH, { button: 'right' });
        await expectNoRuler(page, [WEST, EAST]);
        await expect(page.locator('.map-context-menu')).toHaveCount(0);
        expect(await cursorAt(page, open)).toBe('crosshair');

        await clickAt(page, WEST);
        await clickAt(page, EAST);
        await expectRuler(page, [WEST, EAST]);
        await measureButton(page).click();
        await expectNoRuler(page, [WEST, EAST]);
        await expect.poll(() => cursorAt(page, open)).not.toBe('crosshair');
    });

    test('on a turned chart a drag puts the point where the pointer let go', async ({ page }) => {
        test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'Leaflet\'s chart does not turn');
        await measureAcross(page);
        await turnTo(page, BOAT, ZOOM, 130);

        await mouseDrag(page, EAST, SOUTH);

        await turnTo(page, BOAT, ZOOM, 0);
        await expectRuler(page, [WEST, SOUTH]);
    });

    test.describe('by touch', () => {
        test.use({ hasTouch: true });

        test('taps add points and a finger drags one', async ({ page, browserName }) => {
            chromiumOnly(browserName, 'the drag goes through the DevTools protocol');
            await measureButton(page).tap();
            const tapAt = async (position) => {
                const { x, y } = await screenPointOf(page, position);
                await page.touchscreen.tap(x, y);
            };
            await tapAt(WEST);
            // Leaflet zooms on two taps within 200 ms, however far apart.
            if (EXPECTED_ENGINE !== ENGINE.gl) await page.waitForTimeout(300);
            await tapAt(EAST);
            await expectRuler(page, [WEST, EAST]);

            await touchDrag(page, EAST, SOUTH);

            await expectRuler(page, [WEST, SOUTH]);
        });
    });
});
