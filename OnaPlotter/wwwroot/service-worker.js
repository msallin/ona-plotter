// Service worker for the OnaPlotter PWA: serves the app from the build its
// window loaded, offline included, and keeps the chart tiles it has seen.

// The Release publish puts a stamp of the build's contents in place of
// "dev" (scripts/stamp-cache-name.mjs).
const CACHE_NAME = 'ona-plotter-dev';
const TILE_CACHE_NAME = 'ona-plotter-tiles-v1';
// Cap on the tile cache. Approx 5000 tiles * ~40 kB = 200 MB which
// is comfortable on iPad / desktop and fits one or two full route-
// planning sessions. Eviction is FIFO by insertion order
// (trimTileCache below deletes from the front of cache.keys()); no LRU
// promotion on hits, because re-putting a hit causes body-stream
// contention between the served response and the background re-put
// ("no single tile loads"). With a 5000 entry
// cap, FIFO is plenty for typical coastal / rivers use - the home
// anchorage tiles fall out only after several sessions of heavy
// route-planning elsewhere. Bump this number rather than switching
// to a separate offline-tiles feature.
const TILE_CACHE_MAX_ENTRIES = 5000;
// Use relative URLs so the worker works both at root and under a subpath
// (SignalK webapp serves at /signalk-onaplotter/).
const SCOPE = self.registration ? self.registration.scope : self.location.href;
// Path the app is served under: "/" standalone, "/signalk-onaplotter/"
// as a SignalK webapp. Route checks below are relative to it.
const SCOPE_PATH = new URL(SCOPE).pathname;
// Every published _framework/ file and js/ module, relative to SCOPE. The
// Release publish writes the list in place of the empty array
// (scripts/stamp-cache-name.mjs) and derives CACHE_NAME from these files,
// so the list and the cache name always ship together.
const PUBLISHED_ASSETS = [];
// A Debug build (`dotnet run`) ships the empty list. Its sources change on
// every save, so the worker caches and answers nothing but chart tiles.
const IS_PUBLISHED_BUILD = PUBLISHED_ASSETS.length > 0;
// One build's files. Only that build's install writes them into
// CACHE_NAME, and the worker answers them from CACHE_NAME alone, so a page
// never mixes two builds and an offline launch finds the whole build. A
// later build reaches the page only once its worker has taken over. The
// files named here are those outside _framework/ and js/, which
// PUBLISHED_ASSETS covers.
const APP_SHELL = [
    SCOPE,
    // The scoped component styles linked from index.html.
    new URL('OnaPlotter.styles.css', SCOPE).toString(),
    new URL('css/app.css', SCOPE).toString(),
    // Render-blocking stylesheet and the HUD font: without them an
    // offline first boot after install lays out unstyled.
    new URL('css/bootstrap/bootstrap.min.css', SCOPE).toString(),
    new URL('fonts/InterVariable.woff2', SCOPE).toString(),
    new URL('favicon.svg', SCOPE).toString(),
    new URL('manifest.json', SCOPE).toString(),
    // PNG icons for the iPad / iOS home-screen install path. The SVG
    // is still listed as a manifest icon (Android handles SVG fine)
    // but Safari needs the rasterised versions for apple-touch-icon
    // and PWA splash; precache so the install flow works offline.
    new URL('apple-touch-icon-180.png', SCOPE).toString(),
    new URL('icon-192.png', SCOPE).toString(),
    new URL('icon-512.png', SCOPE).toString(),
    ...PUBLISHED_ASSETS.map((rel) => new URL(rel, SCOPE).toString())
];
// The deployment's configuration, which staging and the Docker host
// rewrite per deployment without a new build. It is not part of any
// build: fetched network-first and kept in a cache of its own. v2: the workers
// up to 0.13.1 store a network's sign-in page in v1, also while this one waits
// to take over.
const CONFIG_CACHE_NAME = 'ona-plotter-config-v2';
const CONFIG_URLS = [new URL('appsettings.json', SCOPE).toString()];
// The fingerprinted files an install that failed had fetched, for the next
// try: on a link that drops every few minutes the download still gets to its
// end. No window is ever served from it.
const PARTIAL_CACHE_NAME = 'ona-plotter-partial-v1';
// What the workers of this registration know about the build caches,
// persisted in one record that every worker reads fresh (two workers, the
// active and a waiting one, share it):
//   activated  every build cache whose worker has activated. Only these
//              are ever pruned, so the active worker never deletes the
//              cache of a build that is still installing or waiting.
//   windows    window id -> { build, recordedAt }: the build cache that
//              window's document came from, so a later worker still
//              serves a window opened under the previous build from that
//              build's cache.
const META_CACHE_NAME = 'ona-plotter-meta-v1';
const META_PATH = '__builds__';
const META_KEY = new URL(META_PATH, SCOPE).toString();
// Caches that outlive a build; every other cache is some build's.
const SHARED_CACHES = new Set([TILE_CACHE_NAME, CONFIG_CACHE_NAME, META_CACHE_NAME, PARTIAL_CACHE_NAME]);
// clients.matchAll() does not list a window until its document has
// loaded, so a window recorded at navigation is kept this long before its
// absence from the list counts as closed.
const WINDOW_RECORD_GRACE_MS = 60_000;

