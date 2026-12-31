// Test harness for service-worker.js: evaluates the classic worker script
// in a vm context with an in-memory CacheStorage, a scripted fetch, window
// clients and helpers that dispatch install / activate / fetch / message
// events and wait for what the worker hands to respondWith / waitUntil.
// Used by serviceWorkerRouting.test.js.

import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const SW_URL = new URL('../../service-worker.js', import.meta.url);
export const SW_SOURCE = readFileSync(SW_URL, 'utf8');

const keyOf = (request) => (typeof request === 'string' ? request : request.url);

/** One cache: entries by URL, every write recorded on the storage. */
class FakeCache {
    constructor(storage, name) {
        this.storage = storage;
        this.name = name;
        this.entries = new Map();
    }

    async match(request) {
        return this.entries.get(keyOf(request))?.clone();
    }

    async put(request, response) {
        this.storage.failPut?.(this.name, keyOf(request));
        this.storage.writes.push({ cache: this.name, url: keyOf(request) });
        this.entries.set(keyOf(request), response);
    }

    async keys() {
        return [...this.entries.keys()].map((url) => ({ url }));
    }

    async delete(request) {
        return this.entries.delete(keyOf(request));
    }
}

/** CacheStorage with the subset of the API the worker uses. */
export class FakeCacheStorage {
    constructor() {
        this.byName = new Map();
        this.writes = [];
        this.failPut = null;
    }

    async open(name) {
        if (!this.byName.has(name)) this.byName.set(name, new FakeCache(this, name));
        return this.byName.get(name);
    }

    async has(name) { return this.byName.has(name); }

    async delete(name) { return this.byName.delete(name); }

    async keys() { return [...this.byName.keys()]; }

    async match(request, options = {}) {
        const names = options.cacheName ? [options.cacheName] : [...this.byName.keys()];
        for (const name of names) {
            const hit = await this.byName.get(name)?.match(request);
            if (hit) return hit;
        }
        return undefined;
    }

    /** Seeds a cache with url -> body text. */
    async seed(name, entries) {
        const cache = await this.open(name);
        for (const [url, body] of Object.entries(entries)) cache.entries.set(url, new Response(body));
    }

    /** Body text of url in cache name, or undefined. */
    async text(name, url) {
        return (await this.byName.get(name)?.match(url))?.text();
    }
}

/**
 * One origin's state that several workers share: its CacheStorage, the
 * window clients (ids clients.matchAll() lists: a window shows up there
 * only once a test adds it, as in the browser once its document has
 * loaded), what the worker posted them, the clock (Date.now()) and the
 * registration's installing and waiting workers.
 */
export function newBrowser() {
    return {
        caches: new FakeCacheStorage(),
        windows: [],
        messages: [],
        clock: { now: 1_000_000 },
        registration: { installing: null, waiting: null },
    };
}

/**
 * Loads the worker for scope: the repository's source, or `source` (a
 * stamped worker from a publish). publishedAssets stands in for the list
 * the Release publish writes over the source's empty one (null keeps the
 * list as it is); `build` makes a source unique, so two workers of one
 * test get two CACHE_NAMEs. fetch answers the worker's network requests:
 * a function (request, init) => Response, rejecting for "offline".
 * browserCopy answers what it asks of the browser's own HTTP cache alone, the
 * same way; by default that holds nothing.
 * `browser` (newBrowser()) is shared with other workers; without it the
 * worker gets its own, with `windows` open.
 */
