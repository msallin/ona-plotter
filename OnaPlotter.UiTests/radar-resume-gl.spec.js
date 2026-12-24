// The radar on the chart when the page shows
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
//   RADAR=1 BASE_URL=http://localhost:5282/ SK_URL=http://localhost:3000 \
//     npx playwright test radar-resume-gl.spec.js --project chromium
// Without RADAR=1 it skips.

import { writeFile } from 'node:fs/promises';
import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { emulateVisibility } from './helpers.js';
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

/** The canvas pixels in the strong echoes' colour. */
const echoPixels = (page) => radarPixels(page, [STRONG_ECHO]);

/**
 * Attaches what tells why a look found too few echoes: the look's
 * screenshot, the picture and the chip at some later looks, the radar's
 * sockets and the page's console errors and warnings. Times are ms since
 * the page was hidden.
 */
async function attachEvidence(page, testInfo, { shot, hiddenAt, relay, consoleLines, ...counts }) {
    const since = (at) => at - hiddenAt;
    const later = [];
    for (let i = 0; i < 5; i++) {
        later.push({ at: since(Date.now()), echoes: await echoPixels(page), chip: await page.locator(CHIP).textContent() });
    }
    const evidence = {
        ...counts, later,
        sockets: relay.sockets.map(({ openedAt, closed, frames }) =>
            ({ opened: since(openedAt), closed: closed.map((c) => ({ ...c, at: since(c.at) })), frames })),
        console: consoleLines.map(({ at, text }) => ({ at: since(at), text })),
    };
    // Files, not bodies: CI keeps the output folder.
    for (const [name, content] of [['radar-look.png', Buffer.from(shot, 'base64')],
        ['radar-evidence.json', JSON.stringify(evidence, null, 2)]]) {
        const path = testInfo.outputPath(name);
        await writeFile(path, content);
        await testInfo.attach(name, { path });
    }
}

test('shown again, the last picture is back only while it is fresh, and never as live', async ({ page, browserName }, testInfo) => {
    chromiumOnly(browserName, SHORT_RUN);
    test.setTimeout(300_000);
    const consoleLines = [];
    page.on('console', (m) => {
        // The tiles prepareChart refuses would bury the rest.
        if (!['error', 'warning'].includes(m.type()) || m.text().includes('net::ERR_FAILED')) return;
        consoleLines.push({ at: Date.now(), text: m.text().slice(0, 500) });
    });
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
    let hiddenAt;
    let shot;
    for (let round = 0; round < 8 && lookedAt >= FRESH_MS; round++) {
        if (round > 0) {
            relay.feed = FEED.server;
            await expect(chip).toHaveText(/TRANSMIT/i, { timeout: LOOK_TIMEOUT });
            await revolution(relay);
        }
        relay.feed = FEED.none;
        const before = relay.sockets.length;
        hiddenAt = Date.now();
        await page.evaluate(() => window.__setHidden(true));
        await expect(chip).toHaveText(/NO DATA/);
        await page.evaluate(() => window.__setHidden(false));
        await expect.poll(() => relay.sockets.length).toBeGreaterThan(before);
        shot = await canvasShot(page);
        lookedAt = Date.now() - hiddenAt;
        back = await countRadarPixels(page, shot, [STRONG_ECHO]);
    }
    expect(lookedAt, 'looked at before the picture was stale').toBeLessThan(FRESH_MS);
    if (back <= live / 2) {
        await attachEvidence(page, testInfo, { live, back, lookedAt, shot, hiddenAt, relay, consoleLines });
    }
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
});
