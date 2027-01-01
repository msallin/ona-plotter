// Tests for gl/glTiles.js: URL templates, the load path (fetch with the
// page's credentials rule, decode, an upload under the request id by a
// frame), a damaged image asked anew, the bounds of one frame's uploads and of the bitmaps held,
// unknown sources (a failure on a later task), cancel (abort, no reply, a
// decode that finishes later dropped), the fetch timeout (abort and
// status 0), the bound of fetches under way per origin and the queue
// behind it, HTTP failures (status, body cancelled, no Error), an image that
// does not decode, a failing upload, free, and reset on context loss; and
// tiles of data, held until C# takes them. Fetch, decode and timers are
// fakes the test resolves.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glTiles.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { memoryView } from './fakeWebGl2.mjs';
import {
    SOURCE_BYTES, MAX_TILE_BYTES, TILE_UNUSABLE, createTileLoader, compileTemplate, tileUrl, FETCH_TIMEOUT_MS, MAX_DECODED, FRAME_UPLOAD_BYTES, FRAME_UPLOAD_MS, MAX_DAMAGED, MAX_FETCHES, OFFLINE_HEADER,
} from '../gl/glTiles.js';

function deferred() {
    let resolve, reject;
    const promise = new Promise((res, rej) => { resolve = res; reject = rej; });
    return { promise, resolve, reject };
}

const flush = () => new Promise((r) => setImmediate(r));

// The pool page the fake upload reports.
const PAGE = { id: 4, layers: 64 };

function rig({ uploadThrows = false, uploadMs = 0, size = 256, noContext = false, decoding = null, decodable = () => true } = {}) {
    const fetches = [];
    const timers = new Map();
    let nextTimer = 1;
    const replies = [];
    const uploaded = [];
    const released = [];
    const closed = [];
    let now = 100;
    let decodes = 0;
    let frames = 0;
    const loader = createTileLoader({
        fetch: (url, init) => {
            const d = deferred();
            init.signal.addEventListener('abort', () => d.reject(new DOMException('aborted', 'AbortError')));
            // As a browser's, every response has headers.
            fetches.push({ url, init, ...d, resolve: (response) => d.resolve({ headers: new Headers(), ...response }) });
            return d.promise;
        },
        decode: async (file) => {
            decodes++;
            await decoding;
            if (!decodable(file)) throw new DOMException('The source image could not be decoded.', 'InvalidStateError');
            return { width: size, height: size, close() { closed.push(this); } };
        },
        upload: (id, bitmap) => {
            if (uploadThrows) throw new Error('out of memory');
            if (noContext) return null;
            now += uploadMs;
            uploaded.push([id, bitmap.width]);
            return PAGE;
        },
        release: (id) => released.push(id),
        onReady: () => { frames++; },
        onLoaded: (id, w, h, page, t) => replies.push(['loaded', id, w, h, page, t]),
        onBytes: (id, length, t) => replies.push(['bytes', id, length, t]),
        onFailed: (id, status, t) => replies.push(['failed', id, status, t]),
        now: () => now,
        setTimeout: (fn, ms, arg) => { const h = nextTimer++; timers.set(h, { fn, ms, arg }); return h; },
        clearTimeout: (h) => timers.delete(h),
    });
    loader.addSource(1, 'https://t.example/{z}/{x}/{y}.png');
    return {
        loader, fetches, timers, replies, uploaded, released, closed,
        get decodes() { return decodes; },
        get frames() { return frames; },
        setNow: (t) => { now = t; },
        /** Loads tiles 1..n of source 1 as far as the upload queue. */
        async loadTiles(n) {
            this.request(...Array.from({ length: n }, (_, i) => [i + 1, 1, 9, i, 0]));
            for (let done = 0; done < fetches.length;) {
                while (done < fetches.length) fetches[done++].resolve(this.ok());
                await flush();
            }
        },
        request: (...records) => loader.request(Int32Array.from(records.flat()), records.length * 5),
        ok: () => ({ ok: true, status: 200, blob: async () => ({}) }),
        fireTimers() {
            for (const [h, { fn, arg }] of [...timers]) { timers.delete(h); fn(arg); }
        },
    };
}