// No skipWaiting: a new build's worker waits until every window of the
// previous build has closed (the next launch), or until the helm taps
// "Update ready" and the page posts SKIP_WAITING and reloads. A worker that
// took over by itself would answer an open chart's next import from the
// new build; one that reloaded the page would do it unattended at the helm.
// The install first takes CACHE_NAME off the activated list: when the host
// rolls back to a build whose cache an old window still runs, the active
// worker must not prune that cache while this build waits to take over
// (activate puts it back).
self.addEventListener('install', (event) => {
    if (!IS_PUBLISHED_BUILD) return;
    event.waitUntil(updateMeta((meta) => { meta.activated = meta.activated.filter((k) => k !== CACHE_NAME); })
        .then(precacheBuild)
        .catch(reportInstallFailure));
});

self.addEventListener('message', (event) => {
    if (event.data?.type === 'SKIP_WAITING') self.skipWaiting();
    if (event.data?.type === 'DROP_TILES') dropTileRequests(event.source.id, event.data.before);
});

/** Tells every open window that this build's install failed (the
 *  Settings note shows it), then fails the install. */
async function reportInstallFailure(err) {
    try {
        const windows = await self.clients.matchAll({ type: 'window', includeUncontrolled: true });
        for (const w of windows) w.postMessage({ type: 'INSTALL_FAILED', reason: err?.name ?? 'Error' });
    } catch (_) { /* nobody to tell */ }
    throw err;
}

/** A cached response the build can serve as is: a redirected response
 *  cannot answer a navigation (its redirect mode is manual), so it is
 *  stored as a plain response with the same status, headers and body. */
const storable = (response) => (response.redirected ? new Response(response.body, response) : response);

