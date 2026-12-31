// Every limit on the Settings page can be read whole, with its unit beside it,
// on the narrowest phone, on a phone held sideways and in the two columns of an
// upright tablet. So can the anchor's radius on the chart. WebKit reads the
// Settings page; the chart's chips are Chromium's.

import { chromiumOnly, expect, SHORT_RUN, test } from './fixtures.js';
import { atEachViewport, controllableStream, waitForMapReady } from './helpers.js';

const VIEWPORTS = [
    { width: 320, height: 568 },
    { width: 390, height: 844 },
    { width: 820, height: 1180 },
    { width: 844, height: 390 },
].map(v => ({ ...v, name: `${v.width}x${v.height}` }));

/** Limits of many digits, in the longest units: a hint in feet beside the
 * alarm distance, five digits for the warning's. */
const STORED = {
    'ona.units.v1': 'imperial-us',
    'ona.cpaSailingArea.v1': 'custom',
    'ona.cpaAlarmNm.v1': '0.0987',
    'ona.cpaWarnNm.v1': '19.8765',
    'ona.tcpaAlarmMin.v1': '230',
    'ona.tcpaWarnMin.v1': '240',
    'ona.depthAlarmThreshold.v1': '199.123',
    'ona.anchorTideSafetyMargin.v1': '19.876',
    'ona.arrivalCircleMeters.v1': '987.65',
};

/** What of the page's number fields and their units cannot be read: "cpa-warn-nm
 * 22.873 needs 52 px of 31". */
function unreadable() {
    const pen = document.createElement('canvas').getContext('2d');
    const found = [];
    const fields = [...document.querySelectorAll('.app-page .input-group input')]
        .filter(input => input.type === 'number' || input.inputMode === 'decimal');
    for (const input of fields) {
        const name = input.id || input.ariaLabel;
        const style = getComputedStyle(input);
        pen.font = `${style.fontStyle} ${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
        const needs = pen.measureText(input.value).width;
        const has = input.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
        if (needs > has) found.push(`${name} ${input.value} needs ${Math.ceil(needs)} px of ${Math.floor(has)}`);

        // A count ("3 rings") has its word in front of it.
        const unit = input.nextElementSibling;
        if (!unit) continue;
        const [a, b] = [input.getBoundingClientRect(), unit.getBoundingClientRect()];
        if (Math.abs(a.top - b.top) > 1 || b.left < a.right - 2) found.push(`${name}: "${unit.textContent}" is not beside it`);
        if (unit.scrollWidth > unit.clientWidth || b.right > innerWidth) found.push(`${name}: "${unit.textContent}" is cut`);
    }
    return { count: fields.length, found };
}

test('every limit is read whole, with its unit, at every size, in big type too', async ({ page }) => {
    await page.setViewportSize(VIEWPORTS[0]);
    await page.addInitScript(stored => {
        for (const [key, value] of Object.entries(stored)) localStorage.setItem(key, value);
    }, STORED);
    await page.goto('settings');
    const check = async () => {
        await expect(page.locator('#cpa-warn-nm')).toHaveValue('22.873');
        const { count, found } = await page.evaluate(unreadable);
        expect(count).toBeGreaterThan(8);
        expect(found).toEqual([]);
    };
    // Settings has no map for the default reopen to wait for.
    const reopen = () => page.reload();
    await atEachViewport(page, VIEWPORTS, check, reopen);

    await page.getByRole('switch', { name: 'Big screen mode' }).check();
    await atEachViewport(page, VIEWPORTS.map(v => ({ ...v, name: `${v.name}, big type` })), check, reopen);
});

test('an anchor radius that is no round number has its chip in the row at 320 px, in big type too', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    await page.setViewportSize({ width: 320, height: 568 });
    await page.addInitScript(() => localStorage.setItem('ona.units.v1', 'nautical-imperial-us'));
    await controllableStream(page, [
        { path: 'navigation.position', value: { latitude: 43.2, longitude: -7.6 } },
        { path: 'navigation.anchor.position', value: { latitude: 43.2001, longitude: -7.6 } },
        { path: 'navigation.anchor.maxRadius', value: 50 },
    ]);
    await page.goto('map');
    await waitForMapReady(page);

    const panel = page.locator('.anchor-edit-bar[role=dialog]');
    const chipsFit = async (type) => {
        await page.locator('.anchor-panel-tappable').click();
        await expect(panel.locator('.anchor-edit-chips > .map-btn'), type)
            .toHaveText([/Auto/, '75ft', '100ft', '150ft', '164ft', '250ft', '350ft']);
        await expect(panel.locator('[aria-checked=true]'), type).toHaveText('164ft');
        for (const button of await panel.locator('button, input').all()) {
            const name = (await button.textContent()).trim() || 'chain';
            const { cut, covered } = await button.evaluate(b => {
                const r = b.getBoundingClientRect();
                return {
                    cut: r.left < 0 || r.right > innerWidth || b.scrollWidth > b.clientWidth + 1,
                    covered: !b.contains(document.elementFromPoint(r.x + r.width / 2, r.y + r.height / 2)),
                };
            });
            expect({ type, name, cut, covered }).toEqual({ type, name, cut: false, covered: false });
        }
    };
    await chipsFit('normal type');

    await page.evaluate(() => window.Blazor.navigateTo('settings'));
    await page.getByRole('switch', { name: 'Big screen mode' }).check();
    await page.evaluate(() => window.Blazor.navigateTo('map'));
    await waitForMapReady(page);
    await expect(page.locator('.page')).toHaveClass(/\bpage-big-type\b/);
    await chipsFit('big type');
});