function failedResponse(status) {
    const body = { cancelled: 0, cancel() { this.cancelled++; return Promise.resolve(); } };
    return { ok: false, status, body, blob: () => { throw new Error('the body must not be read'); } };
}

test('templates: z/x/y, the TMS row, the first subdomain, no retina suffix', () => {
    assert.equal(tileUrl(compileTemplate('https://t/{z}/{x}/{y}.png'), 12, 2170, 1310), 'https://t/12/2170/1310.png');
    assert.equal(tileUrl(compileTemplate('/signalk/chart-tiles/c/{z}/{x}/{-y}'), 3, 1, 1), '/signalk/chart-tiles/c/3/1/6');
    assert.equal(tileUrl(compileTemplate('https://{s}.t/{z}/{x}/{y}{r}.png'), 1, 0, 1), 'https://a.t/1/0/1.png');
    assert.equal(tileUrl(compileTemplate('no-tokens'), 1, 2, 3), 'no-tokens');
});

test('a load uploads under the request id and replies once', async () => {
    const r = rig();
    r.request([41, 1, 12, 2170, 1310]);
    assert.equal(r.fetches[0].url, 'https://t.example/12/2170/1310.png');
    assert.equal(r.fetches[0].init.mode, 'cors');
    assert.equal(r.timers.get(1).ms, FETCH_TIMEOUT_MS);

    r.setNow(250);
    r.fetches[0].resolve(r.ok());
    await flush();
    assert.deepEqual(r.replies, [], 'the next frame uploads it');
    assert.equal(r.frames, 1);
    assert.equal(r.timers.size, 0, 'only the fetch has a timeout');

    assert.equal(r.loader.uploadReady(260), false);

    assert.deepEqual(r.replies, [['loaded', 41, 256, 256, PAGE, 260]]);
    assert.deepEqual(r.uploaded, [[41, 256]]);
    assert.ok(r.loader.holds(41));
    assert.equal(r.timers.size, 0);
    assert.equal(r.closed.length, 1);
    assert.equal(r.loader.inflight, 0);
});

test('tiles go out with same-origin credentials (the Ona server\'s login cookie, none for third parties), and say where from', () => {
    const r = rig();
    r.request([1, 1, 1, 0, 0]);
    assert.equal(r.fetches[0].init.credentials, 'same-origin');
    // Tile servers refuse a client that hides its origin.
    assert.equal(r.fetches[0].init.referrerPolicy, 'strict-origin-when-cross-origin');
});

test('a request for an unknown source fails with status 0 on a later task, never inside the call', () => {
    const r = rig();
    r.request([1, 9, 1, 0, 0]);
    assert.equal(r.fetches.length, 0);
    assert.deepEqual(r.replies, [], 'nothing re-enters C# during requestTiles');
    assert.equal(r.loader.inflight, 1);

    r.setNow(120);
    r.fireTimers();

    assert.deepEqual(r.replies, [['failed', 1, 0, 120]]);
    assert.equal(r.loader.inflight, 0);
});

test('a source taken away is unknown to the next request, while its tiles under way still load', async () => {
    const r = rig();
    r.request([1, 1, 5, 0, 0]);
    r.loader.removeSource(1);
    r.request([2, 1, 5, 1, 0]);
    assert.equal(r.fetches.length, 1);

    r.fetches[0].resolve(r.ok());
    await flush();
    r.loader.uploadReady(110);
    r.fireTimers();
    assert.deepEqual(r.replies.map((x) => x.slice(0, 2)), [['loaded', 1], ['failed', 2]]);
});

test('a cancelled unknown-source request replies nothing', () => {
    const r = rig();
    r.request([1, 9, 1, 0, 0]);
    r.loader.cancel(Int32Array.of(1, 77), 2); // and one it never heard of
    assert.equal(r.timers.size, 0);
    assert.equal(r.loader.inflight, 0);
    assert.deepEqual(r.replies, []);
});

