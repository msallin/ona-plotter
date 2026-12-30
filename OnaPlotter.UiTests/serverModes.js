// What a test sees of the Signal K server: the option `server` of fixtures.js,
// put on the browser context, so on every tab of it (README "The server of a
// test"). A `page.route` or `page.routeWebSocket` of the spec wins.

import { isDeepStrictEqual } from 'node:util';
import { expect } from '@playwright/test';
import { encodePng, TILE_SIZE } from './gridChart.js';

/** The Signal K server the app under test reads. */
export const SK_URL = process.env.SK_URL ?? 'http://localhost:3000';

/** Headers of a stubbed answer for the SignalK origin or a tile server,
 * which is another origin than the app on the dev host: CORS allowed. */
export const CORS_HEADERS = Object.freeze({ 'access-control-allow-origin': '*' });

/** Answers `route` with `body` as JSON. */
export function fulfillJson(route, status, body) {
    return route.fulfill({
        status,
        contentType: 'application/json',
        headers: CORS_HEADERS,
        body: JSON.stringify(body),
    });
}

/** The delta stream's socket. */
export const STREAM = /\/signalk\/v1\/stream/;

const FLAT_TILE = encodePng(TILE_SIZE, TILE_SIZE, Buffer.alloc(TILE_SIZE ** 2 * 4, Buffer.from([200, 215, 230, 255])));

/**
 * Puts `mode` ('quiet', 'live' or 'write') on `context`, whose app is at
 * `baseURL`. The routes are regular expressions, not functions: a function
 * would bring every file of the app here, which slows WebKit.
 */
export async function serveMode(context, mode, baseURL) {
    const hosts = [SK_URL, baseURL].map((url) => new URL(url).host.replaceAll('.', '\\.')).join('|');
    const server = new RegExp(`^(http|ws)s?://(${hosts})/(signalk|plugins|skServer)(/|$)`);
    // A spec's own host is on this machine.
    await context.route(new RegExp(`^https?://(?!(${hosts}|localhost(:\\d+)?)/)`), (route) =>
        (/\/\/(tile\.openstreetmap|tiles\.openseamap)\.org\//.test(route.request().url())
            ? route.fulfill({ status: 200, contentType: 'image/png', headers: CORS_HEADERS, body: FLAT_TILE })
            : route.abort()));
    if (mode === 'quiet') {
        await context.route(server, answerAsEmpty);
        await context.routeWebSocket(server, () => { /* silence */ });
    } else if (mode === 'live') {
        await context.route(server, (route) => (isScene(route.request()) ? route.continue() : answerAsEmpty(route)));
        await context.routeWebSocket(STREAM, (ws) => relayStream(ws));
    } else if (mode !== 'write') {
        throw new Error(`no server '${mode}': it is quiet, live or write`);
    }
}

/** Answers as a server does that holds nothing and lets the helm write. */
function answerAsEmpty(route) {
    const { pathname } = new URL(route.request().url());
    if (pathname === '/skServer/loginStatus') {
        return fulfillJson(route, 200, { status: 'loggedIn', authenticationRequired: true, username: 'admin' });
    }
    // What `self` answers is the own vessel's context, not an object.
    if (!/^\/signalk\/v\d+\/api\//.test(pathname) || pathname.endsWith('/api/self')) return fulfillJson(route, 404, {});
    const isRaise = pathname.endsWith('/api/notifications') && route.request().method() === 'POST';
    return fulfillJson(route, 200, isRaise ? { id: 'n1' } : {});
}

/** Whether `live` lets `request` through: the fake radar takes writes too,
 * and what others store on the server is not the scene. */
function isScene(request) {
    const { pathname } = new URL(request.url());
    return /\/vessels\/self\/radars(\/|$)/.test(pathname)
        || (request.method() === 'GET' && !/\/(notifications|resources|navigation\/course)(\/|$)/.test(pathname));
}

// Not navigation.courseOverGround*.
const NOT_SCENE = /^(notifications|resources|navigation\.course(GreatCircle|Rhumbline)?)\./;

/**
 * A stream frame without its notifications, resources and course, or null
 * when nothing else is in it.
 */
export function sceneOnly(frame) {
    const text = String(frame);
    if (!/"(notifications|resources|navigation\.course)/.test(text)) return frame;
    const delta = JSON.parse(text);
    if (!Array.isArray(delta.updates)) return frame;
    const updates = delta.updates
        .map((u) => (u.values ? { ...u, values: u.values.filter((v) => !NOT_SCENE.test(v.path)) } : u))
        .filter((u) => !u.values || u.values.length > 0 || u.meta);
    return updates.length > 0 ? JSON.stringify({ ...delta, updates }) : null;
}

/**
 * Connects a routed stream to the server; `keep` returns what of a frame
 * the page gets, null for nothing.
 */
export function relayStream(ws, keep = sceneOnly) {
    const server = ws.connectToServer();
    server.onMessage((frame) => {
        const kept = keep(frame);
        if (kept !== null) ws.send(kept);
    });
}

const API = '/signalk/v2/api';
const COURSE = `${API}/vessels/self/navigation/course`;
const KINDS = ['waypoints', 'routes', 'notes', 'regions'];

/** The token of a session of SK_USER with SK_PASSWORD; null without them. */
export async function login() {
    const { SK_USER: username, SK_PASSWORD: password } = process.env;
    if (!username || !password) return null;
    const response = await fetch(new URL('/signalk/v1/auth/login', SK_URL), {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ username, password }),
    });
    if (!response.ok) throw new Error(`SignalK login at ${SK_URL} failed: HTTP ${response.status}`);
    const { token } = await response.json();
    if (!token) throw new Error(`SignalK login at ${SK_URL} returned no token`);
    return token;
}