export function loadWorker(scope, {
    publishedAssets = null, source = SW_SOURCE, build = null,
    fetch = () => Promise.reject(new TypeError('offline')),
    browserCopy = () => Promise.reject(new TypeError('not cached')), windows = [], browser = null,
} = {}) {
    // Coverage counts the run as service-worker.js, by offsets into the
    // file: a stand-in keeps the length of what it replaces and reads the
    // test's value from a global.
    const globals = {};
    let src = source;
    const standIn = (name, original, value) => {
        const declaration = `const ${name} = ${original};`;
        if (!src.includes(declaration)) throw new Error(`the worker has no "${declaration}"`);
        src = src.replace(declaration, `const ${name} = ${`$${name[0]}`.padEnd(original.length)};`);
        globals[`$${name[0]}`] = value;
    };
    if (publishedAssets !== null) standIn('PUBLISHED_ASSETS', '[]', publishedAssets);
    if (build !== null) standIn('CACHE_NAME', "'ona-plotter-dev'", `ona-plotter-${build}`);
    const shared = browser ?? newBrowser();
    if (browser === null) shared.windows = windows;
    const listeners = {};
    const timers = [];
    const worker = {
        fetchCalls: [],
        skipWaitingCalls: 0,
        claimCalls: 0,
        browser: shared,
        get windows() { return shared.windows; },
        timers,
    };
    const fetchSpy = async (request, init) => {
        if (init?.cache === 'only-if-cached') {
            if (init.mode !== 'same-origin') throw new TypeError('only-if-cached needs the mode same-origin');
            return browserCopy(request, init);
        }
        worker.fetchCalls.push({ url: keyOf(request), init, cache: init?.cache ?? request.cache });
        return worker.fetchImpl(request, init);
    };
    worker.fetchImpl = fetch;
    const caches = shared.caches;
    // Date.now() reads the shared clock; everything else is the real Date.
    const Clock = class extends Date { static now() { return shared.clock.now; } };
    const context = {
        ...globals,
        URL, Request, Response, Headers, AbortController, DOMException, console, Date: Clock,
        fetch: fetchSpy,
        caches,
        // Timers fire only when a test calls fireTimers(): the worker's
        // timeouts are under test control, never wall-clock.
        setTimeout: (fn, ms) => { timers.push({ fn, ms }); return timers.length; },
        clearTimeout: (id) => { timers[id - 1] = null; },
        self: {
            registration: Object.assign(shared.registration, { scope }),
            location: new URL('service-worker.js', scope),
            addEventListener: (type, fn) => { listeners[type] = fn; },
            skipWaiting: () => { worker.skipWaitingCalls++; return Promise.resolve(); },
            clients: {
                claim: () => { worker.claimCalls++; return Promise.resolve(); },
                // Without the option it lists only the windows this worker
                // controls, as none is that a worker installs or activates for.
                matchAll: async ({ includeUncontrolled = false } = {}) => (includeUncontrolled ? shared.windows : []).map((id) => ({
                    id, type: 'window', url: `${scope}map`,
                    postMessage: (message) => shared.messages.push({ to: id, message }),
                })),
            },
        },
    };
    vm.createContext(context);
    vm.runInContext(src, context, source === SW_SOURCE ? { filename: SW_URL.href } : {});
    return Object.assign(worker, {
        context, caches, listeners, routeFor: context.routeFor, scopePath: new URL(scope).pathname,
        // Top-level consts live in the script scope, not on the global.
        constant: (name) => vm.runInContext(name, context),
        /** Fires the timers of at most `ms`. */
        fireTimers(ms = Infinity) {
            timers.forEach((timer, i) => {
                if (!timer || timer.ms > ms) return;
                timers[i] = null;
                timer.fn();
            });
        },
    });
}

/** Dispatches an extendable event; resolves once every waitUntil promise
 *  settles, rejecting with the first failure. */
export async function dispatch(worker, type, fields = {}) {
    const waits = [];
    worker.listeners[type]?.({ ...fields, waitUntil: (p) => waits.push(p) });
    await Promise.all(waits);
}

/** Dispatches a fetch event for url (relative to the worker's scope or
 *  absolute). `answer` is what the worker handed to respondWith, null when it
 *  left the request to the browser; `done` settles with its waitUntil
 *  promises. */
export function startFetchEvent(worker, url,
    { method = 'GET', mode = 'cors', clientId = '', resultingClientId = '', signal, cache } = {}) {
    let answer = null;
    const waits = [];
    const request = { url: new URL(url, worker.context.self.registration.scope).toString(), method, mode, signal, cache };
    worker.listeners.fetch({
        request, clientId, resultingClientId,
        respondWith: (p) => { answer = p; },
        waitUntil: (p) => waits.push(p),
    });
    return { answer, done: Promise.all(waits) };
}

/** The answer to a fetch event (startFetchEvent) whose work is done. */
export async function fetchEvent(worker, url, options) {
    const { answer, done } = startFetchEvent(worker, url, options);
    const response = await answer;
    await done;
    return response;
}
