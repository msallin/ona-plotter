// Shared helpers for Playwright UI tests.

import { expect, popup } from './fixtures.js';

/** True for errorRelayBoot.js's POST target, `<base>/log`. */
function isRelayUrl(url) {
    return new URL(url).pathname.endsWith('/log');
}

/**
 * Installs console-error and page-error listeners that append to an array.
 * Returns the array plus a function to assert it's empty.
 * Ignores the usual noise (favicon 404, WebSocket disconnects during nav).
 */
export function collectErrors(page) {
    const errors = [];
    // crit: lines from Blazor are explicitly retained here (they're
    // skipped from the throw-on-non-empty `errors` array via the
    // `crit:` filter below) but mirrored into critErrors so the
    // assertBlazorErrorNotVisible thrower can include the actual
    // exception text + stack in its message. Without this, every CI
    // failure surfaces as a generic "Blazor error UI is visible: An
    // unhandled error has occurred" with no path back to the C#
    // file:line that threw: CI records no trace. critErrors puts the
    // stack inline in the test log.
    const critErrors = [];
    page.on('pageerror', (e) => {
        // WebKit's wording of a CORS failure; the dev host serves the app
        // from another origin than the SignalK server it talks to.
        if (e.message.includes('due to access control checks')) return;
        errors.push(`pageerror: ${e.message}`);
    });
    // errorRelayBoot.js POSTs every client error to <base>/log. On a
    // SignalK server the plugin shim serves that route; the bare dev
    // host answers 405. Read the relayed message off the request (no
    // interception: routing slows WebKit badly on tile-heavy pages) and
    // fail the test with it, so a client error names itself.
    page.on('request', (req) => {
        if (req.method() !== 'POST' || !isRelayUrl(req.url())) return;
        let message = req.postData() ?? '';
        try { message = JSON.parse(message).message ?? message; } catch { /* keep raw body */ }
        // AlarmPublisher sends its [INFO] diagnostics through the relay
        // on purpose, so they reach the SignalK server log.
        if (String(message).startsWith('[INFO]')) return;
        errors.push(`relayed client error: ${String(message).slice(0, 2000)}`);
    });
    page.on('console', (msg) => {
        const text = msg.text();
        if (msg.type() !== 'error') return;
        if (text.includes('crit:')) {
            // Capture for the assertion thrower; don't fail the test
            // here because Blazor still renders the rest of the page.
            // Cap each entry so a 5 KB stack trace doesn't dominate
            // the failure log.
            critErrors.push(text.slice(0, 4000));
            return;
        }
        // Filter expected noise.
        if (text.includes('favicon')) return;
        if (text.includes('websocket') && text.includes('1006')) return;
        // The browser auto-logs every failed HTTP response as a generic
        // console error: "Failed to load resource: the server responded
        // with a status of XXX (YYY)". The C# side handles 4xx gracefully
        // (TrackApi returns null on non-2xx, SafeLoad surfaces a toast),
        // and the error-relay POST to the SignalK plugin's /log endpoint
        // 400s in dev / CI where the plugin isn't loaded - so these are
        // not crashes the smoke test should care about.
        //
        // Real-world cases we tolerate:
        //   - 404: webapp running at localhost:5282 without a SignalK
        //     server, or v1/applicationData paths the server hasn't
        //     written to yet.
        //   - 400: SignalK history API (/signalk/v2/api/history/values)
        //     when no history provider plugin is installed; or the
        //     error-relay /log endpoint in dev / CI standalone mode.
        //
        // 401/403 stay flagged (auth misconfig is a real issue) and
        // 5xx stays flagged (server crash is a real issue).
        if (text.includes('Failed to load resource')
            && (text.includes('400 (Bad Request)')
                || text.includes('404 (Not Found)'))) return;
        // Transport-level noise: CORS preflight failure, refused
        // connection, generic ERR_FAILED. These fire when running
        // against a dev / CI environment where the SignalK server
        // (and optional Mayara radar port) isn't reachable. Out of
        // scope for a UI fuzz that hunts JS / Blazor bugs.
        if (text.includes('blocked by CORS policy')) return;
        if (text.includes('due to access control checks')) return;
        if (text.includes('net::ERR_FAILED')) return;
        if (text.includes('net::ERR_CONNECTION_REFUSED')) return;
        if (text.includes('Failed to load resource: net::ERR')) return;
        // A failed fetch logs only the status; the location carries the URL.
        const url = msg.location()?.url;
        // The relay POST itself fails against the dev host; its payload
        // is already recorded by the request listener above.
        if (url && isRelayUrl(url) && text.includes('405')) return;
        errors.push(url ? `console.error: ${text} [${url}]` : `console.error: ${text}`);
    });
    // Blazor renders a fixed-id error UI for unhandled exceptions.
    // Watch for it becoming visible.
    return {
        errors,
        async assertBlazorErrorNotVisible() {
            const banner = page.locator('#blazor-error-ui');
            if (await banner.isVisible()) {
                const text = (await banner.textContent()) ?? '(empty)';
                // Include captured Blazor crit logs so the test failure
                // points at the actual C# exception + stack, not just
                // the generic banner text.
                const critTail = critErrors.length
                    ? '\n--- Blazor crit logs ---\n' + critErrors.join('\n---\n')
                    : '\n(no crit: console output captured - run it locally for a trace)';
                throw new Error(`Blazor error UI is visible: ${text.trim()}${critTail}`);
            }
        }
    };
}

