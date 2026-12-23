// The boat reaches a waypoint of the active route: a banner with sound, by
// default, and auto-advance moves the route on. The banner outlasts the
// move, which is quicker than the helm can read it.
//
// No SignalK server: the course, its flags and the pointIndex PUT are
// mocked (routeScene.js).
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test course-arrival.spec.js

import { test, expect } from './fixtures.js';
import { ROUTE, mockRoute, openChart } from './routeScene.js';

const CIRCLE_ENTERED = 'notifications.navigation.course.arrivalCircleEntered';
const LAST = ROUTE.points.length;

const entered = { path: CIRCLE_ENTERED, value: { state: 'alert', method: ['visual', 'sound'], message: 'Entered arrival zone' } };
const left = { path: CIRCLE_ENTERED, value: { state: 'normal', method: [], message: '' } };

/** The boat 20 m short of waypoint `n`, whose circle is 100 m. */
const near = n => {
    const { latitude, longitude } = ROUTE.points[n - 1];
    return [
        { path: 'navigation.position', value: { latitude: latitude - 0.00018, longitude } },
        { path: 'navigation.course.arrivalCircle', value: 100 },
        { path: 'navigation.course.calcValues.distance', value: 20 },
    ];
};

/** Counts the tones the page starts, and opens the chart on the way to
 *  waypoint `next`. */
async function sailTo(page, next, { autoAdvance = true } = {}) {
    await page.addInitScript(advance => {
        if (!advance) localStorage.setItem('ona.autoAdvanceWaypoints.v1', 'false');
        window.__tones = 0;
        const start = OscillatorNode.prototype.start;
        OscillatorNode.prototype.start = function (...args) {
            window.__tones++;
            return start.apply(this, args);
        };
    }, autoAdvance);
    const route = await mockRoute(page, { next, values: [left] });
    await openChart(page);
    return route;
}

const tones = page => page.evaluate(() => window.__tones);
const banner = page => page.locator('.alarm-banner', { hasText: 'APPROACH' });
const nextButton = page => banner(page).locator('.alarm-action', { hasText: 'Next WP' });

test('a waypoint reached shows a banner with sound, and the route moves on', async ({ page }) => {
    const { pointIndexPuts, send } = await sailTo(page, 1);
    await expect(banner(page)).toHaveCount(0);
    expect(await tones(page)).toBe(0);

    send([...near(1), entered]);

    await expect(banner(page)).toContainText(`Waypoint reached on ${ROUTE.name}`);
    await expect(banner(page)).toHaveClass(/alarm-banner-warn/);
    await expect.poll(() => tones(page)).toBeGreaterThan(0);
    await expect.poll(() => pointIndexPuts, { timeout: 15_000 }).toEqual([{ value: 1 }]);
    send([left, { path: 'navigation.course.calcValues.distance', value: 5_600 }]);

    // The helm still reads it on the next leg; then it goes by itself.
    await expect(page.locator('.toast-item', { hasText: 'Next waypoint' })).toBeVisible();
    await expect(banner(page)).toBeVisible();
    await expect(banner(page)).toHaveCount(0, { timeout: 15_000 });
    expect(pointIndexPuts).toEqual([{ value: 1 }]);
});

test('without auto-advance the route waits for the banner\'s "Next WP"', async ({ page }) => {
    const { pointIndexPuts, send } = await sailTo(page, 1, { autoAdvance: false });

    send([...near(1), entered]);

    await expect(nextButton(page)).toBeVisible();
    // Longer than auto-advance would take.
    await page.waitForTimeout(5_000);
    expect(pointIndexPuts).toEqual([]);

    await nextButton(page).click();

    await expect.poll(() => pointIndexPuts).toEqual([{ value: 1 }]);
    await expect(banner(page)).toHaveCount(0);
});

test('at the last waypoint the banner offers no next one', async ({ page }) => {
    const { pointIndexPuts, send } = await sailTo(page, LAST);

    send([...near(LAST), entered]);

    await expect(banner(page)).toContainText('Waypoint reached');
    await expect(page.locator('.toast-item', { hasText: 'Arrived at final waypoint' })).toBeVisible({ timeout: 15_000 });
    await expect(nextButton(page)).toHaveCount(0);
    expect(pointIndexPuts).toEqual([]);
});