test('an id already in flight is not fetched again', () => {
    const r = rig();
    r.request([2, 1, 1, 0, 0], [2, 1, 1, 0, 0]);
    assert.equal(r.fetches.length, 1);
});

test('cancel aborts, replies nothing, and drops a decode that completes afterwards', async () => {
    const decode = deferred();
    const r = rig({ decoding: decode.promise });
    r.request([7, 1, 5, 1, 1], [8, 1, 5, 2, 1]);
    r.fetches[1].resolve(r.ok());
    await flush();
    r.loader.cancel(Int32Array.of(7, 8), 2);
    decode.resolve();
    await flush();
    assert.equal(r.loader.uploadReady(110), false);

    assert.equal(r.fetches[0].init.signal.aborted, true);
    assert.deepEqual(r.replies, []);
    assert.ok(!r.loader.holds(8));
    assert.deepEqual(r.uploaded, []);
    assert.equal(r.closed.length, 1);
    assert.equal(r.timers.size, 0);
});

test('a decode that ends for a cancelled tile makes room for the next', async () => {
    const decode = deferred();
    const r = rig({ decoding: decode.promise });
    await r.loadTiles(MAX_DECODED + 1);
    r.loader.cancel(Int32Array.of(1), 1);
    assert.equal(r.decodes, MAX_DECODED);
    decode.resolve();
    await flush();
    assert.equal(r.decodes, MAX_DECODED + 1);
});

test('cancel and free take the ids given, not what else the reused array holds', async () => {
    const r = rig();
    await r.loadTiles(3);
    r.loader.cancel(Int32Array.of(1, 2), 1);
    r.loader.uploadReady(110);
    assert.deepEqual(r.uploaded.map(([id]) => id), [2, 3]);
    r.loader.free(Int32Array.of(2, 3), 1);
    assert.deepEqual(r.released, [2]);
});

test('a fetch past the timeout is aborted and replies status 0', async () => {
    const r = rig();
    r.request([3, 1, 5, 1, 1]);
    r.setNow(15_200);
    const { fn, arg } = r.timers.get(1);
    fn(arg);
    await flush();

    assert.equal(r.fetches[0].init.signal.aborted, true);
    assert.deepEqual(r.replies, [['failed', 3, 0, 15_200]]);
    // The aborted fetch's rejection does not reply a second time.
    assert.equal(r.replies.length, 1);
});

test('HTTP failures reply their status with the body cancelled, unread; network failures reply 0', async () => {
    const r = rig();
    r.request([1, 1, 5, 1, 1], [2, 1, 5, 2, 1], [3, 1, 5, 3, 1]);
    const notFound = failedResponse(404);
    r.fetches[0].resolve(notFound);
    r.fetches[1].resolve(failedResponse(503));
    r.fetches[2].reject(new TypeError('Failed to fetch'));
    await flush();

    assert.deepEqual(r.replies.map((x) => [x[1], x[2]]).sort(), [[1, 404], [2, 503], [3, 0]]);
    assert.equal(notFound.body.cancelled, 1);
    assert.equal(r.timers.size, 0);
});

test('an error page that cannot be cancelled changes nothing: the status is the reply', async () => {
    const r = rig();
    r.request([1, 1, 5, 1, 1]);
    r.fetches[0].resolve({ ok: false, status: 500, body: { cancel: () => Promise.reject(new TypeError('locked')) } });
    await flush();
    assert.deepEqual(r.replies.map((x) => [x[1], x[2]]), [[1, 500]]);
});

test('an HTTP failure creates no Error (a 404 is an answer, not an exception)', async (t) => {
    const r = rig();
    const original = globalThis.Error;
    let made = 0;
    // Counts Error construction during the reply path.
    globalThis.Error = new Proxy(original, { construct(target, args) { made++; return Reflect.construct(target, args); } });
    t.after(() => { globalThis.Error = original; });
    r.request([1, 1, 5, 1, 1]);
    r.fetches[0].resolve({ ok: false, status: 404, body: null });
    await flush();
    globalThis.Error = original;

    assert.deepEqual(r.replies.map((x) => x[2]), [404]);
    assert.equal(made, 0);
});

