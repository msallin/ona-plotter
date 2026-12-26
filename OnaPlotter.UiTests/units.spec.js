// The helm's units: the preference of the server, a limit entered in it, and
// a preference that arrives while the helm types. Stubbed server.

import { expect, test } from './fixtures.js';
import { fulfillJson, mockActiveRoute, waitForMapReady } from './helpers.js';

// WebKit loads past the stubs once the worker controls the page.
test.use({ serviceWorkers: 'block' });

/** A preset as signalk-server 2.38 answers it, shortened. */
const IN_FEET = {
    name: 'Nautical Imperial (US)',
    categories: {
        speed: { baseUnit: 'm/s', targetUnit: 'kn', symbol: 'kn' },
        depth: { baseUnit: 'm', targetUnit: 'foot', symbol: 'foot' },
        length: { baseUnit: 'm', targetUnit: 'foot', symbol: 'foot' },
        distance: { baseUnit: 'm', targetUnit: 'naut-mile', symbol: 'nmi' },
        pressure: { baseUnit: 'Pa', targetUnit: 'inHg', symbol: 'inHg' },
    },
};

/** A boat under way on a server whose preset is `IN_FEET`, answered once
 * `answered` is; returns what was written to it. */
async function openServerInFeet(page, answered = Promise.resolve()) {
    const written = [];
    page.on('request', r => {
        if (r.url().includes('/signalk/') && r.method() !== 'GET') written.push(`${r.method()} ${r.url()}`);
    });
    await mockActiveRoute(page);
    await page.route(/\/signalk\/v1\/applicationData\/user\/unitpreferences\//, route => fulfillJson(route, 200, {}));
    await page.route(/\/signalk\/v1\/unitpreferences\/active$/, async route => {
        await answered;
        await fulfillJson(route, 200, IN_FEET);
    });
    return written;
}

const depthLimit = page => page.locator('#depth-alarm');
const unitBeside = input => input.locator('xpath=following-sibling::*[1]');
const storedDepthLimit = page => page.evaluate(() => Number(localStorage.getItem('ona.depthAlarmThreshold.v1')));

test('the readouts take the units of the server, each its own', async ({ page }) => {
    await openServerInFeet(page);
    await page.goto('map');
    await waitForMapReady(page);

    // 6.1 m of water, 16 575 m to the waypoint, 296 m off the track.
    await expect(page.locator('.hud-stack-bl .hud-value').first()).toContainText('20.0ft');
    const card = page.locator('.route-panel');
    await expect(card).toContainText('8.95nm');
    await expect(card).toContainText('971ftSTBD');
    await expect(card).toContainText('6.0kn');
});

test('a limit typed in feet is stored in metres, comes back as typed, and nothing goes to the server', async ({ page }) => {
    const written = await openServerInFeet(page);
    await page.goto('settings');
    const input = depthLimit(page);
    await expect(unitBeside(input)).toHaveText('ft');
    await expect(input).toHaveValue('6.56');
    await expect(page.locator('.units-server')).toContainText('Nautical Imperial (US), for everybody');

    // Through the field with the keys, and out again: nothing entered.
    await input.focus();
    await page.keyboard.press('Tab');
    expect(await page.evaluate(() => localStorage.getItem('ona.depthAlarmThreshold.v1'))).toBeNull();

    // A decimal comma, as a German keyboard has it.
    await input.focus();
    await page.keyboard.press('ControlOrMeta+a');
    await page.keyboard.type('10,5');
    await page.keyboard.press('Tab');
    await expect(input).toHaveValue('10.5');
    expect(await storedDepthLimit(page)).toBeCloseTo(3.2004, 9);

    await page.reload();
    await expect(input).toHaveValue('10.5');

    // Metres on this device: the same limit.
    await page.locator('#units').selectOption('nautical-metric');
    await expect(unitBeside(input)).toHaveText('m');
    await expect(input).toHaveValue('3.2');
    expect(await storedDepthLimit(page)).toBeCloseTo(3.2004, 9);
    expect(written).toEqual([]);
});

test('units that arrive while the helm types wait until the field is left', async ({ page }) => {
    let answer;
    await openServerInFeet(page, new Promise(resolve => { answer = resolve; }));
    await page.goto('settings');
    const input = depthLimit(page);
    await expect(unitBeside(input)).toHaveText('m');
    await input.focus();
    await page.keyboard.press('ControlOrMeta+a');
    await page.keyboard.type('4');

    answer();
    await expect(page.locator('.units-server')).toContainText('kn, nm, ft, inHg');
    await expect(unitBeside(input)).toHaveText('m');
    await expect(input).toHaveValue('4');

    await page.keyboard.press('Tab');
    await expect(unitBeside(input)).toHaveText('ft');
    await expect(input).toHaveValue('13.12');
    expect(await storedDepthLimit(page)).toBe(4);
});

test('the arrow keys step a limit and leave the cursor', async ({ page }) => {
    await openServerInFeet(page);
    await page.goto('settings');
    const input = depthLimit(page);
    await expect(unitBeside(input)).toHaveText('ft');
    await input.fill('163');
    await page.keyboard.press('ArrowUp');
    await expect(input).toHaveValue('164');

    // The last step: nothing is written now, so only the browser could move it.
    await page.keyboard.press('End');
    await page.keyboard.press('ArrowUp');
    await page.keyboard.press('ArrowUp');
    await expect(input).toHaveValue('164');
    expect(await input.evaluate(i => i.selectionStart)).toBe(3);
});
