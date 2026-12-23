// A three-waypoint route without a SignalK server, for the route specs
// (active-route-nav, route-popup, route-wp-next): the stubs that serve it
// saved or active, and how a spec finds it on either engine: by where the
// engine draws its points (window.__onaMap), never by its own elements.

import { expect, feature, popup, EXPECTED_ENGINE, FEATURE, POPUP } from './fixtures.js';
import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';
import { centreOn, fulfillJson, screenPointOf, waitForMapReady } from './helpers.js';
import { CANVAS_ONLY, drawnAround } from './glPixels.js';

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

/** The popup of a saved or the active route. */
export const ROUTE_POPUP = popup(POPUP.route);

// --map-bearing, the colour of the active route's legs ahead, and how far
// off it a leg may be on a channel: it is drawn at 0.8 over the empty
// chart, and a dimmed one (0.3) is further off.
const LEG_COLOR = '#06b6d4';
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
 * Serves the route, active and heading for waypoint `next` as the helm
 * counts them (its first by default), or only saved and enabled on the
 * chart (`active: false`). `reverse` follows it from its end: the server
 * then counts the waypoints from there. The own boat has no fix, so nothing
 * pulls the view; `values` (path/value pairs) are the first delta the stream
 * sends. A pointIndex PUT ("Make WP N next") moves the course as on a
 * server, which tells of it over the stream. Every other resources / vessels
 * request answers `{}`, and chart tiles are refused. A more specific
 * `page.route` registered after this wins.
 * Returns the bodies of the pointIndex PUTs, in order; `follow`, by which
 * another plotter changes the course: `next` as above, `reverse` as given;
 * and `send`, a further delta (path/value pairs) of the stream.
 */
export async function mockRoute(page, { active = true, next = 1, reverse = false, values = [] } = {}) {
    const pointIndexPuts = [];
    const travelled = () => reverse ? ROUTE.points.toReversed() : ROUTE.points;
    let pointIndex = next - 1;
    let stream = null;
    const course = () => ({
        activeRoute: {
            href: `/resources/routes/${ROUTE.id}`,
            name: ROUTE.name,
            reverse,
            pointIndex,
            pointTotal: ROUTE.points.length,
        },
        nextPoint: { type: 'RoutePoint', position: travelled()[pointIndex] },
    });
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
    await page.route(/tile\.openstreetmap\.org\/|tiles\.openseamap\.org\//, route => route.abort());
    await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, route => fulfillJson(route, 200, {}));
    await page.route(/\/signalk\/v2\/api\/resources\/routes$/, route => fulfillJson(route, 200, { [ROUTE.id]: RESOURCE }));
    await page.route(new RegExp(`/signalk/v[12]/api/resources/routes/${ROUTE.id}\\b.*`), route => fulfillJson(route, 200, RESOURCE));
    if (active) {
        await page.route(/\/signalk\/v2\/api\/vessels\/self\/navigation\/course$/, route => fulfillJson(route, 200, {
            ...course(),
            previousPoint: { type: 'VesselPosition', position: { latitude: 47.98, longitude: 7.84 } },
        }));
        await page.route(/\/navigation\/course\/activeRoute\/pointIndex$/, route => {
            const body = route.request().postDataJSON();
            pointIndexPuts.push(body);
            pointIndex = body.value;
            sendCourse();
            return fulfillJson(route, 200, {});
        });
    } else {
        await page.addInitScript(id => localStorage.setItem('ona.enabledRouteIds.v1', id), ROUTE.id);
    }
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        ws.onMessage(() => { /* ignore subscribe messages */ });
        stream = ws;
        // After the client's subscribe, as a server answers it.
        if (values.length > 0) setTimeout(() => send(values), 200);
    });
    const follow = change => {
        reverse = change.reverse ?? reverse;
        pointIndex = change.next - 1;
        sendCourse();
    };
    return { pointIndexPuts, follow, send };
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
export async function legAt(page, n) {
    const [a, b] = [await waypointAt(page, n), await waypointAt(page, n + 1)];
    return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 };
}

/** Of the canvas's pixels round the middle of each leg, how many are drawn
 * (`drawn`) and how many are the active route's own colour at full strength
 * (`colored`), with the page's chrome hidden. No leg may be passed yet. */
async function legPixels(page) {
    const legs = ROUTE.points.slice(1).map((b, i) => ({
        latitude: (ROUTE.points[i].latitude + b.latitude) / 2,
        longitude: (ROUTE.points[i].longitude + b.longitude) / 2,
        color: LEG_COLOR,
        tolerance: LEG_TOLERANCE,
    }));
    const hidden = await page.addStyleTag({ content: CANVAS_ONLY });
    try {
        return await drawnAround(page, page.locator('#mapDiv canvas.ona-gl-canvas'), null, legs, null, 6, 0);
    } finally {
        await hidden.evaluate(el => el.remove());
    }
}

/** Waits until every leg of the active route is drawn at full strength.
 * Leaflet: its own elements; Engine A: the pixels where they are, once the
 * view shows them (`viewRoute`). */
export async function expectActiveRoute(page) {
    if (EXPECTED_ENGINE === ENGINE.gl) {
        await expect.poll(async () => Math.min(...(await legPixels(page)).map(s => s.colored)),
            { timeout: 15_000, message: 'the active route on the chart' }).toBeGreaterThanOrEqual(LEG_PIXELS);
    } else {
        // One line for the legs ahead: none is passed.
        await expect(page.locator(feature(FEATURE.activeRouteLeg))).not.toHaveCount(0, { timeout: 15_000 });
    }
}

/** Waits until no leg of an active route is drawn. */
export async function expectNoActiveRoute(page) {
    if (EXPECTED_ENGINE === ENGINE.gl) {
        await expect.poll(async () => (await legPixels(page)).every(s => s.colored === 0),
            { message: 'no active route on the chart' }).toBe(true);
    } else {
        await expect(page.locator(feature(FEATURE.activeRouteLeg))).toHaveCount(0);
    }
}

/** Waits until the active route is dimmed on Engine A's canvas: still
 * there, none of it at full strength. */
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
