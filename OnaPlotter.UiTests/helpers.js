// Shared helpers for Playwright UI tests.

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
    // file:line that threw - the trace.zip artifact has it but
    // CI's --reporter=list output drops the trace path. critErrors
    // is the fallback that puts the stack inline in the test log.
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
        if (msg.type() !== 'error') return;
        const text = msg.text();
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
                // the generic banner text. Without this the only place
                // to find the exception is the trace.zip artifact,
                // which the --reporter=list output doesn't surface
                // and which isn't always uploaded by CI.
                const critTail = critErrors.length
                    ? '\n--- Blazor crit logs ---\n' + critErrors.join('\n---\n')
                    : '\n(no crit: console output captured - check trace.zip)';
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

/** Wait for the Blazor app's #app shell to populate, then settle briefly.
 * Not a Leaflet-ready signal: on the map page wait for
 * '#mapDiv.leaflet-container' before interacting with the chart itself.
 * Also dismisses the welcome card + touch-coachmark + any transient load
 * toasts so follow-up clicks aren't intercepted by overlays. The real
 * app persists the "welcome dismissed" flag in localStorage per device
 * so the card only shows once; Playwright gets a fresh browser per test
 * so without a dismiss step every test would hit the overlay. */
export async function waitForMapReady(page) {
    await page.waitForSelector('#app > *:not(:empty)', { timeout: 30_000 });
    // The Map page has a div#mapDiv once initMap() runs; other pages may not.
    await page.waitForTimeout(1500);
    await dismissInitialOverlays(page);
}

/** Dismiss any of the three click-blocking overlays that can appear on
 * a fresh session: welcome card, touch coachmark, load-failure toasts.
 * Silent if none of them are present - the map page on day-2 of a
 * device has none of these, and the test must work there too.
 *
 * The welcome card surfaces inside Map.razor.OnAfterRenderAsync after
 * a chain of async work (Settings.Initialize, JS module imports, REST
 * seeds). On slow CI it can appear AFTER the first dismiss pass. We
 * therefore poll for it for a few seconds rather than try-once. */
