// The helm's units: the preference of the server, a limit entered in it, and
// a preference that arrives while the helm types. Stubbed server.

import { chromiumOnly, expect, SHORT_RUN, test } from './fixtures.js';
import { fulfillJson, mockActiveRoute, waitForMapReady } from './helpers.js';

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

test('the server\'s units are read on the chart, and a limit is typed and stepped in them', async ({ page }) => {
    const written = await openServerInFeet(page);
    await page.goto('map');
    await waitForMapReady(page);

    // 6.1 m of water, 16 575 m to the waypoint, 296 m off the track.
    await expect(page.locator('.hud-stack-bl .hud-value').first(), 'the depth').toContainText('20.0ft');
    const card = page.locator('.route-panel');
    await expect(card, 'the distance to the waypoint').toContainText('8.95nm');
    await expect(card, 'the distance off the track').toContainText('971ftSTBD');
    await expect(card, 'the speed').toContainText('6.0kn');

    // On to the settings as a helm goes there, without another load.
    await page.getByRole('link', { name: 'Settings', exact: true }).click();
    const input = depthLimit(page);
    await expect(unitBeside(input), 'the unit of the limit').toHaveText('ft');
    await expect(input, 'the limit in feet').toHaveValue('6.56');
    await expect(page.locator('.units-server'), 'whose units they are').toContainText('Nautical Imperial (US), for everybody');

    // Through the field with the keys, and out again: nothing entered.
    await input.focus();
    await page.keyboard.press('Tab');
    expect(await page.evaluate(() => localStorage.getItem('ona.depthAlarmThreshold.v1')), 'nothing entered, nothing stored').toBeNull();

    // A decimal comma, as a German keyboard has it.
    await input.focus();
    await page.keyboard.press('ControlOrMeta+a');
    await page.keyboard.type('10,5');
    await page.keyboard.press('Tab');
    await expect(input, 'as typed').toHaveValue('10.5');
    expect(await storedDepthLimit(page), 'stored in metres').toBeCloseTo(3.2004, 9);

    await page.reload();
    await expect(input, 'after a reload').toHaveValue('10.5');

    // Metres on this device: the same limit.
    await page.locator('#units').selectOption('nautical-metric');
    await expect(unitBeside(input), 'metres chosen').toHaveText('m');
    await expect(input, 'the same limit in metres').toHaveValue('3.2');
    expect(await storedDepthLimit(page), 'the stored limit stays').toBeCloseTo(3.2004, 9);

    await page.locator('#units').selectOption('server');
    await expect(unitBeside(input), 'the server\'s again').toHaveText('ft');
    await input.fill('655');
    await page.keyboard.press('ArrowUp');
    await expect(input, 'one step up').toHaveValue('656');

    // The last step: nothing is written now, so only the browser could move it.
    await page.keyboard.press('End');
    await page.keyboard.press('ArrowUp');
    await page.keyboard.press('ArrowUp');
    await expect(input, 'no step past the last').toHaveValue('656');
    expect(await input.evaluate(i => i.selectionStart), 'the cursor stays').toBe(3);
    expect(written, 'written to the server').toEqual([]);
});

test('units that arrive while the helm types wait until the field is left', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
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
