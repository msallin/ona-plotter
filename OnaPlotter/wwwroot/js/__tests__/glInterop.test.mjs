// Tests for gl/glInterop.js: it needs C#'s exports before it makes a renderer,
// it gives that renderer the page's own functions (frames, timers, fetch,
// canvases), and every other export hands its arguments to the renderer its
// handle names, and does nothing for one that is gone.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glInterop.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { fakeNet, fakePage } from './fakeBrowser.mjs';
import { createFakeGl, memoryView } from './fakeWebGl2.mjs';
import * as interop from '../gl/glInterop.js';
import { SHAPE_CIRCLE } from '../gl/glAtlas.js';

const { connect, createRenderer, now, unmount, testSeam, ...forwards } = interop;

// The .NET runtime with the exports of one assembly.
function runtimeWith(assembly, exports) {
    globalThis.getDotnetRuntime = (id) => (id === 0
        ? { getAssemblyExports: async (name) => (name === assembly ? exports : {}) } : undefined);
}

// Before any other test: the module connects once.
test('no renderer before C#\'s exports are found', async (t) => {
    t.after(() => { delete globalThis.getDotnetRuntime; });
    assert.throws(() => createRenderer(), /connect\(\) first/);

    runtimeWith('OnaPlotter.dll', { OnaPlotter: { Engine: { Interop: {} } } });
    await assert.rejects(connect('OnaPlotter.dll'), /GlExports not found/);
    assert.throws(() => createRenderer(), /connect\(\) first/);
});

test('the renderer draws, waits and loads through the page\'s own functions', async (t) => {
    const { doc, win, reducedMotion } = fakePage(createFakeGl());
    win.devicePixelRatio = 2;
    win.getComputedStyle = () => ({ backgroundColor: 'rgb(1, 2, 3)', getPropertyValue: () => '' });
    const frames = new Map();
    const fetched = [];
    const observer = class { observe() {} disconnect() {} };
    const page = {
        document: doc,
        window: win,
        requestAnimationFrame: (cb) => { frames.set(frames.size + 1, cb); return frames.size; },
        cancelAnimationFrame: (id) => frames.delete(id),
        fetch: async (url) => {
            fetched.push(url);
            return { ok: true, status: 200, headers: new Headers(), blob: async () => 'file' };
        },
        createImageBitmap: async (blob, options) => {
            assert.equal(blob, 'file');
            assert.equal(options.premultiplyAlpha, 'premultiply');
            return { width: 256, height: 256, close() {} };
        },
        ResizeObserver: observer,
        MutationObserver: observer,
    };
    Object.assign(globalThis, page);
    t.after(() => { for (const name of [...Object.keys(page), 'getDotnetRuntime']) delete globalThis[name]; });
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const net = fakeNet();
    runtimeWith('OnaPlotter.dll', { OnaPlotter: { Engine: { Interop: { GlExports: net } } } });
    const names = () => net.calls.map((c) => c[0]);

    await connect('OnaPlotter.dll');
    const id = createRenderer();
    interop.mount(id, 'map');
    const size = new Float64Array(3);
    interop.measureViewport(id, memoryView(size));
    assert.deepEqual([...size], [800, 600, 2]);
    win.devicePixelRatio = undefined;
    interop.measureViewport(id, memoryView(size));
    assert.equal(size[2], 1, 'a browser that gives no ratio');

    // A tile: its fetch, its decode, and the frame that uploads it.
    interop.addSource(id, 1, 'https://t/{z}/{x}/{y}.png', 0);
    interop.requestTiles(id, memoryView(Int32Array.of(7, 1, 3, 4, 5)));
    await new Promise((done) => setImmediate(done));
    assert.deepEqual(fetched, ['https://t/3/4/5.png']);
    const [[frame, cb]] = frames;
    frames.delete(frame);
    cb(16);
    assert.deepEqual(names(), ['TileLoaded', 'Frame']);

    interop.armWake(id, 50);
    t.mock.timers.tick(50);
    const [, wokenAt] = net.calls.at(-1);
    assert.equal(names().at(-1), 'Wake');
    assert.ok(wokenAt <= now() && now() <= performance.now(), 'on the clock of the page');

    // Sprites, drawn on a canvas of the page.
    const sprite = Float64Array.of(SHAPE_CIRCLE, 14, 2, -1, -1, 0, 0, 0, 0, 0);
    assert.equal(interop.buildSprites(id, 1, true, memoryView(sprite), memoryView(Float64Array.of(256, 128, 20, 20, 1, 1, 18, 18))), true);

    interop.requestFrame(id);
    interop.armWake(id, 50);
    assert.equal(frames.size, 1);
    unmount(id);
    t.mock.timers.tick(50);
    assert.equal(frames.size, 0);
    assert.equal(names().filter((name) => name === 'Wake').length, 1);
    assert.equal(reducedMotion.listeners.size, 0);
});

// What C# gets for a renderer that is gone, of the calls that answer.
const NEUTRAL = {
    takeTileBytes: false, buildSprites: false, maxAtlasSize: 0, maxTextureSize: 0, createTexture: false,
    resolveColor: 0, pageTheme: 0, prefersReducedMotion: false, restoreContext: false, reinit: false,
};

test('every call reaches the renderer its handle names, with its arguments; for one that is gone it does nothing', () => {
    const log = [];
    const fake = (renderer) => new Proxy({}, {
        get: (_, method) => (...args) => { log.push([renderer, method, ...args]); return 'answer'; },
    });
    const renderers = ['old', 'new'];
    testSeam.use(() => fake(renderers.shift()));
    const old = createRenderer();
    const live = createRenderer();
    assert.deepEqual(log, [['old', 'unmount']], 'the next map takes the place of the old one');
    log.length = 0;

    for (const [name, call] of Object.entries(forwards)) {
        const args = Array.from({ length: call.length - 1 }, (_, i) => `${name} ${i}`);

        assert.equal(call(old, ...args), NEUTRAL[name], name);
        assert.deepEqual(log, [], name);

        assert.equal(call(live, ...args), name in NEUTRAL ? 'answer' : undefined, name);
        assert.deepEqual(log.splice(0), [['new', name, ...args]]);
    }

    // The old map's page goes late.
    unmount(old);
    assert.deepEqual(log, []);
    unmount(live);
    assert.deepEqual(log, [['new', 'unmount']]);
    assert.equal(interop.reinit(live), false);
});