/** Deterministic PRNG so fuzz runs are reproducible. Seed with FUZZ_SEED env. */
export function seededRandom(seed) {
    let s = seed >>> 0;
    return () => {
        s = (s * 1664525 + 1013904223) >>> 0;
        return s / 0x100000000;
    };
}

/** Upper bound on the app's boot, and on a map's readiness after it. */
const BOOT_TIMEOUT_MS = 30_000;

/** Wait for the routed page, then for its map when it has one (README
 * "DOM hooks"):
 * - Blazor rendered the layout: `#main-content` is MainLayout's, which
 *   index.html's boot shell lacks, and the routed page renders with it;
 * - a page with a shown map (Map, History) renders its map element with
 *   data-map-ready="0" in that same render and sets "1" once the engine
 *   drew its first frame (its input handlers, [data-ona-map], attached
 *   before) and the page restored its state onto it; a page without a
 *   map is ready once rendered.
 * Then dismisses whatever first-run overlay or toast is up, so follow-up
 * clicks aren't intercepted. The storage state every spec starts from
 * (global-setup.js) marks the first-run hints dismissed, so none appears
 * late; a spec with its own storage dismisses them itself. */
export async function waitForMapReady(page) {
    await page.waitForSelector('#main-content', { state: 'attached', timeout: BOOT_TIMEOUT_MS });
    if (await page.locator('[data-map-ready]').count() > 0) {
        await page.waitForSelector('[data-map-ready="1"]', { state: 'attached', timeout: BOOT_TIMEOUT_MS });
    }
    await dismissInitialOverlays(page);
}

/** Waits until MainLayout has imported and wired its modules: the banner's
 * height is the last of them to show on the page. */
export async function layoutWired(page) {
    await page.waitForFunction(() =>
        document.documentElement.style.getPropertyValue('--alarm-banner-h') !== '');
}

/** `quiet()` waits until no request has been under way for 500 ms.
 * Playwright's 'networkidle' tells the first such pause of a page load,
 * which may be the one in which the app starts up. */
export function watchNetwork(page) {
    const open = new Set();
    let changed = Date.now();
    page.on('request', r => { open.add(r); changed = Date.now(); });
    const done = r => { open.delete(r); changed = Date.now(); };
    page.on('requestfinished', done);
    page.on('requestfailed', done);
    return {
        quiet: () => expect.poll(() => open.size === 0 && Date.now() - changed >= 500,
            { message: 'the network goes quiet', timeout: 30_000 }).toBe(true),
    };
}

