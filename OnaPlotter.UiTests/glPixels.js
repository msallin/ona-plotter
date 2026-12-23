// Reading Engine A's canvas in a spec: the GL chart has no DOM per feature,
// so a spec takes a screenshot of the canvas and looks at the pixels where
// the server says a feature is. Shared by the *-gl.spec.js specs: the pixel
// reader, the camera, what the fake scene can cover, and the server state a
// spec keeps off its page.

import zlib from 'node:zlib';
import { expect } from './fixtures.js';
import { CORS_HEADERS, seedMapView, serverGet } from './helpers.js';

/** Style: only the GL canvas shows, for the chrome over it would read as drawn. */
export const CANVAS_ONLY = 'body * { visibility: hidden !important; } canvas.ona-gl-canvas { visibility: visible !important; }';

/** Style: only the chart page's map shows, on any engine. */
export const MAP_ONLY = 'body * { visibility: hidden !important; } #mapDiv, #mapDiv * { visibility: visible !important; }';

/**
 * Style: no alarm banners. They stay on top of everything by design, so a
 * MOB another spec raised or a close AIS target covers the controls a spec
 * presses.
 */
export const NO_ALARM_BANNERS = '.alarm-banner-stack { display: none !important; }';

/**
 * Puts the pixel reader on the page as `window.__onaSpecPixels`, for the
 * functions a spec evaluates there (they cannot import this module):
 *   decode(b64, filter)  a PNG's { d (RGBA bytes), width, height }, drawn
 *                        through a CSS `filter` when one is given;
 *   background(d)        the most common colour, [r, g, b]: the empty chart;
 *   over(hex, ground, alpha)  '#rrggbb' drawn at `alpha` over [r, g, b];
 *   world(lat, lon)      toWorld below.
 * Call after the page has loaded and before each evaluate that uses it: a
 * navigation takes it away.
 */
export async function installPixelReader(page) {
    await page.evaluate(() => {
        window.__onaSpecPixels ??= {
            async decode(b64, filter = 'none') {
                const img = new Image();
                await new Promise((done, fail) => {
                    img.onload = done;
                    img.onerror = () => fail(new Error('the screenshot did not decode'));
                    img.src = `data:image/png;base64,${b64}`;
                });
                const cv = document.createElement('canvas');
                cv.width = img.width;
                cv.height = img.height;
                const g = cv.getContext('2d');
                g.filter = filter;
                g.drawImage(img, 0, 0);
                return { d: g.getImageData(0, 0, img.width, img.height).data, width: img.width, height: img.height };
            },
            background(d) {
                const counts = new Map();
                for (let i = 0; i < d.length; i += 16) {
                    const key = (d[i] << 16) | (d[i + 1] << 8) | d[i + 2];
                    counts.set(key, (counts.get(key) ?? 0) + 1);
                }
                let colour = 0, most = -1;
                for (const [k, n] of counts) if (n > most) { most = n; colour = k; }
                return [colour >> 16, (colour >> 8) & 255, colour & 255];
            },
            over(hex, ground, alpha) {
                return ground.map((v, c) => Math.round(parseInt(hex.slice(1 + 2 * c, 3 + 2 * c), 16) * alpha + v * (1 - alpha)));
            },
            world(lat, lon) {
                const s = Math.sin(lat * Math.PI / 180);
                return [(lon + 180) / 360, 0.5 - Math.log((1 + s) / (1 - s)) / (4 * Math.PI)];
            },
        };
    });
}

/**
 * For each point, how many of the canvas pixels within `box` CSS px of where
 * it projects differ from the most common colour (the empty chart), and,
 * when a point names a `color` ('#rrggbb'), how many are within its
 * `tolerance` (default 40) of it on every channel. A point's `dx` and `dy`
 * (CSS px, default 0) shift the place looked at, and its `half` stands in
 * for `box`. The camera is north-up at `zoom`, centred on `center`
 * ({ latitude, longitude }), or, with `center` null, the drawn camera's
 * centre and zoom (`drawnCamera`); the screenshot is in CSS px (device
 * scale 1).
 * Returns per point { px, py, drawn, colored, inside }, `inside` false for a
 * point within `edge` px of the border (it may be drawn half off it).
 * `shot`, when given, is a screenshot of the canvas already taken (a spec
 * that reads the same picture twice takes one).
 */
