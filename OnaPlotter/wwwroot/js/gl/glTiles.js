// Engine A's tile loader: fetches the tiles C# requests (MapFrame),
// decodes them off the main thread with createImageBitmap, uploads each
// into the tile pool (glTilePool.js) as the layer of its request id, and
// replies. JS decides nothing about which tiles: it builds the URL from
// the source's template and z/x/y and reports what happened.
//
//   request  [id, source, z, x, y] records; every fetch has an
//            AbortController and a FETCH_TIMEOUT_MS timer, whose expiry
//            aborts it and replies failed with status 0; a source it does
//            not know (C# added none, or removed it) fails with status 0
//            on a later task, never inside the call;
//   upload   a burst of tiles (a warm cache) must not stall a gesture, so
//            decoded tiles queue and each frame uploads a few of them;
//   cancel   aborts, drops the tile from the queue, replies nothing;
//   free     releases a tile's layer (an id it does not hold is a no-op);
//   reset    the context is gone: abort everything, forget every tile
//            without releasing it, reply nothing (C# treats every earlier
//            id as stale).
//
// Fetches are CORS with the page's own credentials rule (same-origin): a
// chart served by the Ona server, behind its login, gets its cookie; a
// third-party tile server gets none.
//
// At most MAX_DECODED tiles are decoded or being decoded at a time (256 KB
// and more each); the others wait as the files they came in. Every bitmap
// is closed once it is uploaded or dropped.
//
// A reply races a cancel only by arriving after it; the entry check
// (inflight.get(entry.id) === entry) drops it. Every fetch allocates what
// fetch / Blob / ImageBitmap allocate; nothing else here does per tile
// beyond its one entry object (and AbortController) and URL string. A
// failed status allocates no Error: the body is cancelled and the reply
// sent from the status. A response the service worker made up offline
// (OFFLINE_HEADER) replies status 0, as a failed fetch does.

export const FETCH_TIMEOUT_MS = 15_000;

/** Bitmaps held at a time, decoding ones included. */
export const MAX_DECODED = 24;
/** One frame's uploads end at the first of these reached: 8 tiles of
 *  256 px, 2 of 512 px. */
export const FRAME_UPLOAD_BYTES = 2 * 1024 * 1024;
export const FRAME_UPLOAD_MS = 4;

// Set by service-worker.js on every response it makes up because the
// network failed (a 504 "Offline", a "Tile error"): the tile is reported
// as status 0, so the engine counts the origin as unreachable instead of
// taking the 504 for a server's answer.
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
 *   upload(id, bitmap) -> page | null (no context), release(id),
 *   onReady() (a tile waits for uploadReady),
 *   onLoaded(id, w, h, page, now), onFailed(id, status, now), now() -> ms,
 *   setTimeout(fn, ms, id) -> handle, clearTimeout(handle)
 * }
 */
export function createTileLoader(deps) {
    const templates = new Map();
    const inflight = new Map();
    const resident = new Set();
    // Entries whose file waits to be decoded, and whose bitmap waits to be
    // uploaded, in the order they came.
    const fetched = new Set();
    const ready = new Set();
    let decoded = 0;

    function onTimeout(id) {
        const entry = inflight.get(id);
        if (!entry) return;
        inflight.delete(id);
        entry.ctrl.abort();
        deps.onFailed(id, 0, deps.now());
    }

    function fail(entry, status) {
        if (inflight.get(entry.id) !== entry) return;
        inflight.delete(entry.id);
        deps.clearTimeout(entry.timer);
        deps.onFailed(entry.id, status, deps.now());
    }

    // An unknown source: the reply goes out on its own task, as a fetch's
    // would, so C# never hears of a tile inside the call that asked.
    function onUnknown(id) {
        const entry = inflight.get(id);
        if (!entry) return;
        inflight.delete(id);
        deps.onFailed(id, 0, deps.now());
    }

    async function load(entry, url) {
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
                fail(entry, offline ? 0 : response.status);
                return;
            }
            const file = await response.blob();
            if (inflight.get(entry.id) !== entry) return;
            deps.clearTimeout(entry.timer);
            entry.file = file;
            fetched.add(entry);
        } catch {
            fail(entry, 0);
            return;
        }
        decodeNext();
    }

    function decodeNext() {
        for (const entry of fetched) {
            if (decoded >= MAX_DECODED) return;
            fetched.delete(entry);
            decode(entry);
        }
    }

    async function decode(entry) {
        decoded++;
        let bitmap = null;
        try {
            bitmap = await deps.decode(entry.file);
        } catch {
            fail(entry, 0);
        }
        entry.file = null;
        if (bitmap !== null && inflight.get(entry.id) === entry) {
            entry.bitmap = bitmap;
            ready.add(entry);
            deps.onReady();
            return;
        }
        bitmap?.close();
        decoded--;
        decodeNext();
    }

    function closeReady(entry) {
        ready.delete(entry);
        entry.bitmap.close();
        entry.bitmap = null;
        decoded--;
    }

    function upload(entry, now) {
        const { id, bitmap } = entry;
        const { width, height } = bitmap;
        let page;
        try {
            page = deps.upload(id, bitmap);
        } catch {
            closeReady(entry);
            fail(entry, 0);
            return;
        }
        closeReady(entry);
        inflight.delete(id);
        // No context (lost meanwhile): the restore re-requests.
        if (page === null) return;
        resident.add(id);
        deps.onLoaded(id, width, height, page, now);
    }

    function cancelOne(id) {
        const entry = inflight.get(id);
        if (!entry) return;
        inflight.delete(id);
        deps.clearTimeout(entry.timer);
        entry.ctrl?.abort();
        fetched.delete(entry);
        if (entry.bitmap !== null) closeReady(entry);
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
                const entry = { id, ctrl: parts ? new AbortController() : null, timer: 0, file: null, bitmap: null };
                inflight.set(id, entry);
                if (!parts) {
                    entry.timer = deps.setTimeout(onUnknown, 0, id);
                    continue;
                }
                entry.timer = deps.setTimeout(onTimeout, FETCH_TIMEOUT_MS, id);
                load(entry, tileUrl(parts, records[i + 2], records[i + 3], records[i + 4]));
            }
        },

        /** Uploads tiles from the queue and replies loaded at `now`, up to
         *  one frame's share, or `all` of them; false once none wait. */
        uploadReady(now, all = false) {
            const start = deps.now();
            let bytes = 0;
            for (const entry of ready) {
                if (!all && (bytes >= FRAME_UPLOAD_BYTES || (bytes > 0 && deps.now() - start >= FRAME_UPLOAD_MS))) break;
                bytes += entry.bitmap.width * entry.bitmap.height * 4;
                upload(entry, now);
            }
            decodeNext();
            return ready.size > 0;
        },

        cancel(ids, length) {
            for (let i = 0; i < length; i++) cancelOne(ids[i]);
            decodeNext();
        },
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
