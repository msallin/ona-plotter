// A three-waypoint route without a SignalK server, for the route specs
// (active-route-nav, route-popup, route-wp-next, route-following): the stubs that serve it
// saved or active, and how a spec finds it: by where the chart draws its
// points (window.__onaMap).

import { expect, popup, POPUP } from './fixtures.js';
import { centreOn, fulfillJson, screenPointOf, stubEmptyServer, waitForMapReady, blockBaseTiles } from './helpers.js';
import { drawnAround, withoutChrome } from './chartPixels.js';

/** The route, its waypoints about 5.6 km apart, running north. */
export const ROUTE = {
    id: 'abc-123',
    name: 'Test Passage',
    points: [
        { latitude: 48.0, longitude: 7.85 },
        { latitude: 48.05, longitude: 7.86 },
        { latitude: 48.1, longitude: 7.87 },
    ],
};

/** Where the boat was when the active route was started. */
export const LEG_START = { latitude: 47.98, longitude: 7.84 };

/** The popup of a saved or the active route. */
export const ROUTE_POPUP = popup(POPUP.route);

// --map-bearing, the colour of the active route's legs ahead, by day and in
// night mode, and how far off it a leg may be on a channel: it is drawn at
// 0.8 over the empty chart, and a dimmed one (0.3) is further off.
const LEG_COLOR = '#06b6d4';
export const LEG_COLOR_NIGHT = '#ff9a6b';
const LEG_TOLERANCE = 60;
// The pixels a leg must show round its middle, at full strength or dimmed.
const LEG_PIXELS = 5;
// WP 2, at which the whole route is clear of the HUD at zoom 11: its
// waypoints are 109 px apart.
const ZOOM = 11;

const RESOURCE = {
    name: ROUTE.name,
    feature: {
        type: 'Feature',
        geometry: { type: 'LineString', coordinates: ROUTE.points.map(p => [p.longitude, p.latitude]) },
        properties: { name: ROUTE.name },
    },
};

/**
 * Serves the route, active and heading for waypoint `next`, counted from 1
 * (its first by default), or only saved and enabled on the chart
 * (`active: false`). The own boat has no fix, so nothing pulls the view;
 * `values` (path/value pairs) are the first delta the stream sends. A
 * pointIndex PUT ("Make WP N next") moves the course as on a server, and a PUT
 * of a route or of the active route is taken; it tells of each over the stream.
 * The rest of the server is empty (`stubEmptyServer`), and chart tiles are
 * refused. A more specific `page.route` registered after this wins.
 * With `autoAdvance` the server has that setting; it moves on when told
 * (`moveOn`).
 * Returns the bodies of the pointIndex PUTs, in order, `courseChanges`, what
 * else was PUT to the course ({ path, body }), `routes`, the routes stored by
 * id, `send`, a further delta (path/value pairs) of the stream, and `moveOn`,
 * the server's own step to the next waypoint.
 */
export async function mockRoute(page, { active = true, next = 1, values = [], autoAdvance } = {}) {
    const pointIndexPuts = [];
    const courseChanges = [];
    const routes = { [ROUTE.id]: RESOURCE };
    let activeId = active ? ROUTE.id : null;
    let pointIndex = next - 1;
    let stream = null;
    const position = ([longitude, latitude]) => ({ latitude, longitude });
    const course = () => {
        const route = routes[activeId];
        const points = route?.feature.geometry.coordinates;
        return {
            activeRoute: route ? {
                href: `/resources/routes/${activeId}`,
                name: route.name,
                reverse: false,
                pointIndex,
                pointTotal: points.length,
            } : null,
            nextPoint: route ? { type: 'RoutePoint', position: position(points[pointIndex]) } : null,
            ...(autoAdvance && { autoAdvance }),
        };
    };
    const send = pairs => {
        try {
            stream?.send(JSON.stringify({
                context: 'vessels.self',
                updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values: pairs }],
            }));
        } catch { /* socket closed */ }
    };
    const sendCourse = () =>
        send(Object.entries(course()).map(([leaf, value]) => ({ path: `navigation.course.${leaf}`, value })));
    const moveOn = () => {
        pointIndex++;
        sendCourse();
    };
    await blockBaseTiles(page);
    await stubEmptyServer(page);
    await page.route(/\/signalk\/v2\/api\/resources\/routes$/, route => fulfillJson(route, 200, routes));
    await page.route(/\/signalk\/v[12]\/api\/resources\/routes\/[^/]+$/, route => {
        const id = new URL(route.request().url()).pathname.split('/').at(-1);
        if (route.request().method() === 'PUT') {
            routes[id] = route.request().postDataJSON();
            send([{ path: `resources.routes.${id}`, value: routes[id] }]);
        }
        return fulfillJson(route, routes[id] ? 200 : 404, routes[id] ?? {});
    });
    await page.route(/\/signalk\/v2\/api\/vessels\/self\/navigation\/course$/, route => fulfillJson(route, 200, {
        ...course(),
        previousPoint: activeId ? { type: 'VesselPosition', position: LEG_START } : null,
    }));
    await page.route(/\/navigation\/course\/(activeRoute|restart)$/, route => {
        const path = new URL(route.request().url()).pathname.split('/').at(-1);
        const body = route.request().postDataJSON();
        courseChanges.push({ path, body });
        if (path === 'activeRoute') {
            activeId = body.href.split('/').at(-1);
            pointIndex = body.pointIndex;
            sendCourse();
        }
        return fulfillJson(route, 200, {});
    });
    await page.route(/\/navigation\/course\/activeRoute\/pointIndex$/, route => {
        const body = route.request().postDataJSON();
        pointIndexPuts.push(body);
        pointIndex = body.value;
        sendCourse();
        return fulfillJson(route, 200, {});
    });
    if (!active) {
        await page.addInitScript(id => localStorage.setItem('ona.enabledRouteIds.v1', id), ROUTE.id);
    }
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        ws.onMessage(() => { /* ignore subscribe messages */ });
        stream = ws;
        // After the client's subscribe, as a server answers it.
        if (values.length > 0) setTimeout(() => send(values), 200);
    });
    return { pointIndexPuts, courseChanges, routes, send, moveOn };
}

