// The chart engine picked in Settings draws the chart from then on. A boot
// that names an engine in its address wouldn't show that, so this runs on
// the leg that names none. ?glSoftware=1 only allows CI's software WebGL.

import { test, expect, MAP_ENGINE } from './fixtures.js';
import { waitForMapReady } from './helpers.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';

test('the engine picked in Settings draws the chart until another is picked', async ({ page }) => {
    test.skip(MAP_ENGINE !== '', 'the address picks the engine on this leg');
    const picker = page.locator('#map-engine');
    const chart = page.locator('#mapDiv');

    // The picker is in a section that is closed on every visit.
    const advanced = page.getByRole('button', { name: 'Advanced' });
    const openAdvanced = async () => {
        await advanced.click();
        await expect(picker).toBeVisible();
    };

    for (const engine of [ENGINE.gl, ENGINE.leaflet]) {
        await page.goto('settings');
        await openAdvanced();
        await expect(picker).not.toHaveValue(engine);
        // The pick reloads the app.
        await Promise.all([page.waitForEvent('load'), picker.selectOption(engine)]);
        await openAdvanced();
        await expect(picker).toHaveValue(engine);

        await page.goto('map?glSoftware=1');
        await waitForMapReady(page);
        await expect(chart).toHaveAttribute('data-map-engine', engine);
        await expect(page.locator('#blazor-error-ui')).toBeHidden();
    }
});