test('the service worker\'s offline 504 (X-Ona-Offline) replies status 0, a server\'s 504 its status', async () => {
    const r = rig();
    r.request([1, 1, 5, 1, 1], [2, 1, 5, 2, 1]);
    const synthetic = failedResponse(504);
    synthetic.headers = new Headers({ [OFFLINE_HEADER]: '1' });
    const gateway = failedResponse(504);
    gateway.headers = new Headers({ 'content-type': 'text/html' });
    r.fetches[0].resolve(synthetic);
    r.fetches[1].resolve(gateway);
    await flush();

    assert.equal(OFFLINE_HEADER, 'X-Ona-Offline');
    assert.deepEqual(r.replies.map((x) => [x[1], x[2]]).sort(), [[1, 0], [2, 504]]);
    assert.equal(synthetic.body.cancelled, 1);
});

// Requests n tiles of a source: ids from `first`, x from 0.
const tiles = (n, first = 1, source = 1) => Array.from({ length: n }, (_, i) => [first + i, source, 9, i, 0]);
const xOf = (f) => Number(f.url.split('/').at(-2));

test('an origin has a bounded number of fetches under way; the next go out in order as any of them ends', async () => {
    const r = rig();
    r.request(...tiles(MAX_FETCHES + 5));
    assert.equal(r.fetches.length, MAX_FETCHES);
    assert.equal(r.loader.inflight, MAX_FETCHES + 5);

    r.fetches[0].resolve(r.ok());
    r.fetches[1].resolve(failedResponse(404));
    r.fetches[2].reject(new TypeError('Failed to fetch'));
    await flush();
    r.timers.get(4).fn(r.timers.get(4).arg); // the fourth times out
    await flush();

    assert.deepEqual(r.fetches.map(xOf), Array.from({ length: MAX_FETCHES + 4 }, (_, i) => i));
});

test('a tile cancelled after its fetch ended gives no second place away', async () => {
    const r = rig();
    await r.loadTiles(1);
    r.loader.cancel(Int32Array.of(1), 1);
    r.request(...tiles(MAX_FETCHES + 1, 10));
    assert.equal(r.fetches.length, 1 + MAX_FETCHES);
});

test('a queued tile\'s timeout starts when its fetch does', async () => {
    const r = rig();
    r.request(...tiles(MAX_FETCHES + 1));
    assert.equal(r.timers.size, MAX_FETCHES);

    r.setNow(15_100);
    r.fireTimers();
    await flush();

    assert.deepEqual(r.replies.map((x) => x[1]), Array.from({ length: MAX_FETCHES }, (_, i) => i + 1));
    assert.equal(r.fetches.length, MAX_FETCHES + 1);
    assert.deepEqual([...r.timers.values()].map(({ ms, arg }) => [ms, arg]), [[FETCH_TIMEOUT_MS, MAX_FETCHES + 1]]);
});

test('a tile cancelled in the queue is never fetched, not even with the ones ahead of it cancelled first', async () => {
    const r = rig();
    r.request(...tiles(MAX_FETCHES + 4));
    r.loader.cancel(Int32Array.of(1, 2, MAX_FETCHES + 1, MAX_FETCHES + 3), 4);
    await flush();

    assert.deepEqual(r.fetches.slice(MAX_FETCHES).map(xOf), [MAX_FETCHES + 1, MAX_FETCHES + 3]);
    assert.deepEqual(r.replies, []);
    assert.equal(r.loader.inflight, MAX_FETCHES);
});

test('an origin that hangs keeps no other one waiting; sources of one origin share its bound', () => {
    const r = rig();
    r.loader.addSource(2, 'https://T.example/other/{z}/{x}/{y}.png');
    r.loader.addSource(3, '/charts/{z}/{x}/{y}.png');
    r.request(...tiles(MAX_FETCHES), ...tiles(3, 100, 2), ...tiles(2, 200, 3));

    assert.deepEqual(r.fetches.slice(MAX_FETCHES).map((f) => f.url), ['/charts/9/0/0.png', '/charts/9/1/0.png']);
});

