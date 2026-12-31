// The place search of the chart page, with the online geocoders stubbed: a
// picked place has the chart centred on it under a pin, on a desk and behind
// the magnifier of a phone, and a geocoder that fails says so.
//
//   BASE_URL=http://localhost:5282/ npx playwright test search.spec.js

import { test, expect, chromiumOnly } from './fixtures.js';
import { controllableStream, drawnCamera, fulfillJson, screenPointOf, waitForMapReady } from './helpers.js';
import { installPixelReader } from './chartPixels.js';

const BOAT = { latitude: 43.2, longitude: -7.6 };
const PLACES = [
    { name: 'Harbour Town', latitude: 54.32, longitude: 10.14 },
    { name: 'Harbour Bay', latitude: 47.5, longitude: -3.1 },
];
const GEOCODERS = /photon\.komoot\.io|nominatim\.openstreetmap\.org/;

/** Opens the chart of a boat far from the places, which Photon answers with. */
async function openChart(page) {
    await page.route(/photon\.komoot\.io/, route => fulfillJson(route, 200, {
        features: PLACES.map(({ name, latitude, longitude }) =>
            ({ geometry: { coordinates: [longitude, latitude] }, properties: { name, country: 'Nowhere' } })),
    }));
    await controllableStream(page, [{ path: 'navigation.position', value: BOAT }]);
    await page.goto('map');
    await waitForMapReady(page);
}

/** Whether something is drawn over the flat chart round `place`. */
async function drawnOn(page, place) {
    const { x, y } = await screenPointOf(page, place);
    const png = (await page.screenshot({ clip: { x: x - 12, y: y - 12, width: 24, height: 24 }, scale: 'css' }))
        .toString('base64');
    await installPixelReader(page);
    return page.evaluate(async (b64) => {
        const { d } = await window.__onaSpecPixels.decode(b64);
        for (let i = 4; i < d.length; i += 4) {
            if (Math.abs(d[i] - d[0]) + Math.abs(d[i + 1] - d[1]) + Math.abs(d[i + 2] - d[2]) > 30) return true;
        }
        return false;
    }, png);
}

async function expectCentredOn(page, place) {
    await expect.poll(async () => {
        const c = await drawnCamera(page);
        return Math.abs(c.latitude - place.latitude) < 1e-4 && Math.abs(c.longitude - place.longitude) < 1e-4;
    }, { message: `the chart centred on ${place.name}` }).toBe(true);
}

const box = (page) => page.getByRole('searchbox', { name: 'Search for a place' });
const options = (page) => page.getByRole('option');

test('a place picked with the keys is centred under a pin, which the cross takes off', async ({ page, browserName }) => {
    chromiumOnly(browserName, 'the phone test searches on WebKit too');
    await openChart(page);
    await box(page).fill('harbour');
    await expect(options(page)).toHaveCount(2);
    await box(page).press('ArrowDown');
    await box(page).press('Enter');

    await expect(box(page)).toHaveValue('Harbour Bay');
    await expectCentredOn(page, PLACES[1]);
    await expect.poll(() => drawnOn(page, PLACES[1]), { message: 'the pin on the place' }).toBe(true);

    await page.getByRole('button', { name: 'Clear search' }).click();
    await expect.poll(() => drawnOn(page, PLACES[1]), { message: 'the pin gone' }).toBe(false);
});

test('a failing geocoder is told as no result', async ({ page, browserName }) => {
    chromiumOnly(browserName, 'no matter of the engine');
    await openChart(page);
    await page.route(GEOCODERS, route => route.abort());
    await box(page).fill('harbour');
    await expect(page.getByRole('status').filter({ hasText: 'No results' })).toContainText('Check your connection?');
});

test.describe('on a phone', () => {
    test.use({ viewport: { width: 390, height: 844 }, hasTouch: true });

    test('the search opens from the magnifier and a picked place closes it', async ({ page }) => {
        await openChart(page);
        await expect(box(page)).toBeHidden();
        await page.getByRole('button', { name: 'Search for a place' }).tap();
        await box(page).fill('harbour');
        await options(page).filter({ hasText: 'Harbour Bay' }).tap();

        await expect(box(page)).toBeHidden();
        await expectCentredOn(page, PLACES[1]);
        await expect.poll(() => drawnOn(page, PLACES[1]), { message: 'the pin on the place' }).toBe(true);
    });
});