/** The real server's REST API for the session `token`: `api(method, path, body)`
 * resolves to the answer and throws when the server refuses. */
export function serverApi(request, token) {
    return async (method, path, data) => {
        const response = await request.fetch(`${SK_URL}${path}`,
            { method, data, headers: { authorization: `Bearer ${token}` }, maxRetries: 2 });
        if (!response.ok()) throw new Error(`${method} ${path} answered ${response.status()}`);
        return response.json();
    };
}

/** Whether the server calls itself what docker/signalk-config names the dev one. */
export async function isDevServer(api) {
    return (await api('GET', '/signalk/v1/api/vessels/self')).name === 'OnaPlotter Dev';
}

/**
 * What the tests write to the server: `alarms` ([{ id, alarm }], the raised
 * ones: the server lists a cleared one a while longer), the resources by kind
 * and id, and the `course`. Without the times and ids the server gives.
 */
export async function readState(api) {
    const state = { alarms: [] };
    for (const [id, { path, value }] of Object.entries(await api('GET', `${API}/notifications`))) {
        if (value.state === 'normal') continue;
        const { state: severity, method, message, data, status: { silenced, acknowledged } = {} } = value;
        state.alarms.push({ id, alarm: { path, state: severity, method, message, data, silenced, acknowledged } });
    }
    for (const kind of KINDS) {
        state[kind] = Object.fromEntries(Object.entries(await api('GET', `${API}/resources/${kind}`))
            .map(([id, { timestamp: _time, $source: _source, ...resource }]) => [id, resource]));
    }
    const { activeRoute, nextPoint, arrivalCircle } = await api('GET', COURSE);
    state.course = {
        arrivalCircle,
        route: activeRoute && { href: activeRoute.href, pointIndex: activeRoute.pointIndex, reverse: activeRoute.reverse },
        destination: activeRoute || !nextPoint ? null
            : nextPoint.href ? { href: nextPoint.href } : { position: nextPoint.position },
    };
    return state;
}

/** Takes off what a killed run left: MOBs, their waypoints and a course to one. */
export async function clearMobs(api) {
    const { alarms, waypoints, course } = await readState(api);
    for (const { id, alarm } of alarms) {
        if (/^notifications\.mob(\.|$)/.test(alarm.path)) await api('DELETE', `${API}/notifications/${id}`);
    }
    for (const [id, { feature }] of Object.entries(waypoints)) {
        if (!feature?.properties?.isMob) continue;
        if (course.destination?.href?.endsWith(`/${id}`)) await api('DELETE', COURSE);
        await api('DELETE', `${API}/resources/waypoints/${id}`);
    }
}

/** Makes the server hold `before` (readState) again: again and again, for a
 * write still on its way may land after the first time. */
export async function putBack(api, before) {
    await expect(async () => {
        expect(await putBackOnce(api, before), 'what differed from before the test').toEqual([]);
    }).toPass({ timeout: 20_000 });
}

/** Resolves to what it had to change. */
async function putBackOnce(api, before) {
    const now = await readState(api);
    const changed = [];
    for (const kind of KINDS) {
        for (const id of Object.keys({ ...now[kind], ...before[kind] })) {
            const resource = before[kind][id];
            if (isDeepStrictEqual(now[kind][id], resource)) continue;
            changed.push(`${kind} ${id}`);
            await api(resource ? 'PUT' : 'DELETE', `${API}/resources/${kind}/${id}`, resource);
        }
    }

    // After the resources: it may lead to one of them.
    if (!isDeepStrictEqual(now.course, before.course)) {
        changed.push('course');
        const { route, destination, arrivalCircle } = before.course;
        if (route) await api('PUT', `${COURSE}/activeRoute`, route);
        else if (destination) await api('PUT', `${COURSE}/destination`, destination);
        else await api('DELETE', COURSE);
        await api('PUT', `${COURSE}/arrivalCircle`, { value: arrivalCircle });
    }

    // By what they say: one raised again has another id.
    const missing = before.alarms.map(({ alarm }) => alarm);
    for (const { id, alarm } of now.alarms) {
        const at = missing.findIndex((wanted) => isDeepStrictEqual(wanted, alarm));
        if (at >= 0) {
            missing.splice(at, 1);
            continue;
        }
        changed.push(alarm.path);
        await api('DELETE', `${API}/notifications/${id}`);
    }
    for (const { silenced, acknowledged, ...alarm } of missing) {
        changed.push(alarm.path);
        const { id } = await api('POST', `${API}/notifications`, alarm);
        if (silenced) await api('POST', `${API}/notifications/${id}/silence`, {});
        if (acknowledged) await api('POST', `${API}/notifications/${id}/acknowledge`, {});
    }
    return changed;
}
