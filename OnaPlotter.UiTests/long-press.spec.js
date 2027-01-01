// A finger held on the chart opens its menu; one held on an alarm does not. Nor does a tap
// count on an alarm that has just come up.
//
// Run with: BASE_URL=http://localhost:5282/ npx playwright test long-press.spec.js

import { test, expect, chromiumOnly } from './fixtures.js';
import { blockBaseTiles, controllableStream, onCanvas, waitForMapReady } from './helpers.js';

const STACK = '.alarm-banner-stack';

test.use({ viewport: { width: 1024, height: 768 }, hasTouch: true });

/** A place on the alarm that is up, once it no longer moves. Below its edge is only the chart. */
async function placeOnAlarm(page) {
    const banner = page.locator('.alarm-banner');
    await expect(banner).toContainText('High water', { timeout: 30_000 });
    await banner.click({ trial: true });
    const box = await banner.boundingBox();
    return { x: box.x + 30, y: box.y + box.height / 2 };
}

test('a long press opens the chart menu, but not under an alarm that came up below the finger', async ({ page, browserName }) => {
    chromiumOnly(browserName, 'only its devtools hold a finger down');
    await blockBaseTiles(page);
    await controllableStream(page, [{
        path: 'notifications.electrical.bilge',
        value: { state: 'alarm', method: ['visual'], message: 'High water in the bilge' },
    }]);
    await page.addInitScript(() => {
        window.__buzzes = [];
        Object.defineProperty(navigator, 'vibrate', { value: ms => window.__buzzes.push(ms) });
    });
    await page.goto('map');
    await waitForMapReady(page);
    const at = await placeOnAlarm(page);
    const cdp = await page.context().newCDPSession(page);
    const touch = (type, touchPoints) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints });
    const menu = page.locator('.map-context-menu');

    // The alarm comes up right after the finger went down: the press stays the chart's.
    await page.evaluate((stack) => {
        const hidden = document.createElement('style');
        hidden.textContent = `${stack} { display: none !important; }`;
        document.head.append(hidden);
        document.addEventListener('pointerdown', () => {
            hidden.remove();
            const elementFromPoint = document.elementFromPoint.bind(document);
            document.elementFromPoint = (x, y) => {
                const found = elementFromPoint(x, y);
                window.__foundUnderFinger = found?.closest(stack) ? 'the alarm' : 'the chart';
                return found;
            };
        }, { once: true, capture: true });
    }, STACK);
    expect(await onCanvas(page, at.x, at.y)).toBe(true);
    await touch('touchStart', [at]);
    await page.waitForFunction(() => window.__foundUnderFinger !== undefined);
    expect(await page.evaluate(() => window.__foundUnderFinger)).toBe('the alarm');
    await touch('touchEnd', []);
    await expect(menu).toHaveCount(0);
    expect(await page.evaluate(() => window.__buzzes)).toEqual([]);

    const clear = { x: 512, y: 500 };
    expect(await onCanvas(page, clear.x, clear.y)).toBe(true);
    await touch('touchStart', [clear]);
    await expect(menu).toBeVisible();
    await touch('touchEnd', []);
    await expect(menu).toBeVisible();
    expect(await page.evaluate(() => window.__buzzes)).toEqual([30]);
});

/** The bilge alarm as the server states it. */
const bilge = (state, method) => [{
    path: 'notifications.electrical.bilge',
    value: { state, method, message: state === 'normal' ? '' : 'High water in the bilge' },
}];

/** Makes the moment in which a banner takes no taps last until the returned call. */
async function holdTheMoment(page) {
    const style = await page.addStyleTag({ content: '.alarm-banner::before { animation-play-state: paused !important; }' });
    return () => style.evaluate(el => el.remove());
}

/** Taps the middle of `button` and expects the banner itself to take the tap. */
async function expectTapTakenByBanner(page, button) {
    await page.evaluate(() => {
        window.__tapped = undefined;
        addEventListener('touchend', e => { window.__tapped = e.target.className; }, { capture: true, once: true });
    });
    const box = await button.boundingBox();
    await page.touchscreen.tap(box.x + box.width / 2, box.y + box.height / 2);
    await page.waitForFunction(() => window.__tapped !== undefined);
    expect(await page.evaluate(() => window.__tapped), 'the banner took the tap').toMatch(/^alarm-banner /);
}

test('a tap in the moment an alarm comes up does nothing to it', async ({ page }) => {
    await blockBaseTiles(page);
    const send = await controllableStream(page, bilge('normal', []));
    await page.goto('map');
    await waitForMapReady(page);
    const endTheMoment = await holdTheMoment(page);

    send(bilge('alarm', ['visual', 'sound']));
    const mute = page.locator('.alarm-banner .alarm-mute');
    await expect(mute).toBeVisible({ timeout: 30_000 });
    await expectTapTakenByBanner(page, mute);
    await expect(mute).toBeVisible();

    await endTheMoment();
    await mute.tap();   // waits until the button can be hit
    await expect(page.locator('.alarm-banner .alarm-muted')).toBeVisible();
});

test('a tap does nothing to a banner that has just moved', async ({ page }) => {
    await blockBaseTiles(page);
    const send = await controllableStream(page, bilge('warn', ['visual']));
    await page.goto('map');
    await waitForMapReady(page);
    const warning = page.locator('.alarm-banner', { hasText: 'High water' });
    const dismiss = warning.locator('.alarm-dismiss');
    await dismiss.click({ trial: true });

    const alarm = (name, state) => [{
        path: `notifications.${name}`,
        value: { state, method: ['visual'], message: state === 'normal' ? '' : `${name} overheated` },
    }];
    const banners = page.locator('.alarm-banner');
    // The warning stays the last: it goes down to the third place and up again.
    for (const [name, state, count] of [
        ['propulsion.port', 'alarm', 2],
        ['propulsion.starboard', 'alarm', 3],
        ['propulsion.port', 'normal', 2],
        ['propulsion.starboard', 'normal', 1],
    ]) {
        const endTheMoment = await holdTheMoment(page);
        send(alarm(name, state));
        await expect(banners).toHaveCount(count);
        await expect(banners.last()).toContainText('High water');
        await expectTapTakenByBanner(page, dismiss);
        await endTheMoment();
        await dismiss.click({ trial: true });
    }
    await dismiss.tap();
    await expect(warning).toHaveCount(0);
});

test('a hold under way reaches a danger alarm through its cover', async ({ page }) => {
    await blockBaseTiles(page);
    const send = await controllableStream(page, bilge('normal', []));
    await page.goto('map');
    await waitForMapReady(page);
    await holdTheMoment(page);
    send(bilge('alarm', ['visual']));
    const body = page.locator('.alarm-banner .alarm-body-hold');
    await expect(body).toBeVisible({ timeout: 30_000 });

    // The class a hold sets: a real one is over sooner than an alarm comes up.
    const reached = await body.evaluate((el) => {
        const r = el.getBoundingClientRect();
        const hit = () => el.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2));
        const before = hit();
        el.classList.add('alarm-holding');
        return { before, held: hit() };
    });
    expect(reached).toEqual({ before: false, held: true });
});
