// The tile loader: fetches the tiles C# requests (MapFrame) and replies. An
// image it decodes off the main thread with createImageBitmap and uploads
// into the tile pool (glTilePool.js) as the layer of its request id; a tile
// of a source of data (SOURCE_BYTES) it hands to C# as it came. JS decides
// nothing about which tiles: it builds the URL from the source's template and
// z/x/y and reports what happened.
//
//   request  [id, source, z, x, y] records, fetched in the order they
//            come, at most MAX_FETCHES per origin at a time; the others
//            queue. Every fetch has an AbortController and a
//            FETCH_TIMEOUT_MS timer, both from when it is issued, so a
//            tile does not time out in the queue. The timer's expiry
//            aborts the fetch and replies failed with status 0; a source
//            it does not know (C# added none, or removed it) fails with
//            status 0 on a later task, never inside the call;
//   decode   an image that does not decode (damaged, empty, or no memory for
//            it) fails as TILE_UNUSABLE. The next request for its URL is
//            fetched with cache 'reload': the service worker and the browser
//            would answer with the copy they keep, also after asking the
//            server, which only says that it has not changed. Only that one
//            request: the kept copy may be good, and without the server it
//            is all there is;
//   upload   a burst of tiles (a warm cache) must not stall a gesture, so
//            decoded tiles queue and each frame uploads a few of them;
//   bytes    a file of data is held until C# takes it (takeBytes), which it
//            is told to in the reply; one over MAX_TILE_BYTES is dropped and
//            fails as TILE_UNUSABLE;
//   cancel   aborts, drops the tile from either queue or its file, replies
//            nothing;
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

/** What a source's tiles are (C#'s TileSourceKind). */
export const SOURCE_TEXTURE = 0;
export const SOURCE_BYTES = 1;

/** The largest file of data handed over (C#'s DecodeLimits.MaxBytes). */
export const MAX_TILE_BYTES = 8388608;
/** The status of a tile that came and is no use (C#'s TileReply.Unusable). */
export const TILE_UNUSABLE = -1;

/** Fetches under way at a time per origin, so a server that hangs does not
 *  keep another's tiles waiting. */
export const MAX_FETCHES = 24;

/** Damaged images remembered at a time, more than a view has. C# does not say
 *  which it still wants, and one forgotten costs only another look at its
 *  stored copy. */
export const MAX_DAMAGED = 512;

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
    return template.split(TOKEN);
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
        }
        url += parts[i + 1];
    }
    return url;
}