/** Dismiss the click-blocking overlays that are up now: the welcome
 * card, the touch coachmark and load-failure toasts. Silent if none is.
 * Each dismissal waits for its overlay to go, never for a set time. */
export async function dismissInitialOverlays(page) {
    // The card's "Got it" rather than its backdrop, which could click
    // through to a map marker; then the coachmark (its @onclick is on
    // the whole div).
    for (const selector of ['button.welcome-dismiss', '.touch-coachmark']) {
        const overlay = page.locator(selector).first();
        if (!(await overlay.isVisible())) continue;
        await overlay.click({ force: true });
        await overlay.waitFor({ state: 'hidden' });
    }

    // Transient toasts ("Couldn't load regions") auto-clear eventually
    // but block clicks in the meantime; a tap on the message closes one
    // (not its action button, which would run the action). A later click
    // that a closing toast still covers is retried by Playwright's
    // actionability check, so nothing waits here.
    const toasts = page.locator('.toast-message');
    for (let i = await toasts.count() - 1; i >= 0; i--) {
        try { await toasts.nth(i).click({ force: true, timeout: 500 }); }
        catch { /* toast may have auto-dismissed between count and click */ }
    }
}

/** The Signal K server the app under test reads. */
export const SK_URL = process.env.SK_URL ?? 'http://localhost:3000';

/** Reads from the server. It closes a connection that was idle for 5 s, and
 * one reused at that moment is reset: that read is sent again. */
export const serverGet = (request, url) => request.get(url, { maxRetries: 2 });

/** The server's own vessel (`self`), AIS targets and AtoNs with a position,
 * each `{ id, name, latitude, longitude }` (name: null without one). */
export async function scene(request) {
    const get = async (path) => {
        const res = await serverGet(request, `${SK_URL}/signalk/v1/api/${path}`);
        return res.ok() ? res.json() : null;
    };
    const placed = (all) => Object.entries(all ?? {}).flatMap(([id, v]) => {
        const p = v?.navigation?.position?.value;
        // The full model gives a name bare; a server may wrap it as a value.
        const name = v?.name?.value ?? v?.name ?? null;
        return p && Number.isFinite(p.latitude) && Number.isFinite(p.longitude) ? [{ id, name, ...p }] : [];
    });
    const [vessels, self, atons] = [placed(await get('vessels')), await get('self'), placed(await get('atons'))];
    const own = String(self).replace(/^vessels\./, '');
    return {
        self: vessels.find(v => v.id === own) ?? null,
        targets: vessels.filter(v => v.id !== own),
        atons,
    };
}

/** Page point where the chart draws `position` ({ latitude, longitude }). */
export function screenPointOf(page, { latitude, longitude }) {
    return page.evaluate(([la, lo]) => window.__onaMap.screenPointOf(la, lo), [latitude, longitude]);
}

/** Whether a click at (x, y) reaches the chart (no HUD over it). */
export function onCanvas(page, x, y) {
    return page.evaluate(([px, py]) =>
        document.elementFromPoint(px, py)?.matches?.('[data-ona-map] canvas') ?? false, [x, y]);
}

/**
 * The camera of the latest drawn frame ({ latitude, longitude, zoom,
 * bearing }): a spec projects from this, read next to its screenshot, not
 * from where it put the camera. The readers here take it as north up.
 */
export async function drawnCamera(page) {
    return page.evaluate(() => {
        const out = new Float64Array(4);
        window.__onaMap.cameraInto(out);
        return { latitude: out[0], longitude: out[1], zoom: out[2], bearing: out[3] };
    });
}

/** Puts the camera on `p` at `zoom`, north up, in one settled move. */
export async function setCamera(page, p, zoom) {
    await page.evaluate(([lat, lon, z]) => {
        window.__onaMap.setCamera(lat, lon, z, 0);
        window.__onaMap.endCamera();
    }, [p.latitude, p.longitude, zoom]);
}

