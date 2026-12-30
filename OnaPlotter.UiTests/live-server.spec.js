// What no fake can prove, on the dev SignalK server: a MOB raised on one
// plotter is seen and cleared on another, and a helm who signs in can write.
//
//   BASE_URL=http://localhost:5282/ SK_USER=admin SK_PASSWORD=admin \
//     npx playwright test live-server.spec.js --project chromium

import { test, expect, chromiumOnly, popup, POPUP } from './fixtures.js';
import { centreOn, scene, stopFollowing, tapUntilOpen, waitForMapReady, withoutRadar } from './helpers.js';
import { startAt } from './chartPixels.js';
import { answerDialog, clickAt, dialog, pixelsAt, toast } from './editScene.js';
import { watchPageErrors } from './pageErrors.js';
import { SK_URL, readState, serveMode } from './serverModes.js';
import { DISMISSED_HINTS, storageStateOf } from './storage-state.js';

test.use({ server: 'write' });

test.beforeEach(({ browserName }) => chromiumOnly(browserName, 'what is proven here is the server\'s part'));

/** Metres from `a` to `b`, on a flat earth: enough for the scene. */
const metres = (a, b) => Math.hypot(a.latitude - b.latitude,
    (a.longitude - b.longitude) * Math.cos(a.latitude * Math.PI / 180)) * 111_320;

test('a MOB raised on one plotter shows on another without a reload, and two taps there clear it on both', async ({
    page, browser, baseURL, request, serverApi,
}) => {
    // Two plotters start, and the boat sails on until the line to the MOB is long.
    test.setTimeout(150_000);
    const ZOOM = 19;
    const context = await browser.newContext();
    try {
        await serveMode(context, 'write', baseURL);
        const second = await context.newPage();
        const secondErrors = watchPageErrors(second);
        const plotters = [page, second];
        for (const plotter of plotters) {
            // Its echoes lie over the line to the MOB, some in red.
            await withoutRadar(plotter);
            await plotter.goto('map');
            await waitForMapReady(plotter);
            await stopFollowing(plotter);
        }

        const button = plotter => plotter.locator('.ctrl-btn-mob');
        const banner = plotter => plotter.locator('.alarm-banner', { hasText: 'MOB' });
        const activeMobs = async () => (await readState(serverApi)).alarms
            .filter(({ alarm }) => alarm.path.startsWith('notifications.mob'));
        const boat = async () => (await scene(request)).self;
        for (const plotter of plotters) await expect(banner(plotter)).toHaveCount(0);

        const before = await boat();
        await button(page).click();

        await expect(button(page)).toHaveClass(/\bactive\b/);
        for (const plotter of plotters) await expect(banner(plotter)).toBeVisible();
        await expect.poll(activeMobs, { message: 'the MOB on the server' }).toHaveLength(1);
        let pin;
        await expect.poll(async () => {
            pin = Object.values((await readState(serverApi)).waypoints).find(w => w.feature.properties?.isMob);
            return pin?.feature.properties.isActive;
        }, { message: 'the MOB\'s waypoint on the server' }).toBe(true);
        const [longitude, latitude] = pin.feature.geometry.coordinates;
        const mob = { latitude, longitude };
        // On the way the boat made meanwhile; a plotter's fix is some seconds
        // older than the server's.
        const after = await boat();
        expect(metres(before, mob) + metres(mob, after), 'the way over the MOB').toBeLessThan(metres(before, after) + 100);

        for (const plotter of plotters) await tapUntilOpen(plotter, POPUP.mob, () => mob, { zoom: ZOOM });

        /** How many pixels in the MOB's colour lie round a point of the line
         * from the boat, clear of the MOB, its circle and the line's label;
         * null while the boat is too near for that. The boat turns, and a
         * plotter's fix is older than the server's: the line is up to some
         * 20 px off. */
        const linePixels = async (plotter) => {
            const own = await boat();
            if (metres(own, mob) < 90) return null;
            const part = (from, to) => from + 0.75 * (to - from);
            const place = { latitude: part(mob.latitude, own.latitude), longitude: part(mob.longitude, own.longitude) };
            await centreOn(plotter, place, ZOOM);
            const color = await plotter.evaluate(() => getComputedStyle(document.documentElement).getPropertyValue('--map-mob').trim());
            return (await pixelsAt(plotter, [place], color, 30, 60))[0];
        };
        for (const plotter of plotters) {
            await expect.poll(() => linePixels(plotter), { message: 'the line from the boat to the MOB', timeout: 30_000 })
                .toBeGreaterThanOrEqual(20);
        }

        await button(second).click();
        await expect(button(second)).toContainText('Confirm?');
        expect(await activeMobs()).toHaveLength(1);
        await expect(banner(second)).toBeVisible();
        await button(second).click();

        await expect.poll(activeMobs, { message: 'no active MOB on the server' }).toEqual([]);
        for (const plotter of plotters) {
            await expect(banner(plotter)).toHaveCount(0);
            await expect(button(plotter)).not.toHaveClass(/\bactive\b/);
            await expect(plotter.locator(popup(POPUP.mob))).toHaveCount(0);
            await expect.poll(() => linePixels(plotter), { message: 'the line to the MOB gone' }).toBe(0);
            // What stays is a waypoint, as history.
            await tapUntilOpen(plotter, POPUP.waypoint, () => mob, { zoom: ZOOM });
        }
        await secondErrors.expectNone('on the second plotter');
    } finally {
        await context.close();
    }
});