/** Opens the chart on the route, north up. */
export async function openChart(page) {
    await page.goto('map');
    await waitForMapReady(page);
    await viewRoute(page);
}

/** Centres the whole route in the view, clear of the HUD. */
export function viewRoute(page, zoom = ZOOM) {
    return centreOn(page, ROUTE.points[1], zoom);
}

/** Page point of the route's stored waypoint `n`, from 1. */
export function waypointAt(page, n) {
    return screenPointOf(page, ROUTE.points[n - 1]);
}

/** Page point halfway along the leg from waypoint `n` to the next. */
async function legAt(page, n) {
    const [a, b] = [await waypointAt(page, n), await waypointAt(page, n + 1)];
    return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
}

/** Of the canvas's pixels round the middle of each leg, how many are drawn
 * (`drawn`) and how many are the active route's own `color` at full strength
 * (`colored`), with the page's chrome hidden. No leg may be passed yet. */
function legPixels(page, color = LEG_COLOR) {
    const legs = ROUTE.points.slice(1).map((b, i) => ({
        latitude: (ROUTE.points[i].latitude + b.latitude) / 2,
        longitude: (ROUTE.points[i].longitude + b.longitude) / 2,
        color,
        tolerance: LEG_TOLERANCE,
    }));
    return withoutChrome(page, () => drawnAround(page, page.locator('[data-ona-map] canvas'), null, legs, null, 6, 0));
}

/** Waits until every leg of the active route is drawn at full strength, in
 * the day's colour unless told another; with `legs` only its first ones. The
 * view must show them (`viewRoute`). */
export async function expectActiveRoute(page, color, legs) {
    await expect.poll(async () => Math.min(...(await legPixels(page, color)).slice(0, legs).map(s => s.colored)),
        { timeout: 15_000, message: 'the active route on the chart' }).toBeGreaterThanOrEqual(LEG_PIXELS);
}

/** Waits until no leg of an active route is drawn. */
export async function expectNoActiveRoute(page) {
    await expect.poll(async () => (await legPixels(page)).every(s => s.colored === 0),
        { message: 'no active route on the chart' }).toBe(true);
}

/** Waits until the active route is dimmed: still there, none of it at full
 * strength. */
export async function expectActiveRouteDimmed(page) {
    await expect.poll(async () => (await legPixels(page)).every(s => s.colored === 0 && s.drawn >= LEG_PIXELS),
        { message: 'the active route dimmed, not gone' }).toBe(true);
}

/** Opens the popup of the active route, once `expectActiveRoute` found it
 * drawn, by one tap on its first leg. */
export async function openActiveRoutePopup(page) {
    const { x, y } = await legAt(page, 1);
    await page.mouse.click(x, y);
    const shown = page.locator(ROUTE_POPUP);
    await expect(shown).toBeVisible();
    return shown;
}

/** Taps the saved route's first leg until its popup shows: it is drawn once
 * the list of routes is read, which nothing else on the page tells. */
export async function openSavedRoutePopup(page) {
    const shown = page.locator(ROUTE_POPUP);
    await expect.poll(async () => {
        if (await shown.isVisible()) return true;
        const { x, y } = await legAt(page, 1);
        await page.mouse.click(x, y);
        return shown.waitFor({ state: 'visible', timeout: 3_000 }).then(() => true, () => false);
    }, { timeout: 30_000, message: 'the route popup opened by a tap on its line' }).toBe(true);
    return shown;
}