/**
 * setCamera, then waits for a frame drawn there: a screenshot of the frame
 * before would show the last view, which the drawn camera no longer
 * describes. Follow must be off (startAt).
 */
export async function centreOn(page, p, zoom) {
    await setCamera(page, p, zoom);
    // Two pixels: the drawn camera lands on device pixels.
    const twoPx = 2 * 360 / (256 * 2 ** zoom);
    await expect.poll(async () => {
        const cam = await drawnCamera(page);
        return Math.abs(cam.latitude - p.latitude) < twoPx && Math.abs(cam.longitude - p.longitude) < twoPx
            && cam.zoom === zoom && cam.bearing === 0;
    }, { message: `a north-up frame drawn on ${p.latitude}, ${p.longitude}` }).toBe(true);
}

/** Takes the chart off the boat, so its next fix does not pull the view back. */
export async function stopFollowing(page) {
    await page.locator('.map-controls .ctrl-btn', { hasText: 'Follow' }).first().click();
    await expect(page.locator('.map-controls .ctrl-btn', { hasText: 'Free' }).first()).toBeVisible();
}

/** Taps the chart where it draws the position `pick()` gives
 * (null: not there yet; asked again each time, as a vessel moves at 1 Hz)
 * until the popup of `kind` shows, centring on it first when `zoom` is
 * given. A second tap on the feature would close its popup, so each tap gets
 * the time to show it, and one that took longer is seen before the next. */
export async function tapUntilOpen(page, kind, pick, { zoom = null, timeout = 30_000 } = {}) {
    const shown = page.locator(`${popup(kind)}[data-ona-placed]`);
    await expect.poll(async () => {
        if (await shown.isVisible()) return true;
        const position = await pick();
        if (!position) return false;
        if (zoom !== null) await centreOn(page, position, zoom);
        const at = await screenPointOf(page, position);
        if (!await onCanvas(page, at.x, at.y)) return false;
        await page.mouse.click(at.x, at.y);
        return shown.waitFor({ state: 'visible', timeout: 3_000 }).then(() => true, () => false);
    }, { timeout, message: `the ${kind} popup opened by a tap on its feature` }).toBe(true);
}

/** Hourly point-forecast records from the current hour on, shaped like
 * those of the open-meteo provider plugin (SI units, water.* included). */
export function weatherForecast(hours = 36) {
    const start = new Date();
    start.setUTCMinutes(0, 0, 0);
    return Array.from({ length: hours }, (_, h) => ({
        date: new Date(start.getTime() + h * 3600_000).toISOString(),
        type: 'point',
        description: 'Overcast',
        outside: { temperature: 287.15, pressure: 101300 - h * 60, cloudCover: 0.8 },
        water: { waveSignificantHeight: 1.2, wavePeriod: 7, waveDirection: 4.0 },
        // A gale-band gust at +3 h and +4 h: one of them is a 3-hourly
        // row whichever record the card starts from. The direction veers
        // 45 deg an hour, so hourly and 3-hourly rows alike show every
        // compass point (N, NE, ... NW) for the arrows, and from +2 h the
        // speed cycles through 14, 17, 3 and 6 kn, so one- and two-digit
        // speeds sit beside them.
        wind: {
            speedTrue: h < 2 ? 7.2 : [1.5, 3.1, 7.2, 9.0][h % 4],
            directionTrue: ((h * 45) % 360) * Math.PI / 180,
            gust: 10.3 + (h === 3 || h === 4 ? 8 : 0),
        },
    }));
}

/** Headers of a stubbed answer for the SignalK origin or a tile server,
 * which is another origin than the app on the dev host: CORS allowed. */
export const CORS_HEADERS = Object.freeze({ 'access-control-allow-origin': '*' });

/** Refuses the tiles of the built-in charts (OSM, OpenSeaMap), so the empty
 * chart is one colour. Call before page.goto. */