test('each origin has a bound of its own', () => {
    const r = rig();
    const templates = ['https://t.example/', 'https://tiles.example/', '//cdn.example/', '/proxy/https://t.example/'];
    templates.forEach((base, i) => {
        r.loader.addSource(10 + i, `${base}{z}/{x}/{y}.png`);
        r.request(...tiles(MAX_FETCHES + 1, 1000 * (i + 1), 10 + i));
    });
    assert.deepEqual(templates.map((base) => r.fetches.filter((f) => f.url.startsWith(base)).length), templates.map(() => MAX_FETCHES));
});

test('reset and destroy drop the queue without a fetch or a reply; after a reset tiles load again', async () => {
    for (const end of ['reset', 'destroy']) {
        const r = rig();
        r.request(...tiles(MAX_FETCHES + 5));
        r.loader[end]();
        await flush();

        assert.equal(r.fetches.length, MAX_FETCHES);
        assert.equal(r.loader.inflight, 0);
        assert.equal(r.timers.size, 0);
        assert.deepEqual(r.replies, []);
        if (end === 'destroy') continue;
        r.request(...tiles(MAX_FETCHES + 5, 1000));
        assert.equal(r.fetches.length, 2 * MAX_FETCHES);
    }
});

test('an upload that throws is a failure with status 0', async () => {
    const r = rig({ uploadThrows: true });
    r.request([5, 1, 5, 1, 1]);
    r.fetches[0].resolve(r.ok());
    await flush();
    r.loader.uploadReady(110);

    assert.deepEqual(r.replies.map((x) => x.slice(0, 3)), [['failed', 5, 0]]);
    assert.equal(r.loader.inflight, 0);
    assert.equal(r.closed.length, 1);
});

test('an image that does not decode is no use, not a server out of reach, and the next one is decoded', async () => {
    const r = rig({ decodable: (file) => file.size > 0 });
    // More than may be decoded at a time: each failure gives its place back.
    const n = MAX_DECODED + 1;
    r.request(...Array.from({ length: n + 1 }, (_, i) => [i + 1, 1, 9, i, 0]));
    // Empty files, as of a provider that answers 204 for a tile it has not.
    for (let i = 0; i < n; i++) {
        r.fetches[i].resolve({ ok: true, status: 204, blob: async () => ({ size: 0 }) });
        await flush();
    }
    r.fetches[n].resolve({ ok: true, status: 200, blob: async () => ({ size: 9 }) });
    await flush();
    r.loader.uploadReady(120);

    // The status C# reads as a tile that is no use.
    assert.equal(TILE_UNUSABLE, -1);
    assert.deepEqual(r.replies, [
        ...Array.from({ length: n }, (_, i) => ['failed', i + 1, TILE_UNUSABLE, 100]),
        ['loaded', n + 1, 256, 256, PAGE, 120],
    ]);
    assert.equal(r.loader.inflight, 0);
});

/** Asks for tile x of source 1 and answers it with a file of `size` bytes;
 *  the cache mode it was asked with. */
async function askTile(r, id, x, size) {
    r.request([id, 1, 9, x, 0]);
    const { init, resolve } = r.fetches.at(-1);
    resolve({ ok: true, status: 200, blob: async () => ({ size }) });
    await flush();
    return init.cache;
}

test('an image that does not decode is asked anew once, past every stored copy', async () => {
    const r = rig({ decodable: (file) => file.size > 0 });
    assert.notEqual(await askTile(r, 1, 0, 0), 'reload');
    assert.notEqual(await askTile(r, 2, 1, 9), 'reload', 'another tile');
    assert.equal(await askTile(r, 3, 0, 0), 'reload');
    assert.equal(await askTile(r, 4, 0, 9), 'reload', 'damaged again');
    assert.notEqual(await askTile(r, 5, 0, 9), 'reload', 'a good one');
});

