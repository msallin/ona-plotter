// The radar on Engine A's chart (WebGL2, ?mapEngine=gl) when the page shows
// again after it was hidden, against the Docker fake radar
// (docker/fake-radar, FAKE_RADAR=1):
//   - away for under the 5 s after which echoes are stale, the last picture
//     is on the chart at once, said to be no live data, and it goes when it
//     reaches those 5 s without a spoke;
//   - away for longer, no old echo shows; the picture returns with the
//     spokes.
// The spoke stream carries nothing while the spec holds it, so what shows
// then is the old picture. The exact ages are for the unit tests
// (RadarStreamStateMachineTests).
//
// The page's visibility is emulated (document.hidden and the event).
//
//   RADAR=1 MAP_ENGINE=gl BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test radar-resume-gl.spec.js --project chromium
// Without RADAR=1 it skips.

import { test, expect, chromiumOnly, EXPECTED_ENGINE, SHORT_GL_RUN } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { collectErrors, emulateVisibility } from './helpers.js';
import {
    CHIP, FEED, LOOK_TIMEOUT, STRONG_ECHO, canvasShot, countRadarPixels, openChart, prepareChart, radarPixels, relaySpokes,
    revolution,
} from './radarScene.js';

// RadarStreamStateMachine.StaleAfter.
const STALE_MS = 5_000;
// A look by then shows a picture not yet 5 s old: its last spoke came a
// little before the page was hidden.
const FRESH_MS = STALE_MS - 500;

test.skip(process.env.RADAR !== '1', 'needs the fake radar (FAKE_RADAR=1) and RADAR=1');
test.skip(EXPECTED_ENGINE !== ENGINE.gl, 'the GL chart\'s radar (MAP_ENGINE=gl)');

/** The canvas pixels in the strong echoes' colour. */
const echoPixels = (page) => radarPixels(page, [STRONG_ECHO]);

test('shown again, the last picture is back only while it is fresh, and never as live', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_GL_RUN);
    test.setTimeout(300_000);
    const { errors, assertBlazorErrorNotVisible } = collectErrors(page);
    await prepareChart(page);
    await emulateVisibility(page);
    const relay = await relaySpokes(page);
    await openChart(page);
    const chip = page.locator(CHIP);
    await revolution(relay);
    const live = await echoPixels(page);
    expect(live).toBeGreaterThan(50);

    // Away for a moment: the old picture is there, not as live. A look that
    // came too late on a slow machine says nothing: again, from a live one.
    let back = 0;
    let lookedAt = Infinity;
    for (let round = 0; round < 8 && lookedAt >= FRESH_MS; round++) {
        if (round > 0) {
            relay.feed = FEED.server;
            await expect(chip).toHaveText(/TRANSMIT/i, { timeout: LOOK_TIMEOUT });
            await revolution(relay);
        }
        relay.feed = FEED.none;
        const before = relay.sockets.length;
        const hiddenAt = Date.now();
        await page.evaluate(() => window.__setHidden(true));
        await expect(chip).toHaveText(/NO DATA/);
        await page.evaluate(() => window.__setHidden(false));
        await expect.poll(() => relay.sockets.length).toBeGreaterThan(before);
        const shot = await canvasShot(page);
        lookedAt = Date.now() - hiddenAt;
        back = await countRadarPixels(page, shot, [STRONG_ECHO]);
    }
    expect(lookedAt, 'looked at before the picture was stale').toBeLessThan(FRESH_MS);
    expect(back).toBeGreaterThan(live / 2);
    await expect(chip).toHaveText(/NO DATA/);

    // Without a spoke it goes when it is 5 s old.
    await expect.poll(() => echoPixels(page), { timeout: LOOK_TIMEOUT }).toBeLessThan(live / 10);
    await expect(chip).toHaveText(/NO DATA/);

    // A picture again, then away for longer than it is fresh.
    relay.feed = FEED.server;
    await expect(chip).toHaveText(/TRANSMIT/i, { timeout: LOOK_TIMEOUT });
    await expect.poll(() => echoPixels(page), { timeout: LOOK_TIMEOUT }).toBeGreaterThan(live / 2);
    relay.feed = FEED.none;
    await page.evaluate(() => window.__setHidden(true));
    await page.waitForTimeout(STALE_MS + 500);
    await page.evaluate(() => window.__setHidden(false));
    expect(await echoPixels(page)).toBeLessThan(live / 10);
    await expect(chip).toHaveText(/NO DATA/);

    relay.feed = FEED.server;
    await expect(chip).toHaveText(/TRANSMIT/i, { timeout: LOOK_TIMEOUT });
    await expect.poll(() => echoPixels(page), { timeout: LOOK_TIMEOUT }).toBeGreaterThan(live / 2);

    await assertBlazorErrorNotVisible();
    expect(errors).toEqual([]);
});
