// Asks again for the tiles a Leaflet layer is missing. Leaflet itself asks
// for a tile once: one that failed while the device slept or the link was
// down leaves a hole until it is panned well out of view and back.
//
// Every tile the layer holds and that isn't loaded is asked for again when
// the page shows, when the browser is back online, and after waits of its
// own that start at FIRST_WAIT_MS and double up to LONGEST_WAIT_MS: no event
// tells that a server or an access point is back. While the page is hidden
// nothing is asked for.
//
//   an outage of 1 min from 12:00:00: asked at :05, :15, :35, 12:01:15
//
// A request into a dead link can hang for minutes, the first one too. It is
// dropped for a new one by those events, which can't tell it from one that
// is only slow, and at the end of a wait of HUNG_AFTER_MS or longer.
//
//   asked at 12:00:00, no answer: dropped and asked anew at 12:01:15
//
// An <img> doesn't tell why it failed, so a tile the server doesn't have is
// asked for again too, in the end once every LONGEST_WAIT_MS.
//
// Pinned by tileRetry.test.js.

export const FIRST_WAIT_MS = 5_000;
export const LONGEST_WAIT_MS = 240_000;
export const HUNG_AFTER_MS = 30_000;
/** The query parameter that makes a retry's URL a new one. The service
 *  worker leaves it out of the tile's key in the cache, so it comes last. */
export const RETRY_PARAM = 'ona-retry';

/** So many retries with {@link RETRY_PARAM} that fail in a row are followed by
 *  one without it: a server may refuse a query it doesn't know. */
const REFUSED_LIMIT = 3;

/** So long a URL counts as hung after its last request did. A request that
 *  was only slow is flagged too, and the connection of one that did hang is
 *  gone by then. */
export const HUNG_KEPT_MS = 600_000;

/** The URLs a request has hung under, the latest last: when, and the number
 *  of the last retry of any image for it. The next image would wait for one
 *  of those requests too (see {@link asker}). On globalThis: the Release
 *  bundle has a copy of this module of its own. */
const hungUrls = (globalThis.__onaHungTileUrls ??= new Map());

function hungAt(url) {
    const hung = hungUrls.get(url);
    return hung && Date.now() - hung.at < HUNG_KEPT_MS ? hung : undefined;
}

function markHung(url, retry) {
    const now = Date.now();
    hungUrls.delete(url);
    hungUrls.set(url, { at: now, retry });
    for (const [old, { at }] of hungUrls) {
        if (now - at < HUNG_KEPT_MS) break;
        hungUrls.delete(old);
    }
}

/**
 * Asks for an image again and again.
 *
 * WebKit sends nothing for the URL of an image that failed, and has an image
 * wait for a request that hangs under its URL, also after nothing else does
 * and when the image is a new one. So every retry has a URL of its own. A
 * fragment is enough after a failure, and no server sees it. It is not enough
 * for one that hung: from then on the URLs differ in {@link RETRY_PARAM},
 * until one without it loads.
 * @param {HTMLImageElement} img
 * @param {string} url
 * @returns {(anew: boolean, stuck?: boolean) => void}  asks unless the last
 *     request is still on its way; if `anew`, that one is dropped, and counts
 *     as hung unless it is `stuck`: just sent for a URL known to hang
 */
export function asker(img, url) {
    let retry = 0;
    let refused = 0;
    let withParam = false;
    img.addEventListener('load', () => {
        if (img.src === url || img.src.startsWith(`${url}#`)) hungUrls.delete(url);
    });
    return (anew, stuck = false) => {
        // The numbers go on from another image's: its URLs may be stuck too.
        retry = Math.max(retry, hungAt(url)?.retry ?? 0);
        if (!img.complete) {
            if (!anew) return;
            if (!stuck) markHung(url, retry);
            refused = 0;
        } else {
            refused = withParam ? refused + 1 : 0;
        }
        retry++;
        const hung = hungAt(url);
        if (hung) hung.retry = retry;
        withParam = hung !== undefined && refused < REFUSED_LIMIT;
        // Listeners (Leaflet's load and error) stay on the element.
        img.src = withParam
            ? `${url}${url.includes('?') ? '&' : '?'}${RETRY_PARAM}=${retry}`
            : `${url}#${retry}`;
    };
}

/**
 * What a layer is missing, asked for again and again while the layer is on a
 * map and the page shows. Call it before the layer is added.
 * @param {object} layer  an L.TileLayer
 * @returns {{ add: (key: object, ask: (anew: boolean) => void) => void,
 *             startOver: (key: object) => void, delete: (key: object) => void }}
 *   `ask` asks for what `key` stands for, like one of {@link asker};
 *   `startOver` starts its waits over
 */
export function retries(layer) {
    const missing = new Map();

    function schedule(entry) {
        clearTimeout(entry.timer);
        if (!document.hidden) entry.timer = setTimeout(onWaited, entry.wait, entry);
    }
    function onWaited(entry) {
        const anew = entry.wait >= HUNG_AFTER_MS;
        entry.wait = Math.min(2 * entry.wait, LONGEST_WAIT_MS);
        schedule(entry);
        entry.ask(anew);
    }
    function startOver(entry) {
        entry.wait = FIRST_WAIT_MS;
        schedule(entry);
    }
    function allStartOver() {
        for (const entry of missing.values()) startOver(entry);
    }
    function askNow() {
        allStartOver();
        for (const entry of missing.values()) entry.ask(true);
    }
    const onVisibility = () => (document.hidden ? allStartOver() : askNow());

    layer.on('add', () => {
        document.addEventListener('visibilitychange', onVisibility);
        window.addEventListener('online', askNow);
        allStartOver();
    });
    layer.on('remove', () => {
        document.removeEventListener('visibilitychange', onVisibility);
        window.removeEventListener('online', askNow);
        for (const entry of missing.values()) clearTimeout(entry.timer);
    });
    return {
        add(key, ask) {
            const entry = { ask, wait: FIRST_WAIT_MS, timer: null };
            missing.set(key, entry);
            schedule(entry);
        },
        startOver(key) {
            const entry = missing.get(key);
            if (entry) startOver(entry);
        },
        delete(key) {
            clearTimeout(missing.get(key)?.timer);
            missing.delete(key);
        },
    };
}

/**
 * Retries the tiles of `layer` that fail or hang. Call it before the layer
 * is added.
 * @param {object} layer  an L.TileLayer
 * @param {(ev: object, url: string) => void} [onFailed]  a tile failed for
 *     the first time; its retries that fail aren't told. `url` is the
 *     tile's, without what a retry adds to it
 * @param {object} [missing]  the layer's {@link retries}, if it has any
 * @returns {object} layer
 */
export function retryFailedTiles(layer, onFailed, missing = retries(layer)) {
    /** The URLs of the tiles that have not failed yet. */
    const urls = new WeakMap();
    const forget = (ev) => missing.delete(ev.tile);
    layer.on('tileloadstart', ({ tile }) => {
        urls.set(tile, tile.src);
        const ask = asker(tile, tile.src);
        missing.add(tile, ask);
        if (hungAt(tile.src) && !tile.complete) ask(true, true);
    });
    layer.on('tileerror', (ev) => {
        const url = urls.get(ev.tile);
        if (url === undefined) return;
        urls.delete(ev.tile);
        missing.startOver(ev.tile);
        onFailed?.(ev, url);
    });
    layer.on('tileload', forget);
    // Also told of every tile when the layer leaves the map.
    layer.on('tileunload', forget);
    layer.on('tileabort', forget);
    return layer;
}