test('a good stored copy is drawn without the server after an image did not decode once', async () => {
    // As when the device was short of memory for a moment.
    const r = rig({ decodable: (file) => file.size > 0 });
    await askTile(r, 1, 0, 0);
    r.request([2, 1, 9, 0, 0]);
    r.fetches.at(-1).reject(new TypeError('Failed to fetch'));
    await flush();
    assert.equal(r.fetches.at(-1).init.cache, 'reload');

    assert.notEqual(await askTile(r, 3, 0, 9), 'reload');
    r.loader.uploadReady(120);
    assert.deepEqual(r.replies.map((x) => x.slice(0, 3)), [['failed', 1, TILE_UNUSABLE], ['failed', 2, 0], ['loaded', 3, 256]]);
});

test('of the damaged images only the latest are remembered', async () => {
    const r = rig({ decodable: (file) => file.size > 0 });
    for (let x = 0; x <= MAX_DAMAGED; x++) await askTile(r, x + 1, x, 0);
    assert.equal(await askTile(r, 5001, 1, 9), 'reload');
    assert.notEqual(await askTile(r, 5002, 0, 9), 'reload');
});

test('one frame uploads tiles in order up to its share of bytes and says that more wait', async () => {
    const r = rig();
    const share = FRAME_UPLOAD_BYTES / (256 * 256 * 4);
    await r.loadTiles(share + 2);

    assert.equal(r.loader.uploadReady(110), true);
    assert.deepEqual(r.uploaded.map(([id]) => id), Array.from({ length: share }, (_, i) => i + 1));

    assert.equal(r.loader.uploadReady(120), false);
    assert.equal(r.uploaded.length, share + 2);
    assert.equal(r.closed.length, share + 2);
});

test('slow uploads end the frame\'s share early; one tile always goes, however large', async () => {
    const slow = rig({ uploadMs: FRAME_UPLOAD_MS });
    await slow.loadTiles(2);
    assert.equal(slow.loader.uploadReady(110), true);
    assert.equal(slow.uploaded.length, 1);

    const large = rig({ size: 2048 });
    await large.loadTiles(2);
    assert.equal(large.loader.uploadReady(110), true);
    assert.equal(large.uploaded.length, 1);
});

test('the queue holds a bounded number of bitmaps and refills as they go', async () => {
    const r = rig();
    await r.loadTiles(MAX_DECODED + 10);
    assert.equal(r.decodes, MAX_DECODED);

    // A cancelled tile makes room as an uploaded one does.
    r.loader.cancel(Int32Array.of(1, 2, MAX_DECODED + 1), 3);
    await flush();
    assert.equal(r.closed.length, 2);
    assert.equal(r.decodes, MAX_DECODED + 2);

    while (r.loader.uploadReady(110)) await flush();
    await flush();
    r.loader.uploadReady(120);
    assert.equal(r.uploaded.length, MAX_DECODED + 7);
    assert.equal(r.closed.length, MAX_DECODED + 9);
    assert.equal(r.loader.inflight, 0);
});

test('`all` uploads the whole queue at once', async () => {
    const r = rig();
    await r.loadTiles(20);
    assert.equal(r.loader.uploadReady(110, true), false);
    assert.equal(r.uploaded.length, 20);
});

test('reset and destroy close the bitmaps that wait and reply nothing', async () => {
    for (const end of ['reset', 'destroy']) {
        const r = rig();
        await r.loadTiles(MAX_DECODED + 3);
        r.loader[end]();
        await flush();

        assert.equal(r.closed.length, MAX_DECODED);
        assert.equal(r.loader.uploadReady(110), false);
        assert.deepEqual(r.replies, []);
        assert.deepEqual(r.uploaded, []);
        assert.equal(r.decodes, MAX_DECODED);
    }
});

test('an upload without a context replies nothing and holds nothing', async () => {
    const r = rig({ noContext: true });
    await r.loadTiles(1);
    r.loader.uploadReady(110);
    assert.deepEqual(r.replies, []);
    assert.equal(r.loader.resident, 0);
    assert.equal(r.closed.length, 1);
});