export async function drawnAround(page, canvas, center, points, zoom, box, edge, shot = null) {
    const png = (shot ?? await canvas.screenshot({ scale: 'css' })).toString('base64');
    // Follow may have moved the camera: project from the one drawn.
    if (center === null) ({ zoom, ...center } = await drawnCamera(page));
    await installPixelReader(page);
    return page.evaluate(async ([b64, c, list, z, box, margin]) => {
        const { decode, background, world } = window.__onaSpecPixels;
        const { d, width, height } = await decode(b64);
        const [er, eg, eb] = background(d);
        const [cx, cy] = world(c.latitude, c.longitude);
        return list.map(({ latitude, longitude, color, tolerance = 40, dx = 0, dy = 0, half = box }) => {
            const [x, y] = world(latitude, longitude);
            const px = Math.round((x - cx) * 256 * 2 ** z + width / 2 + dx);
            const py = Math.round((y - cy) * 256 * 2 ** z + height / 2 + dy);
            const key = color ? parseInt(color.slice(1), 16) : null;
            let drawn = 0, colored = 0;
            for (let yy = Math.max(0, py - half); yy <= Math.min(height - 1, py + half); yy++) {
                for (let xx = Math.max(0, px - half); xx <= Math.min(width - 1, px + half); xx++) {
                    const i = (yy * width + xx) * 4;
                    if (Math.max(Math.abs(d[i] - er), Math.abs(d[i + 1] - eg), Math.abs(d[i + 2] - eb)) >= 40) drawn++;
                    if (key !== null && Math.max(Math.abs(d[i] - (key >> 16)), Math.abs(d[i + 1] - ((key >> 8) & 255)),
                        Math.abs(d[i + 2] - (key & 255))) < tolerance) colored++;
                }
            }
            return { px, py, drawn, colored, inside: px >= margin && py >= margin && px < width - margin && py < height - margin };
        });
    }, [png, center, points, zoom, box, edge]);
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

/**
 * The colour ([r, g, b]) of the canvas pixel at each of `points`
 * ({ latitude, longitude }), from the drawn camera (north up): for an area,
 * whose colour is the one below it seen through its fill. Null for a point
 * outside the canvas. `canvas` may be the map's element, on any engine.
 */
export async function colorsAt(page, canvas, points) {
    const png = (await canvas.screenshot({ scale: 'css' })).toString('base64');
    const box = await canvas.boundingBox();
    const at = [];
    for (const p of points) {
        const { x, y } = await pageAt(page, canvas, p);
        at.push([Math.round(x - box.x), Math.round(y - box.y)]);
    }
    await installPixelReader(page);
    return page.evaluate(async ([b64, list]) => {
        const { d, width, height } = await window.__onaSpecPixels.decode(b64);
        return list.map(([x, y]) => {
            if (x < 0 || y < 0 || x >= width || y >= height) return null;
            const i = (y * width + x) * 4;
            return [d[i], d[i + 1], d[i + 2]];
        });
    }, [png, at]);
}

/** The colour of `under` ([r, g, b]) seen through a fill of `hex` ('#rrggbb') at `opacity`. */
export const mix = (under, hex, opacity) => under.map((v, i) =>
    v * (1 - opacity) + parseInt(hex.slice(1 + 2 * i, 3 + 2 * i), 16) * opacity);

/** Whether two colours differ by `tolerance` at most on every channel. */
export const near = (a, b, tolerance = 4) => !!a && !!b && a.every((v, i) => Math.abs(v - b[i]) <= tolerance);

/**
 * Opens the chart on `p` at `zoom` with follow off, so neither a boat fix
 * nor the first view moves the camera off where a spec puts it. Call before
 * page.goto.
 */
export async function startAt(page, p, zoom) {
    await page.addInitScript(() => localStorage.setItem('ona.followBoat.v1', 'false'));
    await seedMapView(page, p, zoom);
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

const isPosition = (p) => Number.isFinite(p?.latitude) && Number.isFinite(p?.longitude);
const finiteOr0 = (v) => (Number.isFinite(v) ? v : 0);

/** A server resource as JSON; fails the test when the server refuses it. */
async function serverJson(request, skUrl, path) {
    const res = await serverGet(request, `${skUrl}${path}`);
    expect(res.ok(), path).toBe(true);
    return res.json();
}

/**
 * The vessels the server reports with a position: { self (null without a
 * fix), targets }, each { id, name (null without one), latitude, longitude,
 * sog, cog, time (its position's, ms), shipType (its AIS code) }.
 */
export async function serverVessels(request, skUrl) {
    const vessels = await serverJson(request, skUrl, '/signalk/v1/api/vessels');
    const selfId = (await serverJson(request, skUrl, '/signalk/v1/api/self')).replace(/^vessels\./, '');
    const out = { self: null, targets: [] };
    for (const [id, v] of Object.entries(vessels)) {
        const position = v?.navigation?.position;
        if (!isPosition(position?.value)) continue;
        const { latitude, longitude } = position.value;
        const vessel = { id, name: v.name?.value ?? v.name ?? null, latitude, longitude, time: Date.parse(position.timestamp),
            shipType: v.design?.aisShipType?.value?.id,
            sog: finiteOr0(v.navigation.speedOverGround?.value), cog: finiteOr0(v.navigation.courseOverGroundTrue?.value) };
        if (id === selfId) out.self = vessel;
        else out.targets.push(vessel);
    }
    return out;
}

// The app shows no target it last heard over 10 min ago by default
// (AisStore's remove window); one this much behind the newest is still well
// inside it. The newest, not the clock, which may differ from the server's.
const FRESH_MS = 5 * 60_000;

/**
 * Of serverVessels' targets, those the chart is sure to show: the server
 * keeps the ones an earlier run of the fake data left on it. One without a
 * time is left out.
 */
export function freshTargets(targets) {
    const newest = Math.max(...targets.map((t) => t.time).filter(Number.isFinite));
    return targets.filter((t) => newest - t.time < FRESH_MS);
}

/** The AtoNs the server reports with a position: { id, latitude, longitude, type }. */
export async function serverAtons(request, skUrl) {
    const out = [];
    for (const [id, a] of Object.entries(await serverJson(request, skUrl, '/signalk/v1/api/atons'))) {
        const p = a?.navigation?.position?.value;
        if (isPosition(p)) out.push({ id, latitude: p.latitude, longitude: p.longitude, type: a?.atonType?.value?.id });
    }
    return out;
}

// What a vessel draws beside its marker, to the longest the app draws it:
// its COG vector (10 min by default, 30 covered) and its trail (5 min).
const AHEAD_MIN = 30;
const TRAIL_MIN = 5;
// Half a name label's width (CSS px), either side of its marker, and the
// rows of points that stand for its height.
const LABEL_PX = 132;
const LABEL_ROWS_PX = [-24, 0, 24];
// The own vessel's track since the page loaded: the fake boat circles 0.01
// degrees round the scene centre, so the track stays within 0.02 degrees of
// the boat.
const OWN_TRACK_DEG = 0.022;

/** The points of a vessel's trail and COG vector (see AHEAD_MIN). */
function vectorFigure(v) {
    return along(destination(v, v.cog + Math.PI, v.sog * TRAIL_MIN * 60), destination(v, v.cog, v.sog * AHEAD_MIN * 60), [v]);
}

/** The points of a name label at `p` on either side, at `zoom`. */
function labelFigure(p, zoom) {
    const degPerPx = 360 / (256 * 2 ** zoom);
    const out = [];
    for (const dy of LABEL_ROWS_PX) {
        const latitude = p.latitude + dy * degPerPx * Math.cos(p.latitude * Math.PI / 180);
        along({ latitude, longitude: p.longitude - LABEL_PX * degPerPx },
            { latitude, longitude: p.longitude + LABEL_PX * degPerPx }, out);
    }
    return out;
}

/** Points filling the disc of `radius` degrees round `p`, 0.003 apart. */
function disc(p, radius) {
    const out = [];
    for (let dLat = -radius; dLat <= radius; dLat += 0.003) {
        for (let dLon = -radius; dLon <= radius; dLon += 0.003) {
            if (Math.hypot(dLat, dLon) <= radius) out.push({ latitude: p.latitude + dLat, longitude: p.longitude + dLon });
        }
    }
    return out;
}

/**
 * The point of the view drawn now farthest from everything the chart can
 * draw at `zoom` (every vessel, its trail, vector and name, the AtoNs and
 * the own vessel's track), at least `margin` px inside the canvas:
 * { latitude, longitude, clear (its distance to the nearest, CSS px) }. On
 * a 20 px grid, north up. The page must draw no waypoint, course or CPA
 * figure (withoutServerWaypoints, withoutCpa).
 */
export async function emptiestPoint(page, request, skUrl, canvas, zoom, margin) {
    const { self, targets } = await serverVessels(request, skUrl);
    const covered = self ? disc(self, OWN_TRACK_DEG) : [];
    for (const v of self ? [self, ...targets] : targets) covered.push(...vectorFigure(v), ...labelFigure(v, zoom));
    // The own vector's label stands east of the vector's 10-minute tip.
    if (self) covered.push(...labelFigure(destination(self, self.cog, self.sog * 600), zoom));
    for (const a of await serverAtons(request, skUrl)) covered.push(...labelFigure(a, zoom));

    const { width, height } = await canvas.boundingBox();
    const camera = await drawnCamera(page);
    const scale = 256 * 2 ** camera.zoom;
    const [cx, cy] = toWorld(camera.latitude, camera.longitude);
    const px = covered.map((p) => {
        const [x, y] = toWorld(p.latitude, p.longitude);
        return [(x - cx) * scale + width / 2, (y - cy) * scale + height / 2];
    });
    let best = { x: 0, y: 0, clear: -1 };
    for (let y = margin; y <= height - margin; y += 20) {
        for (let x = margin; x <= width - margin; x += 20) {
            let clear = Infinity;
            for (const [qx, qy] of px) clear = Math.min(clear, Math.hypot(qx - x, qy - y));
            if (clear > best.clear) best = { x, y, clear };
        }
    }
    return { ...fromWorld(cx + (best.x - width / 2) / scale, cy + (best.y - height / 2) / scale), clear: best.clear };
}

/**
 * Where `point` ({ latitude, longitude }) lands on the page, from the drawn
 * camera (north up assumed, as `drawnAround`), in `canvas`'s page box: for a
 * pointer a spec moves to a feature the canvas draws.
 */
export async function pageAt(page, canvas, point) {
    const c = await drawnCamera(page);
    const b = await canvas.boundingBox();
    const [cx, cy] = toWorld(c.latitude, c.longitude);
    const [x, y] = toWorld(point.latitude, point.longitude);
    const k = 256 * 2 ** c.zoom;
    return { x: b.x + b.width / 2 + (x - cx) * k, y: b.y + b.height / 2 + (y - cy) * k };
}

/**
 * Points every `step` degrees (or closer) from `a` to `b`, both ends
 * included, pushed onto `out`, which it returns, for a spec to treat a line
 * as covered.
 * Example: ({0, 0}, {0, 0.004}, [], 0.002) -> lon 0, 0.002, 0.004.
 */
function along(a, b, out, step = 0.002) {
    const n = Math.max(1, Math.ceil(Math.hypot(a.latitude - b.latitude, a.longitude - b.longitude) / step));
    for (let i = 0; i <= n; i++) {
        out.push({ latitude: a.latitude + (b.latitude - a.latitude) * i / n,
            longitude: a.longitude + (b.longitude - a.longitude) * i / n });
    }
    return out;
}

/**
 * The point `metres` from `p` on true bearing `bearing` (radians), on a
 * flat earth: enough for the few km a spec looks across.
 * Example: ({43, -7}, 0, 1113.2) -> about {43.01, -7}.
 */
export function destination(p, bearing, metres) {
    return {
        latitude: p.latitude + metres * Math.cos(bearing) / 111320,
        longitude: p.longitude + metres * Math.sin(bearing) / (111320 * Math.cos(p.latitude * Math.PI / 180)),
    };
}

/**
 * Web Mercator world coordinates ([0, 1) across, 0 at the top) of a
 * position, as Projection.ToWorld; installPixelReader's world is the copy
 * that runs in the page.
 * Example: (0, 0) -> [0.5, 0.5].
 */
function toWorld(lat, lon) {
    const s = Math.sin(lat * Math.PI / 180);
    return [(lon + 180) / 360, 0.5 - Math.log((1 + s) / (1 - s)) / (4 * Math.PI)];
}

/** The inverse of toWorld. Example: (0.5, 0.5) -> { latitude: 0, longitude: 0 }. */
function fromWorld(x, y) {
    return { latitude: Math.atan(Math.sinh(Math.PI * (1 - 2 * y))) * 180 / Math.PI, longitude: x * 360 - 180 };
}

/**
 * Takes the GPU context away and gives it back, waiting for the fallback to
 * show and to go. The layers may still be on their way back.
 */
export async function loseAndRestoreContext(page) {
    const fallback = page.locator('[data-ona-relative-plot]');
    expect(await page.evaluate(() => window.__onaMap.loseContext())).toBe(true);
    await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'shown');
    expect(await page.evaluate(() => window.__onaMap.restoreContext())).toBe(true);
    await expect(fallback).toHaveAttribute('data-ona-relative-plot', 'hidden');
}

/**
 * Lists no radar to the page (the Radar API's 404, "no radars"): the dev
 * stack's fake radar (FAKE_RADAR=1) paints returns round the boat, which
 * a pixel spec that does not look at the radar would read as its own
 * features. Call before page.goto.
 */
export async function withoutRadar(page) {
    await page.route(/\/signalk\/v2\/api\/vessels\/self\/radars\/?(\?.*)?$/, (route) => route.fulfill({
        status: 404, contentType: 'application/json', headers: CORS_HEADERS, body: '{}',
    }));
}

/**
 * The CPA alarms off, the app's own and the server's collision alerts, so no
 * target is in a CPA band: no CPA line or chip, and no Danger name moved
 * away from its target (DangerLabels). Another publisher's collision
 * notification still raises one; the dev stack has none. Call before
 * page.goto.
 */
export async function withoutCpa(page) {
    // AlarmRuleId titles, one per line.
    await page.addInitScript(() => localStorage.setItem('ona.disabledAlarmRules.v1', 'CPA\nCPA SERVER'));
}

/**
 * Tells the page the server steers no course: the MOBs earlier specs raised
 * leave one to them. The page's own course requests other than GET still
 * reach the server. Call before page.goto.
 */
export async function withoutServerCourse(page) {
    await page.route(/\/signalk\/v2\/api\/vessels\/self\/navigation\/course\/?(\?.*)?$/, (route) => {
        if (route.request().method() !== 'GET') return route.fallback();
        return route.fulfill({ status: 200, contentType: 'application/json', headers: CORS_HEADERS, body: JSON.stringify({
            startTime: null, targetArrivalTime: null, arrivalCircle: 0, activeRoute: null, nextPoint: null, previousPoint: null,
        }) });
    });
}

/** The delta stream's socket. */
export const STREAM = /\/signalk\/v1\/stream/;

// The stream's waypoint and course values (not navigation.courseOverGround*).
const WAYPOINT_OR_COURSE = /^(resources\.waypoints\.|navigation\.course(GreatCircle|Rhumbline)?\.)/;

/**
 * A stream frame without its waypoint and course values, or null when
 * nothing else is in it: what a spec raises while another one reads pixels
 * arrives this way.
 */
export function withoutWaypointValues(frame) {
    const text = String(frame);
    if (!text.includes('resources.waypoints.') && !text.includes('navigation.course')) return frame;
    const delta = JSON.parse(text);
    if (!Array.isArray(delta.updates)) return frame;
    const updates = delta.updates
        .map((u) => (u.values ? { ...u, values: u.values.filter((v) => !WAYPOINT_OR_COURSE.test(v.path)) } : u))
        .filter((u) => !u.values || u.values.length > 0 || u.meta);
    return updates.length > 0 ? JSON.stringify({ ...delta, updates }) : null;
}

/**
 * Answers the page's reads of `resources` ({ kind: { id: resource } }), over
 * the v1 and the v2 API, as a list and by id; `write` handles its writes.
 */
async function stubResources(page, resources, write) {
    await page.route(new RegExp(`/signalk/v[12]/api/resources/(${Object.keys(resources).join('|')})(/[^?]*)?(\\?.*)?$`), (route) => {
        if (route.request().method() !== 'GET') return write(route);
        const [, kind, id] = /\/resources\/([^/]+)\/?(.*)$/.exec(new URL(route.request().url()).pathname);
        const body = id ? resources[kind][decodeURIComponent(id)] : resources[kind];
        return route.fulfill({ status: body ? 200 : 404, contentType: 'application/json', headers: CORS_HEADERS, body: JSON.stringify(body ?? {}) });
    });
}

/** Serves the page `resources` as stubResources does, and lets no write to them through. Call before page.goto. */
export const serveResources = (page, resources) => stubResources(page, resources, (route) => route.abort());

/** Tells the page the server holds none of the resources `kinds`; its writes go on. */
const withoutResources = (page, kinds) =>
    stubResources(page, Object.fromEntries(kinds.map((kind) => [kind, {}])), (route) => route.fallback());

/**
 * Keeps from the page the waypoints and course the server holds, over REST
 * and on the stream: the MOBs other specs raise are waypoints there, an
 * active one with a course to it, and their pins and lines would lie over
 * what a pixel spec reads. For a spec that draws no waypoint or course of
 * its own; one with a stream route of its own registers it after this and
 * relays the server's frames with relayStream. Call before page.goto.
 */
export async function withoutServerWaypoints(page) {
    await withoutResources(page, ['waypoints']);
    await withoutServerCourse(page);
    await page.routeWebSocket(STREAM, (ws) => relayStream(ws));
}

/**
 * Tells the page the server knows no vessel: the list the app seeds the
 * vessels' names and positions from, so with a stubbed stream too the fake
 * scene's targets stay off the chart. Call before page.goto.
 */
export async function withoutVesselList(page) {
    await page.route(/\/signalk\/v1\/api\/vessels\/?(\?.*)?$/, (route) => route.fulfill({
        status: 200, contentType: 'application/json', headers: CORS_HEADERS, body: '{}',
    }));
}

/**
 * Lets only the AtoNs through of what the server has to draw: no vessel, the
 * own one included, no waypoint, route, note, region, chart or course, and
 * no notification. Call before page.goto.
 */
export async function onlyServerAtons(page) {
    await withoutResources(page, ['waypoints', 'routes', 'notes', 'regions', 'charts']);
    await withoutServerCourse(page);
    await withoutVesselList(page);
    await page.routeWebSocket(STREAM, (ws) => relayStream(ws, (frame) => {
        const { updates, context } = JSON.parse(String(frame));
        // The hello has no updates.
        return !updates || context?.startsWith('atons.') ? frame : null;
    }));
}

/**
 * A stream frame, or null when it is about an AtoN or the own vessel
 * `selfId`: neither they nor the own vessel's vector then lie over a target.
 */
export function withoutAtonsAndSelf(frame, selfId) {
    const { context } = JSON.parse(String(frame));
    return context?.startsWith('atons.') || context === 'vessels.self' || context === `vessels.${selfId}` ? null : frame;
}

/**
 * Connects a routed stream to the server; `keep` returns what of a frame
 * the page gets, null for nothing.
 */
export function relayStream(ws, keep = withoutWaypointValues) {
    const server = ws.connectToServer();
    server.onMessage((frame) => {
        const kept = keep(frame);
        if (kept !== null) ws.send(kept);
    });
}

/** A 256 px PNG of one RGBA colour, to serve as a chart tile. */
export function solidPng([r, g, b, a = 255]) {
    const size = 256;
    const row = Buffer.alloc(1 + size * 4);
    for (let x = 0; x < size; x++) row.set([r, g, b, a], 1 + x * 4);
    const raw = Buffer.concat(Array.from({ length: size }, () => row));
    const chunk = (type, data) => {
        const head = Buffer.alloc(8);
        head.writeUInt32BE(data.length, 0);
        head.write(type, 4, 'ascii');
        const crc = Buffer.alloc(4);
        crc.writeUInt32BE(zlib.crc32(Buffer.concat([head.subarray(4), data])), 0);
        return Buffer.concat([head, data, crc]);
    };
    const ihdr = Buffer.alloc(13);
    ihdr.writeUInt32BE(size, 0);
    ihdr.writeUInt32BE(size, 4);
    ihdr.set([8, 6, 0, 0, 0], 8);
    return Buffer.concat([
        Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
        chunk('IHDR', ihdr), chunk('IDAT', zlib.deflateSync(raw)), chunk('IEND', Buffer.alloc(0)),
    ]);
}