export async function dismissInitialOverlays(page) {
    // Welcome card: first-visit "Got it" button. A backdrop click would
    // ALSO dismiss but we pick the button to avoid accidentally clicking
    // through to a map marker behind it. Poll for up to 5 s so a late-
    // rendering card on a slow runner still gets dismissed; clicks
    // intercepted by the still-pending welcome dialog were the dominant
    // cause of CI e2e flake before this loop.
    const gotIt = page.locator('button.welcome-dismiss');
    const pollDeadline = Date.now() + 5_000;
    while (Date.now() < pollDeadline) {
        if (await gotIt.count() > 0 && await gotIt.first().isVisible()) {
            try {
                await gotIt.first().click({ force: true, timeout: 500 });
                await page.waitForTimeout(150);
                // Verify gone - card hides after click. If something
                // re-rendered it, loop continues.
                if (await gotIt.count() === 0) break;
                if (!(await gotIt.first().isVisible())) break;
            } catch { /* card disappeared mid-click */ break; }
        }
        // Also bail if the card doesn't appear in the first second of
        // polling - on day-2 devices and pre-seeded test contexts the
        // welcome dismissed flag is already set so the card never
        // surfaces. No need to wait the full 5 s in that case.
        if (Date.now() > pollDeadline - 4_000
            && await gotIt.count() === 0) break;
        await page.waitForTimeout(200);
    }

    // Touch coachmark: tap anywhere (its @onclick is on the whole div).
    // Same poll shape as the welcome card - coachmark is gated on the
    // welcome-dismissed flag so it can also appear late.
    const coachmark = page.locator('.touch-coachmark');
    const coachmarkDeadline = Date.now() + 2_000;
    while (Date.now() < coachmarkDeadline) {
        if (await coachmark.count() > 0 && await coachmark.first().isVisible()) {
            try {
                await coachmark.first().click({ force: true, timeout: 500 });
                await page.waitForTimeout(100);
                if (await coachmark.count() === 0) break;
                if (!(await coachmark.first().isVisible())) break;
            } catch { break; }
        }
        if (Date.now() > coachmarkDeadline - 1_500
            && await coachmark.count() === 0) break;
        await page.waitForTimeout(200);
    }

    // Dismiss transient toasts by tapping them. Load-failure toasts like
    // "Couldn't load regions" auto-clear eventually but block clicks in
    // the meantime. Clicking them closes. Skip silently if the stack is
    // empty.
    const toasts = page.locator('.toast-message');
    const toastCount = await toasts.count();
    for (let i = 0; i < toastCount; i++) {
        try { await toasts.nth(i).click({ force: true, timeout: 500 }); }
        catch { /* toast may have auto-dismissed between count and click */ }
    }
    await page.waitForTimeout(100);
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

// Weather API responses go to the SignalK origin, which is another
// origin than the app on the dev host: answer with CORS allowed.
function fulfillJson(route, status, body) {
    return route.fulfill({
        status,
        contentType: 'application/json',
        headers: { 'access-control-allow-origin': '*' },
        body: JSON.stringify(body),
    });
}

/**
 * Stubs the SignalK Weather API (/signalk/v2/api/weather) with one
 * provider. `warnings` is the warnings array to serve; null answers
 * the way open-meteo does (400, the provider throws). No SignalK server
 * is needed.
 */
export async function mockWeather(page, { provider = 'OpenMeteo', forecast = weatherForecast(), warnings = null } = {}) {
    await page.route(/\/signalk\/v2\/api\/weather\/.*/, route => {
        const path = new URL(route.request().url()).pathname;
        if (path.endsWith('/_providers')) {
            return fulfillJson(route, 200, { '@signalk/open-meteo-provider': { name: provider, isDefault: true } });
        }
        if (path.endsWith('/forecasts/point')) return fulfillJson(route, 200, forecast);
        if (path.endsWith('/warnings')) {
            return warnings === null
                ? fulfillJson(route, 400, { statusCode: 400, state: 'FAILED', message: 'open-meteo' })
                : fulfillJson(route, 200, warnings);
        }
        return fulfillJson(route, 404, { message: 'not stubbed' });
    });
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
 * moving the anchor). The own fix repeats every second, like a live
 * GPS: a source's first reading only counts once the next one confirms
 * it, and the Auto anchor radius ignores a fix that isn't live. The
 * last `navigation.position` sent is the one that repeats; a stream
 * without one repeats nothing. */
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
 * report. Every other resources / vessels request answers `{}`.
 * The delta repeats every second, like a live instrument: a source's
 * first reading only counts once the next one confirms it, and none goes
 * stale during a test. `extraValues` (path/value pairs) ride along in the
 * same delta; `omitPaths` leaves paths out. Register `mockWeather` and
 * any more specific `page.route` after this, so they win.
 */
export async function mockActiveRoute(page, { extraValues = [], omitPaths = [] } = {}) {
    const { id, name, coordinates } = ACTIVE_ROUTE;
    const href = `/resources/routes/${id}`;
    const next = { latitude: coordinates[1][1], longitude: coordinates[1][0] };
    const prev = { latitude: coordinates[0][1], longitude: coordinates[0][0] };
    const json = body => ({ status: 200, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
    await page.route(/\/signalk\/v\d+\/api\/(resources|vessels)\/.*/, route => route.fulfill(json({})));
    await page.route(/\/signalk\/v2\/api\/vessels\/self\/navigation\/course$/, route => route.fulfill(json({
        activeRoute: { href, name, pointIndex: 1, pointTotal: coordinates.length },
        nextPoint: { type: 'RoutePoint', position: next },
        previousPoint: { type: 'VesselPosition', position: prev },
    })));
    await page.route(new RegExp(`/signalk/v[12]/api/resources/routes/${id}\\b.*`), route => route.fulfill(json({
        name,
        feature: { type: 'Feature', geometry: { type: 'LineString', coordinates }, properties: { name } },
    })));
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
        const send = () => { try { ws.send(delta()); } catch { /* socket closed */ } };
        setTimeout(send, 200);
        const timer = setInterval(send, 1000);
        ws.onClose(() => clearInterval(timer));
    });
}