// What the app's page holds and no sign-in page does: the script that boots it.
const PAGE_MARK = '_framework/blazor.webassembly.js';
// The start of a configuration file: an object, after comments, which .NET
// allows (a line ends with \n, \r\n or \r):
//   '{ "SignalK": ...', '// staging\n{ ...'  -> match
//   '<!DOCTYPE html>...', ''                  -> no match
const CONFIG_START = /^\s*(?:(?:\/\/[^\r\n]*[\r\n]|\/\*(?:[^*]|\*(?!\/))*\*\/)\s*)*\{/;

/** Whether the host answered with the app's file. A network's sign-in page
 *  comes as a redirect or as HTML with status 200; no way of hosting the app
 *  redirects its files, and none of them is HTML but the page. */
const isAppFile = (response) => response.ok && !response.redirected
    && !/^text\/html\b/i.test(response.headers.get('content-type') ?? '');
const isAppPage = async (response) => response.ok && (await response.clone().text()).includes(PAGE_MARK);
const isConfig = async (response) => response.ok && CONFIG_START.test(await response.clone().text());

/** Fills CACHE_NAME with APP_SHELL and the config cache with
 *  CONFIG_URLS. A fingerprinted file's bytes are fixed by its name, so
 *  a good copy (isAppFile) of an older build or of a try before
 *  (PARTIAL_CACHE_NAME) is copied over instead of fetched: a deploy
 *  downloads what changed (the app assembly, the bundle) rather than the
 *  whole runtime from the boat's server again.
 *  Everything else is fetched past the HTTP cache's heuristics
 *  (REVALIDATE); CACHE_NAME is not written until every fetch succeeded. Any
 *  failure (a 404, a dropped link, a sign-in page, QuotaExceededError) deletes the
 *  partial CACHE_NAME and rejects, so the previous worker and its
 *  complete cache stay in charge and a later check or navigation retries. A
 *  cache that existed before (a rollback to a build an open window still
 *  runs) is that window's and stays. */
async function precacheBuild() {
    const existed = await caches.has(CACHE_NAME);
    try {
        const partial = await caches.open(PARTIAL_CACHE_NAME);
        const shell = new Set(APP_SHELL);
        for (const { url } of await partial.keys()) if (!shell.has(url)) await partial.delete(url);
        const copies = [];
        const fingerprinted = APP_SHELL.filter((url) => isFingerprinted(new URL(url).pathname.slice(SCOPE_PATH.length)));
        const tries = await Promise.allSettled(fingerprinted.map(async (url) => {
            const held = await caches.match(url);
            if (held && isAppFile(held)) return copies.push([url, held]);
            // A body that breaks off is not stored.
            await partial.put(url, await fetchGood(url, isAppFile));
            return copies.push([url, await partial.match(url)]);
        }));
        // Only now that the others have ended, for what they got is kept.
        const failed = tries.find((t) => t.status === 'rejected');
        if (failed) throw failed.reason;
        // After those, as a try that fails keeps none of these.
        const fetched = await Promise.all(APP_SHELL.filter((url) => !fingerprinted.includes(url))
            .map(async (url) => [url, await fetchGood(url, url === SCOPE ? isAppPage : isAppFile)]));
        const config = await Promise.all(CONFIG_URLS.map(async (url) => [url, await fetchGood(url, isConfig)]));
        const cache = await caches.open(CACHE_NAME);
        // First what may still be on its way, while the partial cache is whole.
        for (const [url, response] of fetched) await cache.put(url, storable(response));
        for (const [url, response] of copies) {
            await cache.put(url, response);
            // One by one: the device need not hold the build twice.
            await partial.delete(url);
        }
        const configCache = await caches.open(CONFIG_CACHE_NAME);
        for (const [url, response] of config) await configCache.put(url, storable(response));
        await caches.delete(PARTIAL_CACHE_NAME);
    } catch (err) {
        if (!existed) await caches.delete(CACHE_NAME);
        if (err?.name === 'QuotaExceededError') await caches.delete(PARTIAL_CACHE_NAME);
        throw err;
    }
}

/** The host's answer for url, fetched with REVALIDATE; throws unless it
 *  passes isGood (isAppFile, isAppPage or isConfig). */
async function fetchGood(url, isGood) {
    const response = await fetch(revalidating(url));
    if (!await isGood(response)) throw new TypeError(`precache: ${response.status} for ${url}, or not the app's file`);
    return response;
}

// A navigation that finds this worker's build cache gone (the browser
// evicted it) precaches the build again, at most once per worker: a repair
// that fails (storage still full, the host gone) is not repeated on every
// page load. Only while the host still serves this very build (its worker
// carries this CACHE_NAME) and no newer worker is installing or waiting:
// otherwise the host's files are another build's, and the repair would
// fail on this build's fingerprinted files or, worse, mix two builds.
let repairTried = false;
async function repairBuildCache() {
    if (repairTried || self.registration?.installing || self.registration?.waiting) return;
    repairTried = true;
    try {
        const hostWorker = await fetchFromHost(new URL('service-worker.js', SCOPE).toString(), MISS_TIMEOUT_MS);
        if (!hostWorker.ok || !(await hostWorker.text()).includes(`'${CACHE_NAME}'`)) return;
        await precacheBuild();
    } catch (_) { /* offline, or storage still full: the next worker tries again */ }
}

// No clients.claim(): a window keeps the worker (and build) it loaded
// under until it navigates.
self.addEventListener('activate', (event) => {
    event.waitUntil(updateMeta((meta) => {
        if (!meta.activated.includes(CACHE_NAME)) meta.activated.push(CACHE_NAME);
    }).then(() => pruneBuildCaches({ dropUnrecorded: true })));
});

async function loadMeta() {
    try {
        const stored = await caches.match(META_KEY, { cacheName: META_CACHE_NAME });
        if (stored) {
            const meta = await stored.json();
            return { activated: meta.activated ?? [], windows: new Map(meta.windows ?? []) };
        }
    } catch (_) { /* unreadable: no build is known to be prunable */ }
    return { activated: [], windows: new Map() };
}

// Every read-change-write of the record goes through this chain, so two
// navigations of one worker cannot lose each other's window. Two workers
// (the active one and one activating) can still overlap around an
// activation; the loser's window then has no record, which keeps every old
// cache until it closes and serves it from the newest build.
let metaChain = Promise.resolve();

/** Reads the record, applies change, writes it back, in turn with every
 *  other change by this worker. */
function updateMeta(change) {
    const next = metaChain.then(() => applyMetaChange(change));
    metaChain = next.catch(() => {});
    return next;
}

async function applyMetaChange(change) {
    const meta = await loadMeta();
    change(meta);
    try {
        const cache = await caches.open(META_CACHE_NAME);
        await cache.put(META_KEY, new Response(JSON.stringify({
            activated: meta.activated, windows: [...meta.windows],
        })));
    } catch (_) { /* best-effort: an unrecorded window keeps old caches alive */ }
    return meta;
}

/** Records that the window clientId runs this worker's build. */
async function recordClientBuild(clientId) {
    if (!clientId) return;
    await updateMeta((meta) => meta.windows.set(clientId, { build: CACHE_NAME, recordedAt: Date.now() }));
}

// Window id -> build, as read once: a window's build never changes.
const windowBuilds = new Map();

/** The build cache that answers the window clientId: the build its
 *  document came from while that cache exists, else this worker's. */
async function buildFor(clientId) {
    if (!clientId) return CACHE_NAME;
    if (!windowBuilds.has(clientId)) {
        windowBuilds.set(clientId, (await loadMeta()).windows.get(clientId)?.build ?? CACHE_NAME);
    }
    const build = windowBuilds.get(clientId);
    if (build !== CACHE_NAME && await caches.has(build)) return build;
    return CACHE_NAME;
}

/**
 * Deletes every activated build's cache that no open window runs. A
 * window recorded less than WINDOW_RECORD_GRACE_MS ago counts as open
 * even if clients.matchAll() does not list it yet. An open window with no
 * record may run any older build, so nothing is deleted while one is
 * open. With dropUnrecorded (on activate, and only while no newer worker
 * is installing or waiting), Ona caches no worker ever recorded (left by
 * a worker that kept no record) go too. Runs on activate and after each
 * page load, so a cache goes once the last window of its build has closed.
 */
async function pruneBuildCaches({ dropUnrecorded = false } = {}) {
    // Only this app's windows: other same-origin windows (the Signal K
    // admin UI, another webapp) run none of its builds.
    const windows = (await self.clients.matchAll({ type: 'window', includeUncontrolled: true }))
        .filter((c) => c.url.startsWith(SCOPE));
    const open = new Set(windows.map((c) => c.id));
    const now = Date.now();
    const meta = await updateMeta((m) => {
        for (const [id, rec] of [...m.windows]) {
            if (!open.has(id) && now - (rec.recordedAt ?? 0) > WINDOW_RECORD_GRACE_MS) m.windows.delete(id);
        }
    });
    if (windows.some((c) => !meta.windows.has(c.id))) return;
    const inUse = new Set([...meta.windows.values()].map((rec) => rec.build));
    const newerPending = self.registration?.installing || self.registration?.waiting;
    const keys = await caches.keys();
    // Only Ona's own caches: other webapps on the same origin keep theirs.
    const doomed = keys.filter((k) => k.startsWith('ona-plotter-') && k !== CACHE_NAME
        && !SHARED_CACHES.has(k) && !inUse.has(k)
        && (meta.activated.includes(k) || (dropUnrecorded && !newerPending)));
    await Promise.all(doomed.map((k) => caches.delete(k)));
    if (doomed.length > 0) {
        await updateMeta((m) => { m.activated = m.activated.filter((k) => !doomed.includes(k)); });
    }
}

// The header on every response this worker makes up because the network
// (or the cache layer) failed. Such a response has status 504, but no
// server sent it: the chart's tile loader (js/gl/glTiles.js
// OFFLINE_HEADER) reads the header and reports the tile as status 0, so
// the engine counts the origin as unreachable rather than as a server
// that answers.
const OFFLINE_HEADER = 'X-Ona-Offline';

/** A synthetic 504 for a request the network did not answer. */
function offlineResponse(statusText) {
    return new Response('', { status: 504, statusText, headers: { [OFFLINE_HEADER]: '1' } });
}

// Cache-first for tile URLs. Wraps the inner cache-then-fetch logic
// in a top-level try/catch that always returns *some* Response, so
// the respondWith() promise never rejects. A bare rejection is what
// Firefox surfaces as "ServiceWorker intercepted the request and
// encountered an unexpected error" - the cause is hard to pin
// (Cache-API quota, transient IndexedDB corruption, body-clone on a
// partial 206, ...) but the effect is uniform and so is the mitigation:
// any exception path, however unlikely, falls back to a 504 placeholder.
async function tileCacheFirst(request, clientId) {
    const asked = { clientId, at: Date.now(), controller: new AbortController(), timeoutId: 0 };
    tileRequests.add(asked);
    // For a browser that does tell the worker: a pan frees its connections.
    request.signal?.addEventListener('abort', () => asked.controller.abort());
    try {
        return await tileCacheFirstInner(request, asked);
    } catch (_) {
        // Last-resort fallback: a 504 placeholder rather than the
        // generic Firefox SW-intercept error in the console. This branch
        // should be unreachable - the inner function has its own per-step
        // guards - but the outer net is what guarantees respondWith()
        // never rejects.
        endTileRequest(asked);
        return offlineResponse('Tile error');
    }
}

// Module-scoped cache reference. caches.open() is fast on a hot disk
// but each call still spins up a transaction; on a Pi-class device
// the per-request open shows up in flame-graphs for tile-heavy
// workloads. Cache the resolved Cache object after first open and
// reuse for subsequent requests. The Cache object stays valid across
// the SW's lifetime; if it's ever invalidated (extremely unusual),
// the caller's try/catch falls through to the network path.
let tileCacheRef = null;
async function getTileCache() {
    if (tileCacheRef) return tileCacheRef;
    tileCacheRef = await caches.open(TILE_CACHE_NAME);
    return tileCacheRef;
}

// Entry count of the tile cache, tracked in memory so a put doesn't
// need a cache.keys() walk (up to 5000 Request objects) to know whether
// the cap is reached. null until the first put seeds it with one walk;
// after that the cache is only enumerated when the count passes the
// cap. A trim evicts down to TILE_CACHE_MAX_ENTRIES - TILE_TRIM_BATCH so
// the next few hundred puts don't each trigger another walk. Puts that
// replace an existing entry over-count slightly; the next walk resets
// the count to the real size.
const TILE_TRIM_BATCH = 250;
let tileCount = null;
let trimInFlight = false;

// A page that drops a tile request (js/gl/glTiles.js) doesn't end the
// worker's: Chromium tells the worker nothing. In a dead link the worker's
// hangs on, makes the next one for the same URL wait, and six of them take
// every connection to the server, a reload's too. So the worker ends its
// own on DROP_TILES (index.html), and after TILE_TIMEOUT_MS when no event
// told that the link is back. A tile that is only slow gets longer than a
// page waits for it at first, so that the page finds it in the cache when
// it asks again (js/gl/glTiles.js FETCH_TIMEOUT_MS). Not in a browser that
// tells the worker: there the request ends with the page's. A second
// request for a URL doesn't tell that the first was given up: two charts
// can share tiles.
const TILE_TIMEOUT_MS = 90_000;

/** The tile requests that may be on their way. One leaves when it failed or
 *  the cache has all of it; any other's body can hang unseen, so it stays
 *  until its timeout (aborting an answered request does nothing). */
const tileRequests = new Set();

function endTileRequest(asked) {
    clearTimeout(asked.timeoutId);
    tileRequests.delete(asked);
}

/** Aborts what the page asked for before the time `before`. A message and
 *  the page's next requests can overtake each other, hence the time. One
 *  asked for in the future is from before the clock was set back. */
function dropTileRequests(clientId, before) {
    const now = Date.now();
    for (const { clientId: by, at, controller } of tileRequests) {
        if (by === clientId && (at < before || at > now)) controller.abort();
    }
}

async function tileCacheFirstInner(request, asked) {
    let cache = null;
    try {
        cache = await getTileCache();
        const cached = await cache.match(request);
        if (cached) {
            endTileRequest(asked);
            // Just serve the cached response. No LRU promotion via
            // cache.put(request, cached.clone()): in some browser
            // builds (Firefox in particular) the clone's body stream
            // and the served response share underlying state in a way
            // that the background put can lock, breaking every
            // subsequent tile read ("no single tile loads"). Pure-FIFO
            // eviction without promotion is good enough - with a
            // 5000-tile cap a home anchorage stays in the cache for
            // several sessions of normal use, and the alternative
            // (every-tile failure) is not a trade we'd accept.
            return cached;
        }
    } catch (_) {
        // Cache layer unavailable; degrade to a pure-network path
        // below. cache stays null, the put attempt is skipped.
    }

    asked.timeoutId = setTimeout(() => {
        asked.controller.abort();
        endTileRequest(asked);
    }, TILE_TIMEOUT_MS);
    let response;
    try {
        // Any option resets the referrer to the worker's own URL.
        response = await fetch(request, { signal: asked.controller.signal, referrer: request.referrer });
    } catch (_) {
        endTileRequest(asked);
        // Offline + no cache entry. Answer a harmless 504 rather than
        // hang.
        return offlineResponse('Offline');
    }

    // Best-effort cache write. cache.put rejects on partial-content
    // (206), no-store headers, quota exceeded, and a few other Response
    // shapes that the spec disallows. None of those should affect the
    // caller - swallow the rejection and just return the response.
    if (cache && response.ok) {
        try {
            const clone = response.clone();
            // Defensive: cache.put can throw synchronously on some
            // browser versions (Firefox under low-memory, Safari with
            // partial-storage quotas). The .catch chains the async
            // rejection; the try/catch traps the sync throw so the
            // outer respondWith path stays clean.
            try {
                cache.put(request, clone)
                    .then(() => {
                        endTileRequest(asked);
                        return maybeTrimTileCache(cache);
                    })
                    .catch(() => { /* put rejected; tile not cached, fine */ });
            } catch (_) { /* sync throw from cache.put */ }
        } catch (_) { /* clone() threw on a weird response body */ }
    }
    return response;
}

// Single-flight trim after a put (see tileCount).
async function maybeTrimTileCache(cache) {
    if (tileCount !== null) {
        tileCount++;
        if (tileCount <= TILE_CACHE_MAX_ENTRIES) return;
    }
    if (trimInFlight) return;
    trimInFlight = true;
    try {
        const keys = await cache.keys();
        let count = keys.length;
        if (count > TILE_CACHE_MAX_ENTRIES) {
            // Delete oldest in parallel (FIFO: Cache.keys() returns
            // insertion order per the spec). Promise.all rather than
            // sequential awaits: ~10x faster on a Pi-class device.
            const excess = count - (TILE_CACHE_MAX_ENTRIES - TILE_TRIM_BATCH);
            await Promise.all(keys.slice(0, excess).map((k) => cache.delete(k)));
            count -= excess;
        }
        tileCount = count;
    } catch (_) {
        // Trim is best-effort; the cap may be exceeded until the next
        // put triggers another attempt.
    } finally {
        trimInFlight = false;
    }
}

// Fingerprinted Blazor asset name: "<name>.<10-char base36 hash>.<ext>",
// e.g. "dotnet.native.l9w6gmu0b1.wasm" or "System.Runtime.x7k2p0q9ab.wasm".
// Unfingerprinted loaders ("blazor.webassembly.js") do not match.
const FINGERPRINTED_ASSET = /\.[a-z0-9]{10}\.[a-z]+$/;
// Release interop bundles (scripts/bundle-interop.mjs), flat in js/ and
// named by their content hash: "js/glInterop.7HD2KQ1M.js". Debug never has one.
const JS_BUNDLE = /^js\/[\w-]+\.[A-Z0-9]{8}\.js$/;

/** True for a file (path relative to the scope) whose name fixes its
 *  bytes, so any build's cached copy of it is this build's copy too. */
function isFingerprinted(rel) {
    return JS_BUNDLE.test(rel) || (rel.startsWith('_framework/') && FINGERPRINTED_ASSET.test(rel));
}

// Paths the Signal K server owns wherever the webapp is mounted: its API
// (/signalk), its admin endpoints (/skServer, e.g. loginStatus), plugin
// routes (/plugins) and the admin UI (/admin). Their answers are live
// server state, never a cached copy: an offline auth probe has to fail
// (the app then shows that it does not know) rather than report the
// last login it saw.
//   "/skServer/loginStatus", "/signalk", "/plugins/anchoralarm/x" -> match
//   "/signalk-onaplotter/js/a.js", "/skServerX"                   -> no match
const SERVER_PATH = /^\/(?:signalk|skServer|plugins|admin)(?:\/|$)/;
// A chart tile on the Signal K server. The tile templates in the server's
// chart list (ChartApi resolves them against the server origin) end in
// {z}/{x}/{y}, optionally with an image or vector-tile extension, under
// whichever path the chart provider mounts them:
//   "/signalk/chart-tiles/noaa/12/1/2.png"                    -> tile
//   "/signalk/v2/api/resources/charts/osm/5/16/10"             -> tile
//   "/plugins/signalk-charts-provider-simple/osm/5/16/10.png"  -> tile
//   "/plugins/anchoralarm/dropAnchor"                          -> not a tile
const TILE_PATH = /^\/(?:signalk|plugins)\/.+\/\d+\/\d+\/\d+(?:\.(?:png|jpe?g|webp|pbf|mvt))?$/;
// The deployment's configuration files Blazor reads at boot:
//   "appsettings.json", "appsettings.Production.json"
const CONFIG_FILE = /^appsettings(?:\.[\w-]+)?\.json$/;

/**
 * Which strategy serves a same-origin GET for pathname.
 *   'tiles'       chart tiles, cache-first in the tile cache
 *   'passthrough' not intercepted: the Signal K server's own paths
 *                 and anything outside the scope (another webapp, the
 *                 server root), which the browser fetches itself
 *   'navigate'    a page load anywhere under the scope (client routes
 *                 such as /map included): the build's index document
 *   'config'      appsettings*.json: network-first, config cache offline
 *   'build'       every other file under the scope: from the build
 *                 cache of the window that asks (buildFor); one the
 *                 build does not list (a query-string poll of
 *                 js/version.g.js) comes from the network, uncached
 * scopePath is the registration scope's path ("/" or "/signalk-onaplotter/");
 * mode is the request mode ('navigate' for a document load).
 * The Signal K paths are absolute because the server owns them
 * regardless of where the webapp is mounted; they are checked before the
 * scope so a root-scoped install (the Docker image) does not claim them.
 */
function routeFor(pathname, scopePath, mode) {
    if (TILE_PATH.test(pathname)) return 'tiles';
    if (SERVER_PATH.test(pathname)) return 'passthrough';
    if (!pathname.startsWith(scopePath)) return 'passthrough';
    if (mode === 'navigate') return 'navigate';
    if (CONFIG_FILE.test(pathname.slice(scopePath.length))) return 'config';
    return 'build';
}

self.addEventListener('fetch', (event) => {
    const { request } = event;
    const url = new URL(request.url);

    // Only handle GET requests for same-origin resources.
    // Cross-origin (OSM tiles, OpenSeaMap, MarineTraffic links) must pass
    // through untouched: the browser sends proper Referer headers that some servers
    // (like OSM) require per their usage policy. Intercepting them breaks those requests.
    if (request.method !== 'GET' || url.origin !== self.location.origin) {
        return;
    }

    const route = routeFor(url.pathname, SCOPE_PATH, request.mode);
    // Chart tiles served by signalk-charts-plugin. Cache-on-view so a
    // re-visit to a cove the user sailed through earlier works offline.
    // Separate cache from the build so it can be evicted independently
    // and capped by entry count. Cache-first: tiles never invalidate on
    // their own (charts don't change); the FIFO cap rolls in newer tiles
    // to displace stale ones over time.
    if (route === 'tiles') {
        event.respondWith(tileCacheFirst(request, event.clientId));
        return;
    }
    // The Signal K server's own paths and anything outside the scope go
    // straight to the network: nothing is cached (server state such as
    // the login status must never be answered from a cache), and an
    // intercept would only add a hop per request (the HUD polls several
    // endpoints) and turn a network error into a synthetic 504. A Debug
    // worker leaves the app's own files to the network as well.
    if (route === 'passthrough' || !IS_PUBLISHED_BUILD) return;
    switch (route) {
        // Document loads, including deep links to client routes: the
        // server answers every route under the scope with index.html,
        // which the build holds under the scope root. The new window runs
        // this worker's build from now on.
        case 'navigate':
            event.respondWith(serveDocument(request));
            event.waitUntil((async () => {
                if (!(await caches.has(CACHE_NAME))) await repairBuildCache();
                await recordClientBuild(event.resultingClientId);
                await pruneBuildCaches();
            })());
            return;
        case 'config':
            event.respondWith(configNetworkFirst(request));
            return;
        default:
            event.respondWith(buildFor(event.clientId)
                .then((build) => fromBuildOrNetwork(build, request, request)));
    }
});

// How long the worker waits for the host, headers and body together.
// The configuration is a few hundred bytes: a healthy LAN answers in
// milliseconds, so 2.5 s only ever expires on a host that is slow or
// gone. A file the build does not hold may be large (a cache the browser
// evicted), so its fetch gets far longer before the page sees a 504.
const CONFIG_TIMEOUT_MS = 2500;
const MISS_TIMEOUT_MS = 30000;
// After a fetch to the host fails or times out, later requests skip the
// network for this long and answer from the caches at once, so a boot on
// a dead host does not wait out one timeout after another. A request with
// cache 'no-store' (index.html's onaReloadWouldFail) asks the host anyway:
// it wants to know whether the host is back.
const HOST_RETRY_MS = 30000;
let hostUnreachableUntil = 0;

// Every request the worker makes for a file whose name outlives its
// bytes asks the server, never the browser's HTTP cache alone. A host
// that sends no Cache-Control (the Docker image's Kestrel sends only
// Last-Modified and an ETag) leaves the HTTP cache free to call a copy
// fresh for a tenth of its age, so an install could otherwise store the
// previous build's gl/glInterop.js, which re-exports a bundle the new
// build no longer has. 'no-cache' still revalidates (a 304 costs a header).
const REVALIDATE = 'no-cache';
const revalidating = (url) => new Request(url, { cache: REVALIDATE });

// Statuses whose Response must not carry a body.
const NULL_BODY_STATUS = new Set([101, 204, 205, 304]);

/** Fetches request from the host within ms, body included: the timer
 *  runs until the last byte, so a host that sends headers and then
 *  stalls cannot hang the page. Throws on a network error, a timeout,
 *  or, unless the request is a 'no-store' one, while the host counts as
 *  unreachable (HOST_RETRY_MS). */
async function fetchFromHost(request, ms) {
    if (request.cache !== 'no-store' && Date.now() < hostUnreachableUntil) throw new Error('host unreachable');
    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), ms);
    try {
        const response = await fetch(request, { signal: controller.signal, cache: REVALIDATE });
        // The host answered: a redirect the page follows itself is not a
        // dead host.
        hostUnreachableUntil = 0;
        if (response.type === 'opaqueredirect') return response;
        const body = NULL_BODY_STATUS.has(response.status) ? null : await response.arrayBuffer();
        // Rebuilt from the bytes read: same status and headers, without
        // the redirected flag a navigation would refuse.
        return new Response(body, response);
    } catch (err) {
        hostUnreachableUntil = Date.now() + HOST_RETRY_MS;
        throw err;
    } finally {
        clearTimeout(timeoutId);
    }
}