test('free releases held tiles; an id it does not hold is a no-op', async () => {
    const r = rig();
    r.request([5, 1, 5, 1, 1]);
    r.fetches[0].resolve(r.ok());
    await flush();
    r.loader.uploadReady(110);

    r.loader.free(Int32Array.of(5, 77), 2);

    assert.deepEqual(r.released, [5]);
    assert.equal(r.loader.resident, 0);
});

test('reset (context lost) aborts everything, forgets tiles without releasing, replies nothing', async () => {
    const r = rig();
    r.request([5, 1, 5, 1, 1], [6, 1, 5, 2, 1]);
    r.fetches[0].resolve(r.ok());
    await flush();
    r.loader.uploadReady(110);
    r.replies.length = 0;

    r.loader.reset();
    r.fetches[1].resolve(r.ok());
    await flush();

    assert.equal(r.loader.resident, 0);
    assert.equal(r.loader.inflight, 0);
    assert.deepEqual(r.released, []);
    assert.deepEqual(r.replies, []);
});

test('destroy releases and aborts; a removed source fetches nothing more', async () => {
    const r = rig();
    r.request([5, 1, 5, 1, 1], [6, 1, 5, 2, 1]);
    r.fetches[0].resolve(r.ok());
    await flush();
    r.loader.uploadReady(110);

    r.loader.destroy();
    r.request([7, 1, 5, 3, 1]);

    assert.deepEqual(r.released, [5]);
    assert.equal(r.fetches[1].init.signal.aborted, true);
    assert.equal(r.fetches.length, 2);
});

// --- tiles of data ---------------------------------------------------------------

const DATA = 2;

function dataRig(options) {
    const r = rig(options);
    r.loader.addSource(DATA, 'https://v.example/{z}/{x}/{y}.pbf', SOURCE_BYTES);
    return r;
}

const file = (bytes, headers = new Headers()) => ({
    ok: true, status: 200, headers, arrayBuffer: async () => Uint8Array.from(bytes).buffer, blob: () => { throw new Error('not an image'); },
});

function take(r, id, length) {
    const into = new Uint8Array(length);
    return [r.loader.takeBytes(id, memoryView(into)), Array.from(into)];
}

test('a tile of data is told of with its length, held until it is taken, and is no texture', async () => {
    const r = dataRig();
    r.request([5, DATA, 8, 132, 90]);
    assert.equal(r.fetches[0].url, 'https://v.example/8/132/90.pbf');
    r.setNow(300);
    r.fetches[0].resolve(file([1, 2, 3]));
    await flush();

    assert.deepEqual(r.replies, [['bytes', 5, 3, 300]]);
    assert.equal(r.timers.size, 0, 'the timeout is the fetch\'s');
    assert.equal(r.decodes, 0);
    assert.equal(r.loader.inflight, 1);

    assert.deepEqual(take(r, 5, 3), [true, [1, 2, 3]]);
    assert.equal(r.loader.inflight, 0);
    assert.equal(r.loader.holds(5), false);
    assert.deepEqual(take(r, 5, 3), [false, [0, 0, 0]], 'only once');
});

test('nothing is handed over for an unknown tile, one still loading, an image, or a view of another length', async () => {
    const decode = deferred();
    const r = dataRig({ decoding: decode.promise });
    r.request([5, DATA, 8, 0, 0], [6, 1, 8, 0, 0]);
    assert.equal(take(r, 99, 3)[0], false);
    assert.equal(take(r, 5, 3)[0], false);
    r.fetches[1].resolve(r.ok());
    r.fetches[0].resolve(file([1, 2, 3]));
    await flush();
    assert.equal(take(r, 6, 3)[0], false);
    decode.resolve();
    await flush();
    r.loader.uploadReady(200);
    assert.ok(r.loader.holds(6), 'the image loads all the same');
    assert.equal(r.decodes, 1, 'the data is not decoded');
    // C# asks for nothing of a tile it no longer wants: the file goes.
    assert.deepEqual(take(r, 5, 0), [false, []]);
    assert.equal(r.loader.inflight, 0);
});

