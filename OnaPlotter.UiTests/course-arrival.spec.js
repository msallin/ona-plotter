// The boat reaches a waypoint of the active route: a banner with sound, by
// default, and auto-advance, here or on the server, moves the route on. The
// banner outlasts the move, which is quicker than the helm can read it. The
// banner's "Next WP", without auto-advance, is in MainLayoutMapTopbarTests.
//
// No SignalK server: the course, its flags and the pointIndex PUT are
// mocked (routeScene.js).
//
// Run with:
//   BASE_URL=http://localhost:5282 \
//     npx playwright test course-arrival.spec.js

import { test, expect, chromiumOnly, SHORT_RUN } from './fixtures.js';
import { ROUTE, mockRoute, openChart } from './routeScene.js';

const CIRCLE_ENTERED = 'notifications.navigation.course.arrivalCircleEntered';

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

const tones = page => page.evaluate(() => window.__tones);
const banner = page => page.locator('.alarm-banner', { hasText: 'APPROACH' });

test('a waypoint reached shows a banner with sound, and the route moves on', async ({ page }) => {
    await page.addInitScript(() => {
        window.__tones = 0;
        const start = OscillatorNode.prototype.start;
        OscillatorNode.prototype.start = function (...args) {
            window.__tones++;
            return start.apply(this, args);
        };
    });
    await page.clock.install();
    const { pointIndexPuts, send } = await mockRoute(page, { values: [left] });
    await openChart(page);
    await expect(banner(page)).toHaveCount(0);
    expect(await tones(page)).toBe(0);

    send([...near(1), entered]);

    await expect(banner(page)).toContainText(`Waypoint reached on ${ROUTE.name}`);
    await expect(banner(page)).toHaveClass(/alarm-banner-warn/);
    await expect.poll(() => tones(page)).toBeGreaterThan(0);
    await page.clock.fastForward(3_000);
    await expect.poll(() => pointIndexPuts, { timeout: 15_000 }).toEqual([{ value: 1 }]);
    send([left, { path: 'navigation.course.calcValues.distance', value: 5_600 }]);

    // The helm still reads it on the next leg; then it goes by itself.
    await expect(page.locator('.toast-item', { hasText: 'Next waypoint' })).toBeVisible();
    await expect(banner(page)).toBeVisible();
    await page.clock.fastForward(5_000);
    await expect(banner(page)).toHaveCount(0, { timeout: 15_000 });
    expect(pointIndexPuts).toEqual([{ value: 1 }]);
});

test('a server that moves the route on by itself is left to it, and the waypoint is told', async ({ page, browserName }) => {
    chromiumOnly(browserName, SHORT_RUN);
    await page.clock.install();
    const { pointIndexPuts, send, moveOn } = await mockRoute(page, { autoAdvance: 'either' });
    await openChart(page);

    send(near(1));
    moveOn();
    send([{ path: 'navigation.course.calcValues.distance', value: 5_600 }]);

    await expect(banner(page)).toContainText(`Waypoint reached on ${ROUTE.name}`);
    await expect(banner(page).getByText('Next WP')).toHaveCount(0);
    await page.clock.fastForward(12_000);
    await expect(banner(page)).toHaveCount(0, { timeout: 15_000 });
    await expect(page.locator('.toast-item', { hasText: 'Next waypoint' })).toHaveCount(0);
    expect(pointIndexPuts).toEqual([]);
});