/** The copy of key in the build cache `build`; a file the build does not
 *  hold comes from the host, uncached (a build's cache is written only by
 *  its install). Resolves to a 504 when neither answers, so respondWith
 *  never rejects. */
async function fromBuildOrNetwork(build, key, request) {
    try {
        const cached = await caches.match(key, { cacheName: build });
        if (cached) return cached;
    } catch (_) { /* cache layer unavailable */ }
    try {
        return await fetchFromHost(request, MISS_TIMEOUT_MS);
    } catch (_) {
        return offlineResponse('Offline');
    }
}

/** The build's index document for a navigation. If the build cache has
 *  lost it, the navigation goes to the host unchanged, so redirects stay
 *  the browser's to follow; offline that is a 504. */
async function serveDocument(request) {
    try {
        const cached = await caches.match(SCOPE, { cacheName: CACHE_NAME });
        if (cached) return cached;
    } catch (_) { /* cache layer unavailable */ }
    try {
        return await fetch(request);
    } catch (_) {
        return offlineResponse('Offline');
    }
}

/** Network-first for the deployment's configuration, so an online boot
 *  reads what the host serves now; the config cache answers offline and in
 *  place of a network's sign-in page. */
async function configNetworkFirst(request) {
    try {
        const response = await fetchFromHost(request, CONFIG_TIMEOUT_MS);
        if (response.ok) {
            if (!await isConfig(response)) throw new TypeError('not a configuration');
            try {
                const cache = await caches.open(CONFIG_CACHE_NAME);
                await cache.put(request, response.clone());
            } catch (_) { /* best-effort; the previous copy stays */ }
        }
        return response;
    } catch (_) {
        try {
            const cached = await caches.match(request, { cacheName: CONFIG_CACHE_NAME });
            if (cached) return cached;
        } catch (_) { /* cache layer unavailable */ }
        return offlineResponse('Offline');
    }
}