export function blockBaseTiles(page) {
    return page.route(/tile\.openstreetmap\.org\/|tiles\.openseamap\.org\//, route => route.abort());
}

/** Answers `route` with `body` as JSON. */
export function fulfillJson(route, status, body) {
    return route.fulfill({
        status,
        contentType: 'application/json',
        headers: CORS_HEADERS,
        body: JSON.stringify(body),
    });
}

/**
 * Answers the Signal K REST API (not the login) as a server that holds
 * nothing does: what other specs leave on the real one, such as a MOB alarm,
 * would show in this page. A `page.route` registered after this wins.
 */
export function stubEmptyServer(page) {
    return page.route(/\/signalk\/v\d+\/api\//, route => {
        const { pathname } = new URL(route.request().url());
        // Its answer is the own vessel's context, not an object.
        if (pathname.endsWith('/api/self')) return fulfillJson(route, 404, {});
        const isRaise = pathname.endsWith('/api/notifications') && route.request().method() === 'POST';
        return fulfillJson(route, 200, isRaise ? { id: 'n1' } : {});
    });
}

/** Waits two animation frames: enough for what a ResizeObserver changed to be drawn. */
export function twoFrames(page) {
    return page.evaluate(async () => {
        for (let i = 0; i < 2; i++) await new Promise(requestAnimationFrame);
    });
}

/** Makes the chart open on `p` at `zoom`, as saved by the last visit. Call before page.goto. */
export function seedMapView(page, p, zoom) {
    return page.addInitScript((view) => localStorage.setItem('ona.mapView.v1', view),
        `${p.latitude}|${p.longitude}|${zoom}`);
}

/**
 * Stubs the SignalK Weather API (/signalk/v2/api/weather) with one
 * provider. `warnings` is the warnings array to serve; null answers
 * the way open-meteo does (400, the provider throws). No SignalK server
 * is needed. Call before page.goto.
 */
export async function mockWeather(page, { provider = 'OpenMeteo', forecast = weatherForecast(), warnings = null } = {}) {
    // Noted in the page, for expectWeather: the route handler here learns of
    // a request some time after the page sent it.
    await page.addInitScript(() => {
        const send = window.fetch;
        window.fetch = (input, init) => {
            if (String(input?.url ?? input).includes('/weather/forecasts/point')) window.__forecastAsked = true;
            return send.call(window, input, init);
        };
    });
    await page.route(/\/signalk\/v2\/api\/weather\/.*/, route => {
        const path = new URL(route.request().url()).pathname;
        if (path.endsWith('/_providers')) {
            return fulfillJson(route, 200, { '@signalk/open-meteo-provider': { name: provider, isDefault: true } });
        }
        if (path.endsWith('/forecasts/point')) {
            return fulfillJson(route, 200, forecast);
        }
        if (path.endsWith('/warnings')) {
            return warnings === null
                ? fulfillJson(route, 400, { statusCode: 400, state: 'FAILED', message: 'open-meteo' })
                : fulfillJson(route, 200, warnings);
        }
        return fulfillJson(route, 404, { message: 'not stubbed' });
    });
}

/**
 * Waits for the weather card to show `text`, without waiting out the app's
 * 10 s between two looks at the Weather API: puts the page's clock ahead by
 * that much, once. Only when the card is there, so the app has the provider
 * list, and has not asked for a forecast (it had no position yet): the jump
 * runs out the time limit of a request still on its way, and the app asks
 * again a minute later. Live readings go stale with the jump, until the
 * stream's next ones. Needs mockWeather and `page.clock.install()` before
 * page.goto, and the boat's position on the stream.
 */
export async function expectWeather(page, text) {
    const summary = page.locator('.hud-wx-summary');
    await expect(summary).toBeVisible({ timeout: 25_000 });
    // With a position, the look that brought the card asks for the forecast too.
    await twoFrames(page);
    if (!await page.evaluate(() => window.__forecastAsked === true)) await page.clock.fastForward(10_000);
    await expect(summary).toContainText(text, { timeout: 25_000 });
}