test('cancel, reset and destroy drop a file that waits', async () => {
    for (const drop of [(l) => l.cancel(Int32Array.of(5), 1), (l) => l.reset(), (l) => l.destroy()]) {
        const r = dataRig();
        r.request([5, DATA, 8, 0, 0]);
        r.fetches[0].resolve(file([1]));
        await flush();
        drop(r.loader);
        assert.equal(r.loader.inflight, 0);
        assert.equal(take(r, 5, 1)[0], false);
        assert.equal(r.replies.length, 1);
    }
});

test('a tile of data cancelled while its body comes in replies nothing', async () => {
    const r = dataRig();
    const body = deferred();
    r.request([5, DATA, 8, 0, 0]);
    r.fetches[0].resolve({ ok: true, status: 200, arrayBuffer: () => body.promise });
    await flush();
    r.loader.cancel(Int32Array.of(5), 1);
    body.resolve(new ArrayBuffer(4));
    await flush();
    assert.deepEqual(r.replies, []);
    assert.equal(r.loader.inflight, 0);
});

test('a tile of data fails as an image does: timeout, status, the service worker\'s offline answer', async () => {
    const r = dataRig();
    r.request([1, DATA, 8, 0, 0], [2, DATA, 8, 1, 0], [3, DATA, 8, 2, 0]);
    r.fetches[0].resolve(failedResponse(503));
    r.fetches[1].resolve(file([1], new Headers({ [OFFLINE_HEADER]: '1' })));
    await flush();
    r.fireTimers();
    assert.deepEqual(r.replies.map((x) => x.slice(0, 3)), [['failed', 1, 503], ['failed', 2, 0], ['failed', 3, 0]]);
    assert.equal(r.loader.inflight, 0);
});

test('a tile of data over the limit is no use, one at it is handed over', async () => {
    const r = dataRig();
    r.request([1, DATA, 8, 0, 0], [2, DATA, 8, 1, 0]);
    r.fetches[0].resolve({ ok: true, status: 200, arrayBuffer: async () => new ArrayBuffer(MAX_TILE_BYTES + 1) });
    r.fetches[1].resolve({ ok: true, status: 200, arrayBuffer: async () => new ArrayBuffer(MAX_TILE_BYTES) });
    await flush();
    assert.deepEqual(r.replies.map((x) => x.slice(0, 3)), [['failed', 1, TILE_UNUSABLE], ['bytes', 2, MAX_TILE_BYTES]]);
    assert.equal(r.loader.inflight, 1);
    assert.equal(r.timers.size, 0);
});

test('a tile of data said to be over the limit is not read', async () => {
    const r = dataRig();
    let cancelled = 0;
    const answer = (length) => ({
        ...file([1, 2], new Headers({ 'content-length': String(length) })),
        body: { cancel: async () => { cancelled++; } },
    });
    r.request([1, DATA, 8, 0, 0], [2, DATA, 8, 1, 0]);
    r.fetches[0].resolve({ ...answer(MAX_TILE_BYTES + 1), arrayBuffer: () => { throw new Error('read'); } });
    r.fetches[1].resolve(answer(MAX_TILE_BYTES));
    await flush();
    assert.deepEqual(r.replies.map((x) => x.slice(0, 3)), [['failed', 1, TILE_UNUSABLE], ['bytes', 2, 2]]);
    assert.equal(cancelled, 1);
    assert.equal(r.timers.size, 0);
});

test('a file that waits to be taken keeps no fetch from the next tile', async () => {
    const r = dataRig();
    r.request(...Array.from({ length: MAX_FETCHES + 1 }, (_, i) => [i + 1, DATA, 8, i, 0]));
    assert.equal(r.fetches.length, MAX_FETCHES);
    r.fetches[0].resolve(file([1]));
    await flush();
    assert.equal(r.fetches.length, MAX_FETCHES + 1);
});
