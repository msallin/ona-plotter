// The servers a test can have (README "The server of a test"): what a page
// raises in `quiet` leaves the browser on none of its tabs, and in `write` the
// next test finds the server as it was.
//
//   BASE_URL=http://localhost:5282/ SK_USER=admin SK_PASSWORD=admin \
//     npx playwright test isolation.spec.js

import { test, expect, chromiumOnly } from './fixtures.js';
import { waitForMapReady } from './helpers.js';
import { SK_URL, clearMobs, putBack, readState } from './serverModes.js';

const isServer = (url) => new URL(url).host === new URL(SK_URL).host;

test('a MOB raised on a quiet chart, or on a second tab of it, reaches no server', async ({ context, page }) => {
    const raises = [];
    /** What was asked of the server and not answered here. */
    const left = [];
    context.on('requestfinished', async (request) => {
        if (!isServer(request.url())) return;
        const answer = `${request.method()} ${request.url()}`;
        if (request.method() === 'POST' && request.url().endsWith('/v2/api/notifications')) raises.push(request.postDataJSON().path);
        // An answer of the test's own comes from no address.
        if (await (await request.response()).serverAddr()) left.push(answer);
    });
    context.on('requestfailed', (request) => {
        const { errorText } = request.failure();
        // The app cancels reads it no longer waits for.
        if (isServer(request.url()) && !/abort|cancel/i.test(errorText)) left.push(`${errorText}: ${request.url()}`);
    });
    // Not for a routed one.
    const watchSockets = (tab) => tab.on('websocket', (socket) => left.push(socket.url()));

    const second = await context.newPage();
    for (const tab of [page, second]) {
        watchSockets(tab);
        await tab.goto('map');
        await waitForMapReady(tab);
    }
    for (const [i, tab] of [page, second].entries()) {
        const raised = raises.length;
        await tab.locator('.ctrl-btn-mob').click();
        await expect.poll(() => raises.length, { message: `a raise by tab ${i + 1}` }).toBe(raised + 1);
        await expect(tab.locator('.alarm-banner', { hasText: 'MOB' }).first()).toBeVisible();
    }
    expect(raises.every((path) => path.includes('mob')), raises.join()).toBe(true);
    expect(left).toEqual([]);
});

test.describe('the real server', () => {
    test.use({ server: 'write' });
    test.describe.configure({ mode: 'serial' });
    test.beforeEach(({ browserName }) => chromiumOnly(browserName, 'no page is looked at'));

    const API = '/signalk/v2/api';
    const COURSE = `${API}/vessels/self/navigation/course`;
    const waypointAt = (id) => `${API}/resources/waypoints/${id}`;
    const [KEPT, GONE, NEW] = ['0f0e0d0c-0b0a-4908-8706-050403020100', '0f0e0d0c-0b0a-4908-8706-050403020101',
        '0f0e0d0c-0b0a-4908-8706-050403020102'];
    const waypoint = (name, properties = {}) =>
        ({ name, feature: { type: 'Feature', geometry: { type: 'Point', coordinates: [-7.6, 43.2] }, properties } });
    const alarm = (path, message) => ({ path, state: 'alarm', method: ['visual'], message });
    /** The ids of the MOBs in it: another alarm may stand on the server. */
    const mobs = ({ alarms }) => alarms.filter((a) => a.alarm.path.startsWith('notifications.mob.')).map((a) => a.id);

    test('takes a waypoint and a MOB', async ({ serverApi }) => {
        await serverApi('PUT', waypointAt(NEW), waypoint('Isolation'));
        await serverApi('POST', `${API}/notifications/mob`, { message: 'Isolation' });
        const state = await readState(serverApi);
        expect(state.waypoints).toHaveProperty(NEW);
        expect(mobs(state)).toHaveLength(1);
    });

    test('has neither in the test after it', async ({ serverApi }) => {
        const state = await readState(serverApi);
        expect(state.waypoints).not.toHaveProperty(NEW);
        expect(mobs(state)).toEqual([]);
    });

    test('gets back what a test changed, deleted or ended', async ({ serverApi }) => {
        await serverApi('PUT', waypointAt(KEPT), waypoint('Kept'));
        await serverApi('PUT', waypointAt(GONE), waypoint('Gone'));
        await serverApi('PUT', `${COURSE}/destination`, { href: `/resources/waypoints/${KEPT}` });
        const { id: ended } = await serverApi('POST', `${API}/notifications`, alarm('isolation.ended', 'Ended'));
        const { id: seen } = await serverApi('POST', `${API}/notifications`, alarm('isolation.seen', 'Seen'));
        await serverApi('POST', `${API}/notifications/${seen}/acknowledge`, {});
        const before = await readState(serverApi);

        await serverApi('PUT', waypointAt(KEPT), waypoint('Changed'));
        await serverApi('DELETE', waypointAt(GONE));
        await serverApi('PUT', waypointAt(NEW), waypoint('New'));
        await serverApi('DELETE', COURSE);
        await serverApi('DELETE', `${API}/notifications/${ended}`);
        await serverApi('DELETE', `${API}/notifications/${seen}`);
        await serverApi('POST', `${API}/notifications`, alarm('isolation.new', 'New'));
        await putBack(serverApi, before);

        const withoutIds = (state) => ({ ...state, alarms: state.alarms.map((a) => a.alarm).sort((a, b) => a.path.localeCompare(b.path)) });
        expect(withoutIds(await readState(serverApi))).toEqual(withoutIds(before));
    });

    test('gets back the course it steered', async ({ serverApi }) => {
        await serverApi('PUT', `${API}/resources/routes/${KEPT}`, { name: 'Kept', feature: { type: 'Feature', properties: {},
            geometry: { type: 'LineString', coordinates: [[-7.6, 43.2], [-7.5, 43.2], [-7.4, 43.3]] } } });
        for (const [kind, steered] of [['activeRoute', { href: `/resources/routes/${KEPT}`, pointIndex: 1, reverse: false }],
            ['destination', { position: { latitude: 43.3, longitude: -7.6 } }]]) {
            await serverApi('PUT', `${COURSE}/${kind}`, steered);
            await serverApi('PUT', `${COURSE}/arrivalCircle`, { value: 50 });
            const before = await readState(serverApi);

            await serverApi('PUT', `${COURSE}/destination`, { position: { latitude: 43.4, longitude: -7.5 } });
            await serverApi('PUT', `${COURSE}/arrivalCircle`, { value: 60 });
            await putBack(serverApi, before);

            const { course } = await readState(serverApi);
            expect(course).toEqual({ route: null, destination: null, arrivalCircle: 50, [kind === 'activeRoute' ? 'route' : kind]: steered });
        }
    });

    test('loses the MOB, its waypoint and the course to it that a killed run left', async ({ serverApi }) => {
        await serverApi('POST', `${API}/notifications/mob`, { message: 'Left' });
        await serverApi('PUT', waypointAt(NEW), waypoint('MOB', { isMob: true, isActive: true }));
        await serverApi('PUT', waypointAt(KEPT), waypoint('Kept'));
        await serverApi('PUT', `${COURSE}/destination`, { href: `/resources/waypoints/${NEW}` });

        await clearMobs(serverApi);

        const state = await readState(serverApi);
        expect(mobs(state)).toEqual([]);
        expect(state.waypoints).not.toHaveProperty(NEW);
        expect(state.waypoints).toHaveProperty(KEPT);
        expect(state.course.destination).toBeNull();
    });
});