/** Stubs a server with the Weather API but no provider plugin
 * (`_providers` answers `{}`). Any other weather request fails the test. */
export async function mockWeatherAbsent(page) {
    const unexpected = [];
    await page.route(/\/signalk\/v2\/api\/weather\/.*/, route => {
        const path = new URL(route.request().url()).pathname;
        if (path.endsWith('/_providers')) return fulfillJson(route, 200, {});
        unexpected.push(path);
        return fulfillJson(route, 400, { statusCode: 400, state: 'FAILED', message: 'No providers registered!' });
    });
    return unexpected;
}

/** Opens the chart with a silent SignalK stream and empty resources, but for
 * `charts` ({ id: chart }). */
export async function openChartWithoutServer(page, charts = {}) {
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => { ws.onMessage(() => { /* ignore subscribe messages */ }); });
    await stubEmptyServer(page);
    await page.route(/\/signalk\/v[12]\/api\/resources\/charts$/, route => fulfillJson(route, 200, charts));
    await page.goto('map');
    await waitForMapReady(page);
}

/** Replaces the SignalK stream with one that sends a single self delta
 * carrying `values` (path/value pairs), so the app has a position
 * without a SignalK server. */
export async function stubSelfDelta(page, values) {
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        ws.onMessage(() => { /* ignore subscribe messages */ });
        setTimeout(() => ws.send(JSON.stringify({
            context: 'vessels.self',
            updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values }],
        })), 100);
    });
}

/** Replaces the SignalK stream with one a test can drive: `initial`
 * (path/value pairs) goes out once the app connects, and the returned
 * `send(values)` pushes later self deltas (another plotter dropping or
 * arming the anchor). The own fix repeats every second, as a live
 * instrument streams: a source's first reading only counts once the next
 * one confirms it (NavigationData), and the anchor's Auto radius goes
 * without an unconfirmed or stale fix, which leaves Set disabled. The last
 * `navigation.position` sent is the one that repeats; a stream without one
 * repeats nothing. */
export async function controllableStream(page, initial) {
    let socket = null;
    let fix = null;
    const pending = [];
    const frame = values => {
        const own = values.findLast(v => v.path === 'navigation.position');
        if (own) fix = own;
        return JSON.stringify({
            context: 'vessels.self',
            updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values }],
        });
    };
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        socket = ws;
        ws.onMessage(() => { /* ignore subscribe messages */ });
        const start = setTimeout(() => {
            ws.send(frame(initial));
            for (const v of pending.splice(0)) ws.send(frame(v));
        }, 100);
        const repeat = setInterval(() => { if (fix) ws.send(frame([fix])); }, 1000);
        ws.onClose(() => {
            clearTimeout(start);
            clearInterval(repeat);
            if (socket === ws) socket = null;
        });
    });
    return values => (socket ? socket.send(frame(values)) : pending.push(values));
}

/** Lets `window.__setHidden` say whether the page is hidden. */
export function emulateVisibility(page) {
    return page.addInitScript(() => {
        let hidden = false;
        Object.defineProperty(document, 'hidden', { get: () => hidden });
        Object.defineProperty(document, 'visibilityState', { get: () => (hidden ? 'hidden' : 'visible') });
        window.__setHidden = (value) => {
            hidden = value;
            document.dispatchEvent(new Event('visibilitychange'));
        };
    });
}

/** The active route `mockActiveRoute` serves: five waypoints off Ferrol,
 * heading for the second (pointIndex 1). */
export const ACTIVE_ROUTE = {
    id: 'abc-123',
    name: 'Test Passage',
    coordinates: [[-7.6, 43.2], [-7.55, 43.25], [-7.5, 43.3], [-7.4, 43.35], [-7.3, 43.4]],
};

