// A server that goes away under a chart that is shown, and comes back. The
// page says Offline, stops showing the depth as live and offers Retry; once
// the server answers again it is live with the new readings, without a
// reload. A sleeping tablet is background-resume.spec.js's.
//
// The stream is stubbed. Playwright cannot refuse a WebSocket, so while the
// server is away a new one is closed as it opens. The app takes that for a
// link that was up for a moment.
//
//   BASE_URL=http://localhost:5282/ npx playwright test reconnect.spec.js

import { test, expect } from './fixtures.js';
import { waitForMapReady } from './helpers.js';
import { STREAM } from './serverModes.js';

/** A server that streams `depth` while it is up; `cut()` takes it away. */
async function stubServer(page) {
    const server = { up: true, depth: 12, attempts: 0 };
    let close = null;
    await page.routeWebSocket(STREAM, (ws) => {
        server.attempts++;
        if (!server.up) {
            ws.close();
            return;
        }
        const send = () => ws.send(JSON.stringify({
            context: 'vessels.self',
            updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values: [
                { path: 'environment.depth.belowTransducer', value: server.depth },
            ] }],
        }));
        const timer = setInterval(send, 500);
        ws.onClose(() => clearInterval(timer));
        close = () => {
            clearInterval(timer);
            ws.close();
        };
    });
    server.cut = async () => {
        server.up = false;
        await close();
    };
    return server;
}

test('a lost link is told, Retry tries at once, and the chart is live again without a reload', async ({ page }) => {
    const server = await stubServer(page);
    await page.clock.install();
    await page.goto('map');
    await waitForMapReady(page);
    const chip = page.locator('.connection-status-text');
    const depth = page.locator('.hud-stack-bl .hud-value').first();
    const retry = page.getByRole('button', { name: 'Retry' });
    await expect(chip).toHaveText('Live');
    await expect(depth).toContainText('12.0');
    await page.evaluate(() => { window.__sameDocument = true; });

    // With the clock at a stand, the app's own next attempt never comes due.
    // The app's runtime waits for timers too, so what it does about an event
    // needs the clock run on a little: far less than the second it backs off.
    const onceRun = (assert) => expect(async () => {
        await page.clock.runFor(10);
        await assert();
    }).toPass({ timeout: 10_000 });
    const offline = () => expect(chip).toHaveText('Offline', { timeout: 100 });

    await page.clock.pauseAt(await page.evaluate(() => Date.now() + 1_000));
    await server.cut();
    await onceRun(offline);
    // Long enough for the last depth to be stale.
    await page.clock.fastForward(20_000);
    await onceRun(async () => {
        await offline();
        await expect(page.locator('.hud-stack-bl .hud-stale-badge')).toHaveText('No live depth', { timeout: 100 });
        await expect(depth).not.toContainText('12.0', { timeout: 100 });
    });

    const before = server.attempts;
    await retry.click();
    await onceRun(() => expect(server.attempts).toBe(before + 1));
    await onceRun(offline);

    server.up = true;
    server.depth = 8;
    await retry.click();
    await page.clock.resume();
    await expect(chip).toHaveText('Live');
    await expect(depth).toContainText('8.0');
    await expect(retry).toHaveCount(0);
    expect(await page.evaluate(() => window.__sameDocument)).toBe(true);
});
