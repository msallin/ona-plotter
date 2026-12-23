// Engine A's tile loader: fetches the tiles C# requests (MapFrame,
// Appendix E 4-6), decodes them off the main thread with
// createImageBitmap, uploads each into the tile pool (glTilePool.js) as
// the layer of its request id, and replies. JS decides nothing about
// which tiles: it builds the URL from the source's template and z/x/y and
// reports what happened.
//
//   request  [id, source, z, x, y] records; every fetch has an
//            AbortController and a FETCH_TIMEOUT_MS timer, whose expiry
//            aborts it and replies failed with status 0; a source it does
//            not know (C# added none, or removed it) fails with status 0
//            on a later task, never inside the call;
//   cancel   aborts, drops a tile decoded meanwhile, replies nothing;
//   free     releases a tile's layer (an id it does not hold is a no-op);
//   reset    the context is gone: abort everything, forget every tile
//            without releasing it, reply nothing (C# treats every earlier
//            id as stale).
//
// Fetches are CORS with the page's own credentials rule (same-origin): a
// chart served by the Ona server, behind its login, gets its cookie; a
// third-party tile server gets none.
//
// A reply races a cancel only by arriving after it; the entry check
// (inflight.get(id) === entry) drops it. Every fetch allocates what
// fetch / Blob / ImageBitmap allocate; nothing else here does per tile
// beyond its one entry object (and AbortController) and URL string. A
// failed status allocates no Error: the body is cancelled and the reply
// sent from the status. A response the service worker made up offline
// (OFFLINE_HEADER) replies status 0, as a failed fetch does.

export const FETCH_TIMEOUT_MS = 15_000;

// Set by service-worker.js on every response it makes up because the
// network failed (a 504 "Offline", a "Tile error"): the tile is reported
// as status 0, so the engine counts the origin as unreachable instead of
// taking the 504 for a server's answer (Appendix E 8).
export const OFFLINE_HEADER = 'X-Ona-Offline';

// "https://t.example/{z}/{x}/{y}.png" -> ['https://t.example/', 'z', '/', 'x', '/', 'y', '.png']
// (tokens at odd indices). {s} is the first subdomain letter, {r} the
// retina suffix (none), {-y} the TMS row.
const TOKEN = /\{(z|x|y|-y|s|r)\}/;

export function compileTemplate(template) {
    return String(template).split(TOKEN);
}

/** The URL of a tile from a compiled template. */
export function tileUrl(parts, z, x, y) {
    let url = parts[0];
    for (let i = 1; i < parts.length; i += 2) {
        switch (parts[i]) {
            case 'z': url += z; break;
            case 'x': url += x; break;
            case 'y': url += y; break;
            case '-y': url += (1 << z) - 1 - y; break;
            case 's': url += 'a'; break;
            default: break;
        }
        url += parts[i + 1];
    }
    return url;
}

const ignore = () => {};

/**
 * deps: {
 *   fetch(url, init) -> Promise<Response>, decode(blob) -> Promise<ImageBitmap>,
 *   upload(id, bitmap) -> bool (false: no context), release(id),
 *   onLoaded(id, w, h, now), onFailed(id, status, now), now() -> ms,
 *   setTimeout(fn, ms, id) -> handle, clearTimeout(handle), timeoutMs?
 * }
 */
export function createTileLoader(deps) {
    const timeoutMs = deps.timeoutMs ?? FETCH_TIMEOUT_MS;
    const templates = new Map();
    const inflight = new Map();
    const resident = new Set();

    function onTimeout(id) {
        const entry = inflight.get(id);
        if (!entry) return;
        inflight.delete(id);
        entry.ctrl.abort();
        deps.onFailed(id, 0, deps.now());
    }

    function fail(id, entry, status) {
        if (inflight.get(id) !== entry) return;
        inflight.delete(id);
        deps.clearTimeout(entry.timer);
        deps.onFailed(id, status, deps.now());
    }

    // An unknown source: the reply goes out on its own task, as a fetch's
    // would, so C# never hears of a tile inside the call that asked.
    function onUnknown(id) {
        const entry = inflight.get(id);
        if (!entry) return;
        inflight.delete(id);
        deps.onFailed(id, 0, deps.now());
    }

    async function load(id, url, entry) {
        let bitmap = null;
        try {
            const response = await deps.fetch(url, {
                signal: entry.ctrl.signal,
                mode: 'cors',
                credentials: 'same-origin',
                referrerPolicy: 'strict-origin-when-cross-origin',
            });
            // The service worker's own answer for a fetch that never
            // reached the network: no server spoke, so it is status 0
            // (offline), not the 504 Leaflet needs it to carry.
            const offline = response.headers?.get(OFFLINE_HEADER) === '1';
            if (offline || !response.ok) {
                // Let the connection go without reading the error page.
                response.body?.cancel().catch(ignore);
                fail(id, entry, offline ? 0 : response.status);
                return;
            }
            bitmap = await deps.decode(await response.blob());
            if (inflight.get(id) !== entry) return;
            // An upload that throws is a failure like any other (below).
            const uploaded = deps.upload(id, bitmap);
            inflight.delete(id);
            deps.clearTimeout(entry.timer);
            // No context (lost meanwhile): the restore re-requests.
            if (!uploaded) return;
            resident.add(id);
            deps.onLoaded(id, bitmap.width, bitmap.height, deps.now());
        } catch {
            fail(id, entry, 0);
        } finally {
            bitmap?.close?.();
        }
    }

    function cancelOne(id) {
        const entry = inflight.get(id);
        if (!entry) return;
        inflight.delete(id);
        deps.clearTimeout(entry.timer);
        entry.ctrl?.abort();
    }

    function freeOne(id) {
        if (!resident.delete(id)) return;
        deps.release(id);
    }

    return {
        get inflight() { return inflight.size; },
        get resident() { return resident.size; },
        holds(id) { return resident.has(id); },

        addSource(source, template) { templates.set(source, compileTemplate(template)); },
        removeSource(source) { templates.delete(source); },

        /** `records` is an Int32Array of [id, source, z, x, y] records. */
        request(records, length) {
            for (let i = 0; i + 5 <= length; i += 5) {
                const id = records[i];
                if (inflight.has(id)) continue;
                const parts = templates.get(records[i + 1]);
                const entry = { ctrl: parts ? new AbortController() : null, timer: 0 };
                inflight.set(id, entry);
                if (!parts) {
                    entry.timer = deps.setTimeout(onUnknown, 0, id);
                    continue;
                }
                entry.timer = deps.setTimeout(onTimeout, timeoutMs, id);
                load(id, tileUrl(parts, records[i + 2], records[i + 3], records[i + 4]), entry);
            }
        },

        cancel(ids, length) { for (let i = 0; i < length; i++) cancelOne(ids[i]); },
        free(ids, length) { for (let i = 0; i < length; i++) freeOne(ids[i]); },

        /** Context lost: drop every request and tile, reply nothing. */
        reset() {
            for (const id of [...inflight.keys()]) cancelOne(id);
            resident.clear();
        },

        destroy() {
            for (const id of [...inflight.keys()]) cancelOne(id);
            for (const id of [...resident]) freeOne(id);
            templates.clear();
        },
    };
}