/**
 * Serves an active route without a SignalK server: the v2 course seed,
 * the route resource, and a self stream carrying own-ship data plus the
 * course provider's calcValues (DTW 8.95 nm, BRG 101°, XTE 296 m to
 * starboard, VMG 6.0 kn, route ETA a day ahead), the shape of a phone
 * report. The rest of the server is empty (`stubEmptyServer`).
 * The delta repeats every second, like a live instrument: a source's
 * first reading only counts once the next one confirms it, and none goes
 * stale during a test. `extraValues` (path/value pairs) ride along in the
 * same delta; `omitPaths` leaves paths out. Register `mockWeather` and
 * any more specific `page.route` after this, so they win.
 */
export async function mockActiveRoute(page, { extraValues = [], omitPaths = [] } = {}) {
    const { id, name, coordinates } = ACTIVE_ROUTE;
    const waiting = [];
    const href = `/resources/routes/${id}`;
    const next = { latitude: coordinates[1][1], longitude: coordinates[1][0] };
    const prev = { latitude: coordinates[0][1], longitude: coordinates[0][0] };
    await stubEmptyServer(page);
    await page.route(/\/signalk\/v2\/api\/vessels\/self\/navigation\/course$/, route => fulfillJson(route, 200, {
        activeRoute: { href, name, pointIndex: 1, pointTotal: coordinates.length },
        nextPoint: { type: 'RoutePoint', position: next },
        previousPoint: { type: 'VesselPosition', position: prev },
    }));
    await page.route(new RegExp(`/signalk/v[12]/api/resources/routes/${id}\\b.*`), route => fulfillJson(route, 200, {
        name,
        feature: { type: 'Feature', geometry: { type: 'LineString', coordinates }, properties: { name } },
    }));
    const delta = () => JSON.stringify({
        context: 'vessels.self',
        updates: [{ $source: 'mock', timestamp: new Date().toISOString(), values: [
            { path: 'navigation.position', value: prev },
            { path: 'navigation.speedOverGround', value: 3.4 },
            { path: 'navigation.courseOverGroundTrue', value: 1.763 },
            { path: 'navigation.headingTrue', value: 1.344 },
            { path: 'environment.depth.belowTransducer', value: 6.1 },
            { path: 'environment.wind.angleApparent', value: 0.61 },
            { path: 'environment.wind.speedApparent', value: 7.0 },
            { path: 'environment.wind.angleTrueWater', value: 0.96 },
            { path: 'environment.wind.speedTrue', value: 6.0 },
            { path: 'navigation.course.calcValues.distance', value: 16575 },
            { path: 'navigation.course.calcValues.bearingTrue', value: 1.763 },
            { path: 'navigation.course.calcValues.velocityMadeGood', value: 3.1 },
            { path: 'navigation.course.calcValues.timeToGo', value: 5345 },
            { path: 'navigation.course.calcValues.crossTrackError', value: 296 },
            { path: 'navigation.course.calcValues.route.distance', value: 28500 },
            // 26 h: the route ETA is always on another day, so it shows in
            // its longest form ("ETA 22.12 01:14"), whatever the clock.
            { path: 'navigation.course.calcValues.route.timeToGo', value: 93600 },
            { path: 'navigation.course.nextPoint.position', value: next },
            { path: 'navigation.course.previousPoint.position', value: prev },
            { path: 'navigation.course.activeRoute.href', value: href },
            { path: 'navigation.course.activeRoute.name', value: name },
            { path: 'navigation.course.arrivalCircle', value: 100 },
            { path: 'navigation.course.activeRoute.pointIndex', value: 1 },
            { path: 'navigation.course.activeRoute.pointTotal', value: coordinates.length },
            ...extraValues,
        ].filter(v => !omitPaths.includes(v.path)) }],
    });
    await page.routeWebSocket(/.*\/signalk\/v1\/stream.*/, ws => {
        ws.onMessage(() => { /* ignore subscribe messages */ });
        const send = () => {
            try { ws.send(delta()); } catch { return; /* socket closed */ }
            for (const sent of waiting.splice(0)) sent();
        };
        setTimeout(send, 200);
        const timer = setInterval(send, 1000);
        ws.onClose(() => clearInterval(timer));
    });
    return { nextDelta: () => new Promise(resolve => { waiting.push(resolve); }) };
}