test.describe('without a session', () => {
    test.use({ storageState: ({ baseURL }, use) => use(storageStateOf(baseURL, DISMISSED_HINTS)) });

    test('a helm signs in, stores a waypoint, is still signed in after a reload, deletes it and signs out', async ({
        page, pageErrors, serverApi,
    }) => {
        test.setTimeout(120_000);
        const refused = new RegExp(`status of 401 .*\\[${SK_URL}/signalk/(v1/auth/login|v2/api/resources/waypoints/[\\w-]+)\\]$`);
        pageErrors.allow(refused);

        // Away from the scene's vessels.
        const PLACE = { latitude: 43.1, longitude: -7.6 };
        await startAt(page, PLACE, 14);

        const username = page.locator('#standaloneUsernameInput');
        const signedIn = page.getByText(`Signed in as ${process.env.SK_USER}.`);
        const goTo = path => page.locator(`.nav-link[href="${path}"]`).click();
        const openSignIn = () => page.getByRole('button', { name: 'Advanced' }).click();
        const signInWith = async (password) => {
            await username.fill(process.env.SK_USER);
            await page.locator('#standalonePasswordInput').fill(password);
            await page.getByRole('button', { name: 'Sign in', exact: true }).click();
        };
        /** Saves a waypoint from the chart's menu. */
        const saveWaypoint = async (name) => {
            await goTo('map');
            await waitForMapReady(page);
            await clickAt(page, PLACE, { button: 'right' });
            await page.locator('.ctx-menu-item', { hasText: 'Create Waypoint' }).click();
            await page.getByLabel('Waypoint name').fill(name);
            await page.locator('.waypoint-dialog').getByRole('button', { name: 'Save', exact: true }).click();
        };
        const namesOnServer = async () => Object.values((await readState(serverApi)).waypoints).map(w => w.name);

        await page.goto('settings');
        await waitForMapReady(page);
        await openSignIn();
        await page.getByRole('switch', { name: 'Standalone mode' }).check();
        await signInWith(`not ${process.env.SK_PASSWORD}`);
        await expect(page.getByText('Sign-in failed.')).toBeVisible();
        await expect(page.getByLabel('Remember session')).toBeChecked();
        await signInWith(process.env.SK_PASSWORD);
        await expect(signedIn).toBeVisible();

        await saveWaypoint('Signed in');
        await expect(toast(page, 'Saved waypoint \'Signed in\'')).toBeVisible();
        expect(await namesOnServer()).toContain('Signed in');

        await page.reload();
        await waitForMapReady(page);
        await goTo('settings');
        await openSignIn();
        await expect(signedIn).toBeVisible();

        await goTo('resources');
        await page.getByRole('tab', { name: /Waypoints/ }).click();
        await page.getByRole('row', { name: 'Signed in' }).getByRole('button', { name: 'Delete' }).click();
        await expect(dialog(page)).toContainText('Delete waypoint \'Signed in\'?');
        await answerDialog(page, 'Confirm');
        await expect.poll(namesOnServer).not.toContain('Signed in');

        await goTo('settings');
        await openSignIn();
        await page.getByRole('button', { name: 'Sign out' }).click();
        await expect(username).toBeVisible();
        await expect(signedIn).toHaveCount(0);
        await saveWaypoint('Signed out');
        await expect(toast(page, 'Save waypoint \'Signed out\' failed')).toBeVisible();
        expect(await namesOnServer()).not.toContain('Signed out');
    });
});
