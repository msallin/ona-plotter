// The Crow's Nest points of interest, with the plugin's answers served by the
// spec: the Layers panel offers them only while the server names the plugin,
// a ticked type is drawn and a tap on a mark opens its popup with the details
// and the credit.
//
//   BASE_URL=http://localhost:5282/ npx playwright test crows-nest.spec.js

import { test, expect, popup, POPUP } from './fixtures.js';
import {
    waitForMapReady, tapUntilOpen, blockBaseTiles, fulfillJson, controllableStream, expectTouchTargets,
} from './helpers.js';
import { startAt } from './chartPixels.js';

const ZOOM = 14;
const boat = { latitude: 41.48, longitude: -71.33 };
const pier = { latitude: 41.49, longitude: -71.32 };
const PLUGIN = 'signalk-crows-nest';

const entry = (name) => ({
    name,
    position: pier,
    properties: {
        plugin: PLUGIN, source: 'openseamap', attribution: 'OpenStreetMap contributors', crowsNest: { type: 'Marina' },
    },
});

const detail = {
    properties: {
        crowsNest: {
            schemaVersion: 1,
            sections: [{
                id: 'dockage', title: 'Dockage',
                items: [{ label: 'Maximum LOA', value: 150, kind: 'measure', unit: 'Foot' }],
            }],
        },
    },
};

/** Answers as a server with the plugin (`providers` names it) does. */
async function serveCrowsNest(page, providers) {
    await page.route(/\/signalk\/v2\/api\/resources\/notes(\/[^?]*)?(\?.*)?$/, (route) => {
        const { pathname, searchParams } = new URL(route.request().url());
        if (pathname.endsWith('/_providers')) return fulfillJson(route, 200, providers);
        // The helm's own notes are read without a provider.
        if (pathname.endsWith('/notes')) {
            return fulfillJson(route, 200,
                searchParams.get('provider') === PLUGIN ? { 'openseamap-1': entry('Test Pier') } : {});
        }
        return fulfillJson(route, 200, detail);
    });
}

async function openChart(page, providers) {
    await blockBaseTiles(page);
    await controllableStream(page, [{ path: 'navigation.position', value: boat }]);
    await serveCrowsNest(page, providers);
    await startAt(page, pier, ZOOM);
    await page.goto('map');
    await waitForMapReady(page);
}

const openLayers = (page) => page.locator('.ctrl-btn:has-text("Layers")').click();

test('without the plugin the Layers panel has no Crow\'s Nest section', async ({ page }) => {
    await openChart(page, []);
    await openLayers(page);
    await expect(page.locator('.section-toggle:has-text("Misc")')).toBeVisible();
    await expect(page.locator('.section-toggle:has-text("Crow\'s Nest")')).toHaveCount(0);
});

test('a ticked type is drawn, and a tap on its mark tells the details and the credit', async ({ page }) => {
    test.setTimeout(120_000);
    await openChart(page, [PLUGIN]);
    await openLayers(page);
    await page.locator('.section-toggle:has-text("Crow\'s Nest")').click();
    await page.locator('.chart-item:has-text("Marina") input[type=checkbox]').check();
    await openLayers(page);

    await tapUntilOpen(page, POPUP.crowsNest, () => pier, { zoom: ZOOM });

    const box = page.locator(popup(POPUP.crowsNest));
    await expect(box).toContainText('Test Pier');
    await expect(box).toContainText('advisory, not from the chart');
    await expect(box).toContainText('Maximum LOA: 45 m');
    await expect(box).toContainText('OpenStreetMap contributors');
});

test.describe('on a phone', () => {
    test.use({ viewport: { width: 390, height: 664 }, hasTouch: true });

    test('long details scroll inside the popup, and Retry and close take a finger', async ({ page, pageErrors }) => {
        test.setTimeout(120_000);
        pageErrors.allow(/status of 503/);
        await openChart(page, [PLUGIN]);
        await page.route(/\/resources\/notes\/openseamap-1/, (route) => fulfillJson(route, 503, {}));
        await openLayers(page);
        await page.locator('.section-toggle:has-text("Crow\'s Nest")').click();
        await page.locator('.chart-item:has-text("Marina") input[type=checkbox]').check();
        await openLayers(page);
        await tapUntilOpen(page, POPUP.crowsNest, () => pier, { zoom: ZOOM });
        const box = page.locator(popup(POPUP.crowsNest));
        await expect(box).toContainText('Details could not be loaded.');
        await expectTouchTargets(page, `${popup(POPUP.crowsNest)} .crows-nest-retry`);

        await page.route(/\/resources\/notes\/openseamap-1/, (route) => fulfillJson(route, 200, {
            properties: {
                crowsNest: {
                    schemaVersion: 1,
                    sections: [{
                        id: 'services', title: 'Services',
                        items: Array.from({ length: 60 }, (_, i) => ({ label: `Service ${i}`, value: true, kind: 'flag' })),
                    }],
                },
            },
        }));
        await box.locator('.crows-nest-retry').click();
        await expect(box).toContainText('Service 59');

        const content = box.locator('.ona-popup-content');
        const size = await content.evaluate((el) => {
            el.scrollTop = el.scrollHeight;
            return { scrolled: el.scrollTop, height: el.clientHeight, view: window.innerHeight };
        });
        expect(size.scrolled).toBeGreaterThan(0);
        expect(size.height).toBeLessThan(size.view * 0.7);
    });
});
