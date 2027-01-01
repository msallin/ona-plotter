// The staged npm package starts: the last look at it before it goes to users.
// ci.yml runs it on the folder it packs, publish.yml on the tarball it packed.
// It needs nothing but that folder, no server and no network. What the app does
// on a server is installed.spec.js's.
//
//   WEBAPP=../npm/staging/signalk-onaplotter/public npm run test:boot

import { test as base, expect } from './fixtures.js';
import { waitForMapReady } from './helpers.js';
import { startWebappHost } from './installedHost.js';

const test = base.extend({
    baseURL: async ({ browserName: _any }, use) => {
        const host = await startWebappHost(process.env.WEBAPP);
        await use(host.url);
        host.close();
    },
});

test('the app starts and draws its chart', async ({ page }) => {
    await page.goto('');
    await waitForMapReady(page);
    await page.locator('.sidebar').getByRole('link', { name: 'Chart', exact: true }).click();
    await expect(page.locator('[data-map-ready="1"]')).toBeAttached({ timeout: 30_000 });
});