/**
 * Watches the MOBs `page` raises on the server (smoke clicks every button of
 * the control bar). Returns the clear that takes them off it again, the
 * notifications and their waypoints: an active MOB draws its line over the
 * charts of the specs that follow. It throws for those it could not take
 * off, and warns of one it cannot name.
 */
export function watchRaisedMobs(page) {
    const writes = [];
    const blocked = new WeakSet();
    const record = (request) => {
        const stored = mobWrite(request, blocked);
        if (stored) writes.push({ request, stored });
    };
    page.on('request', record);
    return async () => {
        // The page answers the removal of its MOB by storing the waypoint
        // as inactive, which would bring it back, and a click at the end of
        // the test may still have a raise to send. Requests on their way are
        // not stopped; awaiting `stored` lets them finish.
        if (!page.isClosed()) {
            await page.route(/\/signalk\/v2\/api\//, (route) => {
                if (route.request().method() === 'GET') return route.fallback();
                blocked.add(route.request());
                return route.abort();
            });
        }
        page.off('request', record);
        const headersOf = new Map();
        for (const { request, stored } of writes) {
            const url = await stored;
            const { authorization } = request.headers();
            if (url) headersOf.set(url, authorization ? { authorization } : {});
        }
        const errors = [];
        for (const [url, headers] of headersOf) {
            await removeFromServer(page.context().request, url, headers).catch((e) => errors.push(e.message));
        }
        if (errors.length > 0) throw new Error(`MOB clean-up: ${errors.join('; ')}`);
    };
}

/**
 * For a request that raises a MOB or stores its waypoint, a promise, never
 * rejected, of the URL to take off the server once the request is done (null
 * for nothing); null for any other request. Those in `blocked` never left
 * the browser.
 */
function mobWrite(request, blocked) {
    const method = request.method();
    if (method !== 'POST' && method !== 'PUT') return null;
    const url = new URL(request.url());
    if (method === 'POST') return raisesMob(request, url) ? raisedMob(request, url, blocked) : null;
    if (!url.pathname.includes('/signalk/v2/api/resources/waypoints/')) return null;
    const { mobAlarmId, isActive } = request.postDataJSON()?.feature?.properties ?? {};
    if (!mobAlarmId) return null;
    // An inactive one is only waited for: it must not land after the
    // removal. A lost reply counts as stored: the server may have it.
    const stored = () => isActive && !blocked.has(request) ? url.href : null;
    return request.response().then(stored, stored);
}

/** Whether a POST raises a MOB: at a path of its own, or through the MOB
 *  endpoint on a server that refuses that. */
function raisesMob(request, url) {
    const [, tail] = url.pathname.split('/signalk/v2/api/notifications');
    return tail === '/mob' || (tail === '' && String(request.postDataJSON()?.path).startsWith('mob.'));
}

/** The URL of the notification `request` raised; null when the server
 *  refused it, or, with a warning, when no reply names it. */
async function raisedMob(request, url, blocked) {
    let why = 'got no reply';
    try {
        const response = await request.response();
        if (response) {
            if (!response.ok()) return null;
            // Read at once: the body goes with the document.
            const id = (await response.json())?.id;
            if (id) return new URL(`/signalk/v2/api/notifications/${id}`, url).href;
            why = 'got a reply without an id';
        }
    } catch (e) {
        why = `got no readable reply (${e.message})`;
    }
    if (blocked.has(request)) return null;
    console.warn(`MOB clean-up: a raise ${why}; a MOB may be left on ${url.origin}`);
    return null;
}

/** Deletes `url`; one the server no longer has is fine. */
async function removeFromServer(server, url, headers) {
    const reply = await server.delete(url, { headers });
    if (reply.ok() || (await server.get(url, { headers })).status() === 404) return;
    throw new Error(`${url} is still on the server, DELETE answered ${reply.status()}`);
}
