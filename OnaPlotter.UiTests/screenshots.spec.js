// Captures the SignalK App Store screenshots into npm/screenshots/.
// Run through `npm run screenshots` (playwright.screenshots.config.js)
// against the dev SignalK stack moved onto open water and a local
// OnaPlotter pointed at it:
//
//   FAKE_CENTRE_LAT=50.785 FAKE_CENTRE_LON=-1.27 scripts/dev-sk.sh restart
//   BASE_URL=http://localhost:5282/ SK_USER=admin SK_PASSWORD=admin npm run screenshots
//
// The fake-data seed is fixed, so a re-run reproduces the same scene
// give or take the vessels' movement since the stack started: restart
// the stack right before a run, or targets drift off the chart.
//
// Store limits: 1280x800 recommended, under ~500 KB each, at most six
// shown, the first is the hero image. JPEG keeps chart tiles small.
//
// When adding, removing or renaming a shot, update signalk.screenshots
// in npm/package.json (same order: the first entry is the hero).

import { test, POPUP } from './fixtures.js';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { mkdirSync } from 'node:fs';
import { scene, tapUntilOpen, waitForMapReady } from './helpers.js';

const OUT_DIR = join(dirname(fileURLToPath(import.meta.url)), '..', 'npm', 'screenshots');
mkdirSync(OUT_DIR, { recursive: true });

/** Tile loads and the AIS fan-in settle within this on the dev stack. */
const SETTLE_MS = 6_000;

test.use({ server: 'live' });

// The store shows the real map.
test.beforeEach(({ page }) => page.route(/^https:/, (route) => route.continue()));

async function shoot(page, name) {
    await page.screenshot({ path: join(OUT_DIR, name), type: 'jpeg', quality: 82 });
}

async function open(page, route) {
    await page.goto(route);
    await waitForMapReady(page);
    await page.waitForTimeout(SETTLE_MS);
}

test('chart with AIS and seamarks', async ({ page }) => {
    await open(page, 'map');
    await shoot(page, 'map.jpg');
});

test('AIS target popup', async ({ page, request }) => {
    await open(page, 'map');
    await tapUntilOpen(page, POPUP.ais, async () =>
        (await scene(request)).targets.find(t => t.name === 'SALTY BREEZE'));
    await page.waitForTimeout(1_500);
    await shoot(page, 'ais-target.jpg');
});

test('night mode', async ({ page }) => {
    await open(page, 'map');
    await page.locator('.topbar-night-btn').click();
    await page.waitForTimeout(1_500);
    await shoot(page, 'night.jpg');
});

test('layers panel', async ({ page }) => {
    await open(page, 'map');
    await page.locator('.ctrl-btn:has-text("Layers")').click();
    await page.locator('.section-toggle', { hasText: 'Vessels' }).click();
    await page.waitForTimeout(1_000);
    await shoot(page, 'layers.jpg');
});

test('SailSteer', async ({ page }) => {
    await open(page, 'sailsteer');
    await shoot(page, 'sailsteer.jpg');
});

test('dashboard', async ({ page }) => {
    await open(page, '');
    await shoot(page, 'dashboard.jpg');
});