// The scheme and host of a template; '' for one relative to the page.
const ORIGIN = /^(?:[a-z][a-z0-9+.-]*:)?\/\/[^/?#]*/i;

const ignore = () => {};

// Lets the connection go without reading the rest of the answer.
function dropBody(response) {
    response.body?.cancel().catch(ignore);
}

/**
 * deps: {
 *   fetch(url, init) -> Promise<Response>, decode(blob) -> Promise<ImageBitmap>,
 *   upload(id, bitmap) -> page | null (no context), release(id),
 *   onReady() (a tile waits for uploadReady),
 *   onLoaded(id, w, h, page, now), onBytes(id, length, now),
 *   onFailed(id, status, now), now() -> ms,
 *   setTimeout(fn, ms, id) -> handle, clearTimeout(handle)
 * }
 */
export function createTileLoader(deps) {
    // source -> { parts, lane, kind }, and origin -> lane: the fetches under
    // way there and the entries that wait for one, in the order they came.
    const sources = new Map();
    const lanes = new Map();
    // Every request not yet answered, the queued ones included, and those
    // whose file C# has not taken yet.
    const inflight = new Map();
    const resident = new Set();
    // Entries whose file waits to be decoded, and whose bitmap waits to be
    // uploaded, in the order they came.
    const fetched = new Set();
    const ready = new Set();
    let decoded = 0;
    // The URLs of images that did not decode, until the next request for them.
    const damaged = new Set();

    function laneOf(template) {
        const origin = ORIGIN.exec(template)?.[0].toLowerCase() ?? '';
        let lane = lanes.get(origin);
        if (!lane) lanes.set(origin, lane = { fetching: 0, queue: new Set() });
        return lane;
    }

    function fetchNext(lane) {
        for (const entry of lane.queue) {
            if (lane.fetching >= MAX_FETCHES) return;
            lane.queue.delete(entry);
            lane.fetching++;
            entry.fetching = true;
            entry.ctrl = new AbortController();
            entry.timer = deps.setTimeout(onTimeout, FETCH_TIMEOUT_MS, entry.id);
            entry.url = tileUrl(entry.parts, entry.z, entry.x, entry.y);
            load(entry);
        }
    }

    // The fetch is over, whatever its end; a no-op after the first call.
    // The caller starts the next one (fetchNext).
    function endFetch(entry) {
        if (!entry.fetching) return;
        entry.fetching = false;
        entry.lane.fetching--;
        deps.clearTimeout(entry.timer);
    }

    function onTimeout(id) {
        const entry = inflight.get(id);
        entry.ctrl.abort();
        fail(entry, 0);
    }

    function fail(entry, status) {
        if (inflight.get(entry.id) !== entry) return;
        inflight.delete(entry.id);
        endFetch(entry);
        deps.onFailed(entry.id, status, deps.now());
        fetchNext(entry.lane);
    }

    // An unknown source: the reply goes out on its own task, as a fetch's
    // would, so C# never hears of a tile inside the call that asked.
    function onUnknown(id) {
        inflight.delete(id);
        deps.onFailed(id, 0, deps.now());
    }

    async function load(entry) {
        try {
            const response = await deps.fetch(entry.url, {
                cache: damaged.delete(entry.url) ? 'reload' : 'default',
                signal: entry.ctrl.signal,
                mode: 'cors',
                credentials: 'same-origin',
                referrerPolicy: 'strict-origin-when-cross-origin',
            });
            // The service worker's own answer for a fetch that never
            // reached the network: no server spoke, so it is status 0
            // (offline), not the 504 it carries.
            const offline = response.headers.get(OFFLINE_HEADER) === '1';
            if (offline || !response.ok) {
                dropBody(response);
                fail(entry, offline ? 0 : response.status);
                return;
            }
            const isData = entry.kind === SOURCE_BYTES;
            // The length on the wire, less than the file's when compressed:
            // the file itself is checked too.
            if (isData && Number(response.headers.get('content-length')) > MAX_TILE_BYTES) {
                dropBody(response);
                fail(entry, TILE_UNUSABLE);
                return;
            }
            const file = isData ? await response.arrayBuffer() : await response.blob();
            if (inflight.get(entry.id) !== entry) return;
            if (isData && file.byteLength > MAX_TILE_BYTES) {
                fail(entry, TILE_UNUSABLE);
                return;
            }
            endFetch(entry);
            entry.file = file;
            if (!isData) fetched.add(entry);
        } catch {
            fail(entry, 0);
            return;
        }
        fetchNext(entry.lane);
        if (entry.kind === SOURCE_BYTES) deps.onBytes(entry.id, entry.file.byteLength, deps.now());
        else decodeNext();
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
            damaged.add(entry.url);
            if (damaged.size > MAX_DAMAGED) damaged.delete(damaged.values().next().value);
            // Not status 0: the server answered.
            fail(entry, TILE_UNUSABLE);
        }
        entry.file = null;
        if (inflight.get(entry.id) === entry) {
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

    // Starts no other fetch: the next one may be cancelled in the same call.
    function cancelOne(id) {
        const entry = inflight.get(id);
        if (!entry) return;
        inflight.delete(id);
        if (entry.lane === null) deps.clearTimeout(entry.timer);
        else entry.lane.queue.delete(entry);
        endFetch(entry);
        entry.ctrl?.abort();
        fetched.delete(entry);
        if (entry.bitmap !== null) closeReady(entry);
    }

    function freeOne(id) {
        if (!resident.delete(id)) return;
        deps.release(id);
    }

    return {
        // How many tiles are asked for and held (tests).
        get inflight() { return inflight.size; },
        get resident() { return resident.size; },
        holds(id) { return resident.has(id); },

        addSource(source, template, kind) { sources.set(source, { parts: compileTemplate(template), lane: laneOf(template), kind }); },
        removeSource(source) { sources.delete(source); },

        /** `records` is an Int32Array of [id, source, z, x, y] records. */
        request(records, length) {
            for (let i = 0; i + 5 <= length; i += 5) {
                const id = records[i];
                if (inflight.has(id)) continue;
                const source = sources.get(records[i + 1]);
                const entry = {
                    id, z: records[i + 2], x: records[i + 3], y: records[i + 4],
                    parts: source?.parts ?? null, lane: source?.lane ?? null, kind: source?.kind ?? SOURCE_TEXTURE,
                    url: '', fetching: false, ctrl: null, timer: 0, file: null, bitmap: null,
                };
                inflight.set(id, entry);
                if (entry.lane === null) {
                    entry.timer = deps.setTimeout(onUnknown, 0, id);
                    continue;
                }
                entry.lane.queue.add(entry);
                fetchNext(entry.lane);
            }
        },

        /** Copies the file of a tile of data into `view` (a MemoryView of a
         *  Span<byte>) and lets it go; false, with nothing copied, for a tile
         *  it holds no file of and for a view of another length. */
        takeBytes(id, view) {
            const entry = inflight.get(id);
            if (!entry || entry.kind !== SOURCE_BYTES || entry.file === null) return false;
            inflight.delete(id);
            if (view.length !== entry.file.byteLength) return false;
            view.set(new Uint8Array(entry.file));
            return true;
        },

        /** Uploads tiles from the queue and replies loaded at `now`, up to
         *  one frame's share, or `all` of them; false once none wait. */
        uploadReady(now, all = false) {
            const start = deps.now();
            let bytes = 0;
            for (const entry of ready) {
                bytes += entry.bitmap.width * entry.bitmap.height * 4;
                upload(entry, now);
                if (!all && (bytes >= FRAME_UPLOAD_BYTES || deps.now() - start >= FRAME_UPLOAD_MS)) break;
            }
            decodeNext();
            return ready.size > 0;
        },

        cancel(ids, length) {
            for (let i = 0; i < length; i++) cancelOne(ids[i]);
            for (const lane of lanes.values()) fetchNext(lane);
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
            sources.clear();
        },
    };
}
