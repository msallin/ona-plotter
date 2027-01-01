// Tests for gl/glRenderer.js with a fake browser and WebGL2 context: the
// contexts it refuses (none, too few depth bits), mount into an element of
// its own (the page's element untouched), the test handle, the frame loop
// that runs only when asked, the one wake timer (firing calls C#'s Wake), the
// online event, context loss and restore driven by the extension's real
// events (a restore that fails is reported), reinit, draw sizing from the
// unrounded CSS box, the atlas (capped by the GPU, its canvas let go), colour
// resolution and unmount, the created textures (the GPU's limit, forgotten
// with the context, deleted on unmount), a slot colour matrix that outlives a
// loss, and the opaque canvas (its background colour, hidden while it has no
// picture).
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glRenderer.test.mjs

import { test, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { fakeNet, fakePage } from './fakeBrowser.mjs';
import { createCanvas } from './fakeCanvas.mjs';
import { createFakeGl, memoryView, byteView } from './fakeWebGl2.mjs';
import {
    createGlRenderer, packCssColor, CONTEXT_ATTRIBUTES, ATLAS_MAX_SIZE,
} from '../gl/glRenderer.js';
import { BATCH_LINES, GLYPH_TEXTURE, LINE_FLOATS, MAP_NAME_TEXTURE, UNIT_ATLAS, UNIT_GLYPHS, UNIT_MAP_NAMES } from '../gl/glPrograms.js';
import { SHAPE_CIRCLE } from '../gl/glAtlas.js';
import { UNIFORM_LENGTH } from '../gl/glColorMatrix.js';
import { SOURCE_BYTES } from '../gl/glTiles.js';

function rig({ webgl = true, gl: glOptions = {}, loseExtension = true } = {}) {
    const gl = createFakeGl({ width: 1600, height: 1200, ...glOptions });
    if (!loseExtension) gl.getExtension = () => null;
    const { doc, win, page, parent, created, reducedMotion, ratioQueries, context } = fakePage(webgl ? gl : null);
    const theme = { background: 'rgb(221, 221, 221)' };
    const classObservers = new Set();
    win.getComputedStyle = () => ({ backgroundColor: theme.background, getPropertyValue: (name) => (name === '--map-own' ? ' #112233 ' : '') });
    const rafs = [];
    const timers = new Map();
    let nextTimer = 1;
    let now = 1000;
    let observer = null;
    const atlasCanvases = [];
    const fetches = [];
    const net = fakeNet((name) => { if (name === 'Frame') now += 3; });
    const env = {
        document: doc,
        window: win,
        now: () => now,
        raf: (cb) => { rafs.push(cb); return rafs.length; },
        cancelRaf: (id) => { rafs[id - 1] = null; },
        setTimeout: (fn, ms, arg) => { const h = nextTimer++; timers.set(h, { fn, ms, arg }); return h; },
        clearTimeout: (h) => timers.delete(h),
        fetch: (url, { signal }) => { fetches.push(signal); return new Promise(() => {}); },
        createImageBitmap: async () => ({ width: 256, height: 256, close() {} }),
        createCanvas: (w, h) => {
            const c = createCanvas(w, h);
            atlasCanvases.push(c);
            return c;
        },
        ResizeObserver: class { constructor(cb) { this.cb = cb; } observe(el) { observer = el && this.cb; } disconnect() { observer = null; } },
        MutationObserver: class {
            constructor(cb) { this.cb = cb; this.targets = []; classObservers.add(this); }
            observe(el, options) { if (options.attributeFilter.includes('class')) this.targets.push(el); }
            disconnect() { classObservers.delete(this); }
        },
        devicePixelRatio: () => 2,
        userAgent: 'test',
        platform: 'Linux x86_64',
    };
    const renderer = createGlRenderer(env, net);
    gl.dispatch = (type) => context.canvas.fire(type);
    return {
        gl, env, net, renderer, parent, rafs, timers, win, reducedMotion, ratioQueries, atlasCanvases, created, fetches,
        get attributes() { return context.attributes; },
        get canvas() { return context.canvas; },
        get host() { return renderer.element; },
        get observer() { return observer; },
        page,
        /** Toggles class `name` on `el` (the page, or <html>), the computed
         *  background then `color`; the observers of `el` hear of it. */
        setClass(el, name, on, color) {
            theme.background = color;
            el.classList.toggle(name, on);
            for (const o of [...classObservers]) if (o.targets.includes(el)) o.cb();
        },
        clears: () => gl.calls.filter((c) => c[0] === 'clearColor').map((c) => c.slice(1).map((v) => Math.round(v * 255))),
        setNow: (t) => { now = t; },
        runFrame(t) { const cb = rafs.at(-1); rafs[rafs.length - 1] = null; cb?.(t); },
        pendingFrames: () => rafs.filter(Boolean).length,
        runTimers() { for (const [h, { fn, arg }] of [...timers]) { timers.delete(h); fn(arg); } },
        named: (name) => net.calls.filter((c) => c[0] === name),
    };
}

afterEach(() => {
    delete globalThis.__onaMap;
});

test('no WebGL2 context throws, so the page says the chart is unavailable', () => {
    assert.throws(() => rig({ webgl: false }), /WebGL2 is not available/);
});

test('the context asks for an opaque canvas, premultiplied alpha, a depth buffer, no antialias, and takes a software rasteriser', () => {
    assert.equal(CONTEXT_ATTRIBUTES.alpha, false);
    assert.equal(CONTEXT_ATTRIBUTES.premultipliedAlpha, true);
    assert.equal(CONTEXT_ATTRIBUTES.depth, true);
    assert.equal(CONTEXT_ATTRIBUTES.antialias, false);
    assert.equal(CONTEXT_ATTRIBUTES.powerPreference, 'default');
    // A slow chart beats none.
    assert.equal(CONTEXT_ATTRIBUTES.failIfMajorPerformanceCaveat, false);
    assert.equal(rig().attributes, CONTEXT_ATTRIBUTES);
});

test('a depth buffer under 16 bits is refused (and its context let go)', () => {
    for (const loseExtension of [true, false]) {
        assert.throws(() => rig({ gl: { depthBits: 8 }, loseExtension }), /8-bit depth buffer, 16 needed/);
    }
    assert.equal(rig({ gl: { depthBits: 16 } }).renderer.depthBits, 16);
});

test('the atlas is at most 4096 px, less where the GPU\'s textures are smaller', () => {
    assert.equal(rig().renderer.maxAtlasSize(), ATLAS_MAX_SIZE);
    assert.equal(rig({ gl: { maxTextureSize: 2048 } }).renderer.maxAtlasSize(), 2048);
});

test('mount builds its own element in the page\'s, and installs the test handle', () => {
    const r = rig();
    r.renderer.mount('map');

    assert.equal(r.parent.children.length, 1);
    assert.equal(r.parent.children[0], r.host);
    assert.equal(r.host.children[0], r.canvas);
    assert.equal(r.host.className, 'ona-gl-map');
    assert.equal(r.canvas.className, 'ona-gl-canvas');
    assert.equal(r.parent.classes.size, 0, 'the page\'s element keeps its own classes');
    // The map container's DOM hook, set once input and chrome are attached.
    assert.equal(r.host.attributes['data-ona-map'], '');
    assert.equal(r.parent.attributes['data-ona-map'], undefined);
    assert.equal(typeof globalThis.__onaMap.cameraInto, 'function');
    assert.throws(() => r.renderer.mount('nope'), /no element #nope/);
    assert.throws(() => r.renderer.mount('map'), /already mounted/);
});

test('a chart that goes takes its own test handle with it, not that of the next', () => {
    const first = rig(), next = rig();
    first.renderer.mount('map');
    next.renderer.mount('map');
    const handle = globalThis.__onaMap;
    first.renderer.unmount();
    assert.equal(globalThis.__onaMap, handle);
    next.renderer.unmount();
    assert.equal(globalThis.__onaMap, undefined);
});

test('a renderer not mounted (a page without the element) draws nothing, takes what C# says and goes', () => {
    const r = rig();
    r.renderer.setChartTheme('dark');
    r.renderer.setChartRaster(true);
    r.renderer.setInteractive(true);
    r.renderer.setAttribution('a');
    r.renderer.setZoomButtons(true, true);
    r.renderer.setTooltip('t');
    r.renderer.placeTooltip(1, 2);
    r.renderer.draw();
    r.renderer.unmount();
    assert.deepEqual(r.clears(), []);
});

test('the test handle\'s setCamera / endCamera are C#\'s camera step and settle', () => {
    const r = rig();
    r.renderer.mount('map');

    globalThis.__onaMap.setCamera(54.1, 10.2, 12.5, 30);
    globalThis.__onaMap.endCamera();

    assert.deepEqual(r.named('CameraStep'), [['CameraStep', 54.1, 10.2, 12.5, 30]]);
    assert.equal(r.named('CameraEnd').length, 1);
});

test('the test handle\'s panBy / setView are C#\'s settled moves; screenPointOf is in client px from the drawn view', () => {
    const r = rig();
    r.renderer.mount('map');
    r.host.rect = { left: 10, top: 20, width: 256, height: 256 };
    // Drawn: centre (0.5, 0.5), zoom 0, east up (bearing 90); set since: zoom 1.
    r.renderer.setCamera(0.5, 0.5, 256, 1, 0, 256, 256);
    r.renderer.draw();
    r.renderer.setCamera(0.5, 0.5, 512, 0, 1, 256, 256);

    // Both moves go to C# as they are, so a second before the next frame
    // starts from where the first left C#'s camera.
    globalThis.__onaMap.panBy(0, -64);
    globalThis.__onaMap.panBy(5, 6);
    assert.deepEqual(r.named('CameraPanBy'), [['CameraPanBy', 0, -64], ['CameraPanBy', 5, 6]]);
    globalThis.__onaMap.setView(43.2, -7.6, 13);
    assert.deepEqual(r.named('CameraJump'), [['CameraJump', 43.2, -7.6, 13]]);
    assert.equal(r.named('CameraStep').length, 0);
    assert.equal(r.named('CameraEnd').length, 0);

    // (0, 90), a quarter world east, is drawn a quarter viewport above
    // centre on the drawn (east-up) frame.
    const p = globalThis.__onaMap.screenPointOf(0, 90);
    assert.ok(Math.abs(p.x - (10 + 128)) < 1e-9 && Math.abs(p.y - (20 + 64)) < 1e-9, JSON.stringify(p));
});

test('before the first draw the test handle answers from the camera C# has set', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.setCamera(0.5, 0.5, 256, 0, 1, 256, 256);
    assert.deepEqual(globalThis.__onaMap.screenPointOf(0, 90), { x: 192, y: 128 });
    r.renderer.setCamera(0.5, 0.5, 256 * 2 ** 3, 0, 1, 256, 256);
    const out = new Float64Array(4);
    globalThis.__onaMap.cameraInto(out);
    assert.equal(out[2], 3);
});

test('the loop runs one frame per request', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.requestFrame();
    r.renderer.requestFrame();
    assert.equal(r.pendingFrames(), 1);

    r.runFrame(1234);

    assert.deepEqual(r.named('Frame'), [['Frame', 1234]]);
    assert.equal(r.pendingFrames(), 0);
});

test('a pointerdown starts the loop by itself', () => {
    const r = rig();
    r.renderer.mount('map');
    r.canvas.setPointerCapture = () => {};

    r.canvas.fire('pointerdown', { pointerId: 1, clientX: 1, clientY: 2, timeStamp: 5, buttons: 1, pointerType: 'touch' });

    assert.equal(r.pendingFrames(), 1);
    assert.equal(r.net.calls.at(-1)[0], 'Pointer');
});

test('a mouse that leaves ends the hover, a page left cancels the pointers, and a zoom button zooms', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.setZoomButtons(true, true);

    r.canvas.fire('pointerleave', { pointerType: 'mouse', timeStamp: 7 });
    r.win.fire('blur');
    r.created.find((e) => 'data-ona-zoom-out' in e.attributes).fire('click', { stopPropagation() {} });

    assert.deepEqual(r.net.calls, [['PointerLeave', 7], ['CancelInput', 1000], ['ZoomButton', -1]]);
});

test('one wake timer: re-arming replaces it; firing calls C#\'s Wake with the time', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.armWake(500);
    r.renderer.armWake(250);
    assert.equal(r.timers.size, 1);
    const [{ ms }] = r.timers.values();
    assert.equal(ms, 250);

    r.setNow(1250);
    r.runTimers();
    assert.deepEqual(r.named('Wake'), [['Wake', 1250]]);
    // C# decides whether to draw: the timer asks for no frame itself.
    assert.equal(r.pendingFrames(), 0);
    r.renderer.armWake(100);
    r.renderer.clearWake();
    assert.equal(r.timers.size, 0);
});

test('the browser coming online calls C#\'s NetworkOnline, until unmount', () => {
    const r = rig();
    r.renderer.mount('map');
    r.setNow(4000);

    r.win.fire('online');
    r.renderer.unmount();
    r.win.fire('online');

    assert.deepEqual(r.named('NetworkOnline'), [['NetworkOnline', 4000]]);
});

test('context loss is prevented, stops the loop and the timer and drops GPU work; the restore deadline still wakes C#', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.requestFrame();
    r.renderer.armWake(500);

    const prevented = r.canvas.fire('webglcontextlost');

    assert.ok(prevented);
    assert.ok(r.renderer.isLost);
    assert.equal(r.pendingFrames(), 0);
    assert.equal(r.timers.size, 0);
    assert.deepEqual(r.net.calls.at(-1), ['ContextLost', 1000]);
    r.renderer.requestFrame();
    r.renderer.uploadBatch(1, BATCH_LINES, 0, 1, 0, 0, byteView(new Float32Array(LINE_FLOATS)));
    r.renderer.requestTiles(memoryView(Int32Array.of(1, 1, 1, 0, 0)));
    r.renderer.draw();
    assert.equal(r.pendingFrames(), 0);
    assert.equal(r.timers.size, 0);
    // The one timer C# keeps while lost, its restore deadline, still runs.
    r.setNow(11000);
    r.renderer.armWake(10_000);
    r.runTimers();
    assert.deepEqual(r.net.calls.at(-1), ['Wake', 11000]);
    assert.equal(r.renderer.batches.size, 0);
    assert.equal(r.renderer.tiles.inflight, 0);
    assert.equal(r.canvas.style.opacity, '0', 'no picture to show');
});

test('the test handle loses and restores the context through the extension\'s own events', () => {
    const r = rig();
    r.renderer.mount('map');

    assert.equal(globalThis.__onaMap.loseContext(), true);
    r.gl.flushEvents();
    assert.ok(r.renderer.isLost);
    assert.equal(globalThis.__onaMap.loseContext(), false, 'already lost');
    // The extension was kept from before the loss.
    assert.equal(globalThis.__onaMap.restoreContext(), true);
    r.gl.flushEvents();

    assert.ok(!r.renderer.isLost);
    assert.deepEqual(r.net.calls.filter((c) => c[0].startsWith('Context')).map((c) => c[0]), ['ContextLost', 'ContextRestored']);
    assert.equal(globalThis.__onaMap.restoreContext(), false, 'not lost');
});

test('reinit loses the context and restores it from the lost handler on a later task', () => {
    const r = rig();
    r.renderer.mount('map');

    assert.equal(r.renderer.reinit(), true);
    assert.equal(r.renderer.reinit(), false, 'one at a time');
    r.gl.flushEvents();
    assert.deepEqual(r.net.calls.at(-1)[0], 'ContextLost');
    assert.equal(r.timers.size, 1, 'the restore waits for its own task');
    r.runTimers();
    r.gl.flushEvents();

    assert.ok(!r.renderer.isLost);
    assert.deepEqual(r.net.calls.filter((c) => c[0].startsWith('Context')).map((c) => c[0]), ['ContextLost', 'ContextRestored']);
    // A later loss (the browser's own) is not restored by the renderer.
    r.canvas.fire('webglcontextlost');
    assert.equal(r.timers.size, 0);
});

test('a map left between a reinit\'s loss and its restore restores nothing', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.reinit();
    r.gl.flushEvents();

    r.renderer.unmount();

    assert.equal(r.timers.size, 0);
    assert.ok(!r.gl.calls.some((c) => c[0] === 'restoreContext'));
});

test('without the extension, reinit and the handle\'s loss say false and leave nothing pending', () => {
    const r = rig({ loseExtension: false });
    r.renderer.mount('map');

    assert.equal(r.renderer.reinit(), false);
    assert.equal(globalThis.__onaMap.loseContext(), false);
    assert.equal(r.renderer.restoreContext(), false);
    r.canvas.fire('webglcontextlost');
    assert.equal(r.timers.size, 0);
    assert.doesNotThrow(() => rig({ loseExtension: false }).renderer.unmount());
});

test('restore rebuilds the programs and tells C#, and the loop works again', () => {
    const r = rig();
    r.renderer.mount('map');
    r.canvas.fire('webglcontextlost');
    const links = r.gl.calls.filter((c) => c[0] === 'linkProgram').length;

    r.canvas.fire('webglcontextrestored');

    assert.equal(r.gl.calls.filter((c) => c[0] === 'linkProgram').length, links + 4);
    assert.deepEqual(r.net.calls.at(-1), ['ContextRestored', 1000]);
    r.renderer.requestFrame();
    assert.equal(r.pendingFrames(), 1);
});

test('a restore reads the limits again and builds on them', () => {
    const r = rig();
    r.renderer.mount('map');
    assert.equal(r.renderer.createTexture(1, 8192, 1, R8), true);
    r.canvas.fire('webglcontextlost');
    const limits = new Map([[r.gl.DEPTH_BITS, 16], [r.gl.MAX_TEXTURE_SIZE, 2048], [r.gl.MAX_ARRAY_TEXTURE_LAYERS, 3]]);
    r.gl.getParameter = (p) => limits.get(p);

    r.canvas.fire('webglcontextrestored');

    assert.deepEqual(r.net.calls.at(-1), ['ContextRestored', 1000]);
    assert.equal(r.renderer.maxTextureSize(), 2048);
    assert.equal(r.renderer.maxAtlasSize(), 2048);
    assert.equal(r.renderer.depthBits, 16);
    assert.equal(r.renderer.createTexture(1, 8192, 1, R8), false);
    assert.equal(r.renderer.createTexture(1, 2048, 1, R8), true);
    r.renderer.pool.add(9, { width: 256, height: 256 });
    assert.equal(r.renderer.pool.allocatedBytes, 256 * 256 * 4 * 3);
});

test('a restore with too shallow a depth buffer reports RendererFailed', () => {
    const r = rig();
    r.renderer.mount('map');
    r.canvas.fire('webglcontextlost');
    r.gl.getParameter = () => 8;

    r.canvas.fire('webglcontextrestored');

    assert.deepEqual(r.net.calls.at(-1), ['RendererFailed', 1000]);
    assert.ok(r.renderer.isLost);
});

test('a restore whose programs do not build reports RendererFailed and stays lost', () => {
    const r = rig();
    r.renderer.mount('map');
    r.canvas.fire('webglcontextlost');
    r.gl.getShaderParameter = () => false;

    assert.doesNotThrow(() => r.canvas.fire('webglcontextrestored'));

    assert.deepEqual(r.net.calls.at(-1), ['RendererFailed', 1000]);
    assert.ok(r.renderer.isLost);
    assert.equal(r.named('ContextRestored').length, 0);
});

test('a context lost again while it is rebuilt waits for the next restore, C#\'s restore deadline running on', () => {
    const r = rig();
    r.renderer.mount('map');
    r.canvas.fire('webglcontextlost');
    r.renderer.armWake(10_000);
    // What a lost context answers.
    const { getParameter } = r.gl;
    r.gl.getParameter = () => null;
    r.gl.isContextLost = () => true;

    r.canvas.fire('webglcontextrestored');
    assert.equal(r.named('RendererFailed').length, 0);
    assert.equal(r.named('ContextRestored').length, 0);
    assert.ok(r.renderer.isLost);

    r.gl.getParameter = getParameter;
    r.gl.isContextLost = () => false;
    r.canvas.fire('webglcontextlost');
    assert.equal(r.timers.size, 1);
    r.canvas.fire('webglcontextrestored');
    assert.deepEqual(r.net.calls.at(-1), ['ContextRestored', 1000]);
});

test('draw sizes the backing store to the unrounded CSS box times the ratio and records the drawn camera', () => {
    const r = rig();
    r.renderer.mount('map');
    // Before the browser's first resize report.
    r.renderer.draw();
    assert.deepEqual([r.canvas.width, r.canvas.height], [1600, 1200]);
    r.host.rect = { left: 0, top: 0, width: 800.5, height: 600.25 };
    r.observer();
    r.renderer.setCamera(0.5, 0.5, 256 * 2 ** 13, 0, 1, 800.5, 600.25);
    const out = new Float64Array(4);

    r.renderer.draw();
    r.renderer.setCamera(0.5, 0.5, 256 * 2 ** 14, 0, 1, 800.5, 600.25);
    globalThis.__onaMap.cameraInto(out);

    assert.equal(r.canvas.width, 1601);
    assert.equal(r.canvas.height, 1201);
    // The handle reports the frame drawn, not the camera set since.
    assert.equal(out[2], 13);
});

test('a resize reports the CSS box and ratio to C#, and the pointers are read in the new box', () => {
    const r = rig();
    r.renderer.mount('map');
    const pointerX = () => {
        r.canvas.fire('wheel', { deltaY: 30, deltaMode: 0, clientX: 300, clientY: 0, timeStamp: 1 });
        return r.named('Pointer').at(-1)[3];
    };
    assert.equal(pointerX(), 300);
    r.canvas.rect = { left: 100, top: 0, width: 400.5, height: 600 };
    r.host.rect = { left: 0, top: 0, width: 400.5, height: 600 };

    r.observer();

    assert.deepEqual(r.net.calls.at(-1), ['Resize', 400.5, 600, 2]);
    const out = new Float64Array(3);
    r.renderer.measureViewport(memoryView(out));
    assert.deepEqual(Array.from(out), [400.5, 600, 2]);
    assert.equal(pointerX(), 200);
});

test('a new pixel ratio (another screen, a zoomed page) goes to C#, and the next one is heard too', () => {
    const r = rig();
    r.renderer.mount('map');
    const sizes = () => r.named('Resize').map((c) => c[3]);
    for (const ratio of [3, 1.5]) {
        r.env.devicePixelRatio = () => ratio;
        r.ratioQueries.at(-1).fire('change');
    }

    assert.deepEqual(sizes(), [3, 1.5]);
    assert.deepEqual(r.ratioQueries.map((q) => q.media), [2, 3, 1.5].map((v) => `(resolution: ${v}dppx)`));
    // The wheel is read at the ratio of now: twice it here.
    r.canvas.fire('wheel', { deltaY: 30, deltaMode: 0, clientX: 0, clientY: 0, timeStamp: 1 });
    assert.equal(r.named('Pointer')[0][5], 10);

    r.renderer.unmount();
    assert.ok(r.ratioQueries.every((q) => q.listeners.size === 0));
});

test('a batch moves and goes as C# says', () => {
    const r = drawnRig();
    for (const handle of [1, 2]) r.renderer.uploadBatch(handle, BATCH_LINES, 0, handle, 0.5, 0.5, byteView(new Float32Array(LINE_FLOATS)));
    r.renderer.setDrawOrder(memoryView(Int32Array.of(1, 2)));

    r.renderer.moveBatch(1, 0.75, 0.5);
    r.renderer.removeBatch(2);
    r.renderer.draw();

    // A quarter world of 256 px, in an 800 px view.
    assert.deepEqual(r.gl.draws.map((d) => d.uniforms.get('u_matrix')[12]), [Math.fround(64 / 400)]);
});

// A renderer whose fetches succeed, with source 1.
function tileRig() {
    const r = rig();
    r.env.fetch = async () => ({ ok: true, status: 200, headers: new Headers(), blob: async () => ({}) });
    const renderer = createGlRenderer(r.env, r.net);
    renderer.addSource(1, 'https://t/{z}/{x}/{y}.png');
    r.load = async (count) => {
        renderer.requestTiles(memoryView(Int32Array.from(Array.from({ length: count }, (_, i) => [41 + i, 1, 9, i, 2]).flat())));
        await new Promise((done) => setImmediate(done));
    };
    return { ...r, renderer };
}

test('a loaded tile goes into the pool under its request id, by the next frame and before the engine\'s', async () => {
    const r = tileRig();
    let options = null;
    r.env.createImageBitmap = async (blob, given) => { options = given; return { width: 256, height: 256, close() {} }; };

    await r.load(1);
    // The colours as in the file, ready for a premultiplied upload.
    assert.deepEqual(options, { premultiplyAlpha: 'premultiply', colorSpaceConversion: 'none' });
    assert.equal(r.named('TileLoaded').length, 0);
    r.runFrame(1016);

    assert.deepEqual(r.net.calls.slice(-2), [['TileLoaded', 41, 256, 256, 1, 64, 1016], ['Frame', 1016]]);
    assert.ok(r.renderer.pool.slot(41) >= 0);
    r.renderer.freeTiles(memoryView(Int32Array.of(41)));
    assert.equal(r.renderer.pool.slot(41), -1);
});

test('a tile of data goes to C# at once and into no pool; a lost context drops one not yet taken', async () => {
    const r = tileRig();
    r.env.fetch = async () => ({ ok: true, status: 200, headers: new Headers(), arrayBuffer: async () => Uint8Array.of(7, 8).buffer });
    const renderer = createGlRenderer(r.env, r.net);
    renderer.addSource(2, 'https://v/{z}/{x}/{y}.pbf', SOURCE_BYTES);
    const request = async (id) => {
        renderer.requestTiles(memoryView(Int32Array.of(id, 2, 9, 0, 0)));
        await new Promise((done) => setImmediate(done));
    };
    await request(41);
    assert.deepEqual(r.named('TileBytesReady'), [['TileBytesReady', 41, 2, 1000]]);
    const into = new Uint8Array(2);
    assert.equal(renderer.takeTileBytes(41, memoryView(into)), true);
    assert.deepEqual(Array.from(into), [7, 8]);
    assert.equal(renderer.pool.slot(41), -1);

    await request(42);
    renderer.canvas.fire('webglcontextlost');
    assert.equal(renderer.takeTileBytes(42, memoryView(into)), false);
});

test('a still chart gets frames until every decoded tile is uploaded, and none after', async () => {
    const r = tileRig();
    await r.load(20);
    let frames = 0;
    while (r.pendingFrames() > 0 && frames < 50) {
        r.runFrame(1016 + 16 * frames++);
        await new Promise((done) => setImmediate(done));
    }

    assert.equal(r.named('TileLoaded').length, 20);
    assert.ok(frames > 1 && frames < 50, `${frames} frames`);
});

test('a tile that fails is told of, one cancelled is not, and one of a chart taken away fails', async () => {
    const r = tileRig();
    r.env.fetch = async () => ({ ok: false, status: 404, headers: new Headers(), body: null });
    const renderer = createGlRenderer(r.env, r.net);
    renderer.addSource(1, 'https://t/{z}/{x}/{y}.png', 0);
    renderer.requestTiles(memoryView(Int32Array.of(41, 1, 9, 0, 0, 42, 1, 9, 1, 0)));
    renderer.cancelTiles(memoryView(Int32Array.of(42)));
    renderer.removeSource(1);
    renderer.requestTiles(memoryView(Int32Array.of(43, 1, 9, 2, 0)));

    await new Promise((done) => setImmediate(done));
    r.runTimers();

    assert.deepEqual(r.named('TileFailed'), [['TileFailed', 41, 404, 1000], ['TileFailed', 43, 0, 1000]]);
});

test('a hidden page, which runs no frames, uploads its tiles as they come, and those that waited for one', async () => {
    const r = tileRig();
    await r.load(12);
    r.env.document.hidden = true;
    await r.load(13);
    assert.equal(r.named('TileLoaded').length, 13);
});

// One 14 px circle sprite (SpriteSpec.Stride doubles).
const CIRCLE = Float64Array.of(SHAPE_CIRCLE, 14, 2, -1, -1, 0, 0, 0, 0, 0);
// buildSprites' layout for it: a 256 x 128 sheet, 20 x 20 drawn, at (1, 1).
const LAYOUT = Float64Array.of(256, 128, 20, 20, 1, 1, 18, 18);

// The look table of LabelLooks.Dark: the Name pill, then the two chips.
const LOOKS = Float64Array.of(
    11, 400, 11, 400, 1.5, 6, 2, 0, 4, -1, -1, 0, 0, 0, 0,
    11, 500, 11.5, 700, 1.25, 8, 3, 1, 4, -1, -1, -1, 0, 0, 0,
    11, 500, 11.5, 700, 1.25, 8, 3, 1, 4, -1, -1, -1, 0, 0, 0);

test('labels are measured in device px, padding and border included, the chip title on line 1', () => {
    const r = rig();
    const out = new Float64Array(4);

    r.renderer.measureLabels(2, 'x', memoryView(LOOKS), ['Ona', 'Freya\n0.12nm'], memoryView(Float64Array.of(0, 1)), 2, memoryView(out));

    // Half an em a character. Name at 2: 3 * 11 + 2 * 6 * 2 = 57 wide;
    // (16.5 + 4) * 2 = 41 tall. Chip: 6 * 11 + 2 * 9 * 2 = 102;
    // (14.375 + 13.75 + 8) * 2 = 72.25 -> 73.
    assert.deepEqual(Array.from(out), [57, 41, 102, 73]);
});

test('texts past the count (C#\'s reused array holds nulls there) are not read', () => {
    const r = rig();
    r.renderer.mount('map');
    const out = new Float64Array(2);

    r.renderer.measureLabels(1, 'x', memoryView(LOOKS), ['Ona', null, null], memoryView(Float64Array.of(0, 0, 0)), 1, memoryView(out));
    r.renderer.drawLabels(GLYPH_TEXTURE, 1, 'x', memoryView(LOOKS), ['Ona', null, null], memoryView(Float64Array.of(0, 1, 1, 30, 21)), 1, 512, 256, true);
    r.renderer.drawLabels(GLYPH_TEXTURE, 1, 'x', memoryView(LOOKS), ['Tern', null], memoryView(Float64Array.of(0, 33, 1, 36, 21)), 1, 512, 256, false);

    // 16.5 + 12, and 16.5 + 4, rounded up.
    assert.deepEqual(Array.from(out), [29, 21]);
    assert.equal(r.gl.calls.filter((c) => c[0] === 'texSubImage2D').length, 2);
});

test('a label atlas reset makes a clear texture of the size asked and uploads every label once, then lets the canvas go', () => {
    const r = rig();
    r.renderer.mount('map');
    const placements = Float64Array.of(0, 1, 1, 30, 21, 1, 33, 1, 72, 73);

    r.renderer.drawLabels(GLYPH_TEXTURE, 2, 'x', memoryView(LOOKS), ['Ona', 'Freya\n0.12nm'], memoryView(placements), 2, 2048, 256, true);

    const create = r.gl.calls.filter((c) => c[0] === 'texImage2D');
    assert.equal(create.length, 1);
    assert.equal(create[0][1], null, 'created clear, not from a canvas');
    const uploads = r.gl.calls.filter((c) => c[0] === 'texSubImage2D');
    assert.equal(uploads.length, 1);
    // From (0, 0), as large as the slots with their padding reach, premultiplied, on the label unit.
    assert.deepEqual(uploads[0].slice(2, 8), [0, 0, 106, 75, true, UNIT_GLYPHS]);
    const canvas = r.atlasCanvases.find((c) => c.width === 0 && c.height === 0 && c !== r.atlasCanvases[0]);
    assert.ok(canvas, 'the canvas let go');
});

test('one new label is drawn into its own slot and uploaded alone', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.drawLabels(GLYPH_TEXTURE, 2, 'x', memoryView(LOOKS), ['Ona'], memoryView(Float64Array.of(0, 1, 1, 30, 21)), 1, 2048, 256, true);
    const before = r.gl.calls.length;

    r.renderer.drawLabels(GLYPH_TEXTURE, 2, 'x', memoryView(LOOKS), ['Tern'], memoryView(Float64Array.of(0, 33, 1, 36, 21)), 1, 2048, 256, false);

    const calls = r.gl.calls.slice(before);
    assert.equal(calls.filter((c) => c[0] === 'texImage2D').length, 0, 'no new texture');
    const uploads = calls.filter((c) => c[0] === 'texSubImage2D');
    assert.equal(uploads.length, 1);
    // The slot: the box and one clear pixel around it.
    assert.deepEqual(uploads[0].slice(2, 7), [32, 0, 38, 23, true]);
    const last = r.atlasCanvases.at(-1);
    assert.equal(last.width, 0, 'the slot canvas let go');
});

// Each canvas upload as it happens: into which texture and where, how large,
// what its source shows, and whether its 2D context was still good.
function canvasUploads(r) {
    const uploads = [];
    const texSubImage2D = r.gl.texSubImage2D;
    r.gl.texSubImage2D = (...args) => {
        const source = args.at(-1);
        uploads.push({
            texture: r.gl.state.units[r.gl.state.unit].get(r.gl.TEXTURE_2D), at: [args[2], args[3], source.width, source.height],
            layers: source.layers, lost: source.getContext('2d').lost, source,
        });
        return texSubImage2D(...args);
    };
    return uploads;
}

test('labels added later upload from the slot canvas, let go after each call, and never from a lost 2D context', () => {
    const r = rig();
    r.renderer.mount('map');
    const draw = (x, width, reset) => r.renderer.drawLabels(GLYPH_TEXTURE, 2, 'x', memoryView(LOOKS), ['Tern'],
        memoryView(Float64Array.of(0, x, 1, width, 21)), 1, 2048, 256, reset);
    draw(1, 30, true);
    const uploads = canvasUploads(r);
    const slotIsGone = () => assert.deepEqual([uploads.at(-1).source.width, uploads.at(-1).source.height], [0, 0]);

    draw(33, 36, false);
    slotIsGone();
    draw(80, 36, false);
    slotIsGone();
    // The browser drops the slot canvas's 2D context.
    assert.equal(uploads[1].source, uploads[0].source, 'one canvas serves them all');
    uploads.at(-1).source.getContext('2d').lost = true;
    draw(130, 40, false);
    // And the chart's own context is lost and restored.
    r.canvas.fire('webglcontextlost');
    r.canvas.fire('webglcontextrestored');
    draw(1, 30, true);
    draw(180, 30, false);
    slotIsGone();

    const added = uploads.filter((u) => u.at[0] > 0);
    assert.deepEqual(added.map((u) => u.at), [[32, 0, 38, 23], [79, 0, 38, 23], [129, 0, 42, 23], [179, 0, 32, 23]]);
    assert.ok(added.every((u) => !u.lost));
});

test('what is added goes into the texture of its own atlas, whichever was bound last', () => {
    const r = rig();
    r.renderer.mount('map');
    const texts = { [GLYPH_TEXTURE]: 'Ona', [MAP_NAME_TEXTURE]: 'Elbe' };
    const drawText = (atlas, reset) => r.renderer.drawLabels(atlas, 1, 'x', memoryView(LOOKS), [texts[atlas]],
        memoryView(Float64Array.of(0, 1, 1, 30, 21)), 1, 512, 256, reset);
    const drawCircle = (reset) => r.renderer.buildSprites(1, reset, memoryView(CIRCLE), memoryView(LAYOUT));
    const uploads = canvasUploads(r);
    const steps = (reset) => [() => drawCircle(reset), () => drawText(GLYPH_TEXTURE, reset), () => drawText(MAP_NAME_TEXTURE, reset)];

    for (const step of [...steps(true), ...steps(false)]) step();

    const textures = uploads.map((u) => u.texture);
    assert.equal(new Set(textures).size, 3);
    assert.deepEqual(textures.slice(3), textures.slice(0, 3));
    const shows = (u) => u.layers.map((layer) => /O0,0 r7$|"\w+"/.exec(layer)?.[0]).filter(Boolean).at(-1);
    assert.deepEqual(uploads.map(shows), ['O0,0 r7', '"Ona"', '"Elbe"', 'O0,0 r7', '"Ona"', '"Elbe"']);
    // Neither blurred nor wrapped at their edges, and complete without mipmaps.
    const { LINEAR, CLAMP_TO_EDGE } = r.gl;
    for (const texture of textures) assert.deepEqual(Object.values(texture.params), [LINEAR, LINEAR, CLAMP_TO_EDGE, CLAMP_TO_EDGE]);
    // The raw texels of other textures come as they are.
    assert.equal(r.gl.state.premultiply, false);
});

test('labels are added also where a 2D context cannot say that it is lost', () => {
    const r = rig();
    r.renderer.mount('map');
    const draw = (x, reset) => r.renderer.drawLabels(GLYPH_TEXTURE, 1, 'x', memoryView(LOOKS), ['Tern'],
        memoryView(Float64Array.of(0, x, 1, 30, 21)), 1, 512, 256, reset);
    draw(1, true);
    draw(33, false);
    delete r.atlasCanvases.at(-1).getContext('2d').isContextLost;
    const uploads = canvasUploads(r);
    draw(65, false);
    assert.deepEqual(uploads.map((u) => u.at), [[64, 0, 32, 23]]);
});

test('a label atlas of a size without a label is a clear texture', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.drawLabels(GLYPH_TEXTURE, 1, 'x', memoryView(LOOKS), [], memoryView(new Float64Array(0)), 0, 512, 256, true);
    const calls = r.gl.calls.map((c) => c[0]);
    assert.ok(calls.includes('texImage2D') && !calls.includes('texSubImage2D'));
});

test('the label texture is freed by a 0 x 0 reset, dropped with the context and deleted on unmount', async () => {
    const r = rig();
    r.renderer.mount('map');
    const draw = (count, w, h, reset) => r.renderer.drawLabels(GLYPH_TEXTURE, 1, 'x', memoryView(LOOKS), ['Ona'],
        memoryView(Float64Array.of(0, 1, 1, 30, 21)), count, w, h, reset);
    draw(1, 512, 256, true);

    draw(0, 0, 0, true);
    assert.equal(r.gl.calls.filter((c) => c[0] === 'deleteTexture').length, 1);
    // Nothing to draw into: an incremental draw does nothing.
    draw(1, 0, 0, false);
    assert.equal(r.gl.calls.filter((c) => c[0] === 'texSubImage2D').length, 1);

    draw(1, 512, 256, true);
    r.canvas.fire('webglcontextlost');
    draw(1, 512, 256, true);
    assert.equal(r.gl.calls.filter((c) => c[0] === 'texImage2D').length, 2, 'nothing is drawn into a lost context');
    r.canvas.fire('webglcontextrestored');
    draw(1, 512, 256, true);
    const deletes = r.gl.calls.filter((c) => c[0] === 'deleteTexture').length;
    r.renderer.unmount();
    assert.ok(r.gl.calls.filter((c) => c[0] === 'deleteTexture').length > deletes);
});

test('the page theme is the classes themeApply.js sets on the document', () => {
    const r = rig();
    const doc = r.env.document.documentElement;
    assert.equal(r.renderer.pageTheme(), 0);
    doc.classList.add('theme-effective-light');
    assert.equal(r.renderer.pageTheme(), 1);
    doc.classList.add('theme-high-contrast');
    assert.equal(r.renderer.pageTheme(), 2);
});

test('the canvas carries the chart theme, redrawn at once when its background changes, kept through a context loss', () => {
    const r = drawnRig();
    r.env.window.getComputedStyle = (el) => ({
        backgroundColor: el.attributes?.['data-chart-theme'] === 'night' ? 'rgb(42, 8, 8)' : 'rgb(221, 221, 221)',
        getPropertyValue: () => '',
    });

    r.renderer.setChartTheme('night');

    assert.equal(r.canvas.attributes['data-chart-theme'], 'night');
    assert.deepEqual(r.clears().slice(1), [[42, 8, 8, 255]]);
    r.renderer.setChartTheme('night');
    assert.equal(r.clears().length, 2, 'the same background draws nothing');
    r.canvas.fire('webglcontextlost');
    r.canvas.fire('webglcontextrestored');
    assert.equal(r.canvas.attributes['data-chart-theme'], 'night');
});

test('the chart theme\'s casing is read with its background, and a change of it alone redraws', () => {
    const r = drawnRig();
    let casing = ' rgba(15, 23, 42, 0.9)';
    r.env.window.getComputedStyle = () => ({
        backgroundColor: 'rgb(221, 221, 221)',
        getPropertyValue: (name) => (name === '--map-casing' ? casing : ''),
    });

    r.renderer.setChartTheme('dark');
    assert.equal(r.clears().length, 2);
    r.renderer.setChartTheme('dark');
    assert.equal(r.clears().length, 2, 'the same casing draws nothing');
    casing = '';
    r.renderer.setChartTheme('light');
    assert.equal(r.clears().length, 3, 'no casing is another picture');
});

test('a chart of images marks the canvas, whose casing is read and drawn at once', () => {
    const r = drawnRig();
    r.env.window.getComputedStyle = (el) => ({
        backgroundColor: 'rgb(221, 221, 221)',
        getPropertyValue: (name) => (name === '--map-casing' && el.attributes?.['data-chart-raster'] !== undefined
            ? ' rgba(15, 23, 42, 0.9)' : ''),
    });
    r.renderer.setChartTheme('dark');
    const drawn = r.clears().length;

    r.renderer.setChartRaster(true);
    assert.equal(r.canvas.attributes['data-chart-raster'], '');
    assert.equal(r.clears().length, drawn + 1);

    r.renderer.setChartRaster(false);
    assert.equal(r.canvas.attributes['data-chart-raster'], undefined);
    assert.equal(r.clears().length, drawn + 2);
});

test('reduced motion is the system\'s prefers-reduced-motion, as it changes', () => {
    const r = rig();
    assert.equal(r.renderer.prefersReducedMotion(), false);
    r.reducedMotion.matches = true;
    assert.equal(r.renderer.prefersReducedMotion(), true);
    r.reducedMotion.matches = false;
    assert.equal(r.renderer.prefersReducedMotion(), false);
});

test('a change of prefers-reduced-motion is reported to C# while mounted', () => {
    const r = rig();
    r.renderer.mount('map');
    const reported = () => r.net.calls.filter(([name]) => name === 'ReducedMotion').map(([, value]) => value);

    r.reducedMotion.matches = true;
    r.reducedMotion.fire('change');
    r.reducedMotion.matches = false;
    r.reducedMotion.fire('change');
    assert.deepEqual(reported(), [true, false]);

    r.renderer.unmount();
    r.reducedMotion.fire('change');
    assert.deepEqual(reported(), [true, false]);
});

test('a draw binds the sprite atlas and both label atlases on their units', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.buildSprites(1, true, memoryView(CIRCLE), memoryView(LAYOUT));
    for (const atlas of [GLYPH_TEXTURE, MAP_NAME_TEXTURE]) {
        r.renderer.drawLabels(atlas, 1, 'x', memoryView(LOOKS), ['Ona'], memoryView(Float64Array.of(0, 1, 1, 30, 21)), 1, 512, 256, true);
    }

    r.renderer.draw();

    const bound = [UNIT_ATLAS, UNIT_GLYPHS, UNIT_MAP_NAMES].map((unit) => r.gl.state.units[unit].get(r.gl.TEXTURE_2D));
    assert.equal(new Set(bound).size, 3);
    assert.ok(bound.every((texture) => texture));
});

test('a reset of one label atlas leaves the texture of the other', () => {
    const r = rig();
    r.renderer.mount('map');
    const draw = (atlas, count, reset) => r.renderer.drawLabels(atlas, 1, 'x', memoryView(LOOKS), ['Ona'],
        memoryView(Float64Array.of(0, 1, 1, 30, 21)), count, count * 512, count * 256, reset);
    draw(GLYPH_TEXTURE, 1, true);
    draw(MAP_NAME_TEXTURE, 1, true);
    draw(GLYPH_TEXTURE, 0, true);
    const uploads = () => r.gl.calls.filter((c) => c[0] === 'texSubImage2D').length;
    const before = uploads();

    draw(GLYPH_TEXTURE, 1, false);
    assert.equal(uploads(), before, 'no texture to draw into');
    draw(MAP_NAME_TEXTURE, 1, false);
    assert.equal(uploads(), before + 1);
});

test('unmount while the context is lost still lets the drawing buffer go', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.draw();
    r.canvas.fire('webglcontextlost');

    r.renderer.unmount();

    assert.equal(r.canvas.width, 0);
    assert.equal(r.canvas.height, 0);
    assert.ok(!r.gl.calls.some((c) => c[0] === 'loseContext'), 'a lost context is not lost again');
});

test('the sprite atlas is a texture of the sheet\'s size, its drawn part uploaded premultiplied, the canvas let go', () => {
    const r = rig();
    r.renderer.mount('map');

    r.renderer.buildSprites(2, true, memoryView(CIRCLE), memoryView(LAYOUT));

    assert.deepEqual(r.gl.state.units[UNIT_ATLAS].get(r.gl.TEXTURE_2D).size, { w: 256, h: 128 });
    const [, , x, y, w, h, premultiplied] = r.gl.calls.filter((c) => c[0] === 'texSubImage2D').at(-1);
    assert.equal(premultiplied, true);
    assert.deepEqual([x, y], [0, 0]);
    assert.deepEqual([w, h], [20, 20]);
    assert.equal(r.atlasCanvases.at(-1).width, 0);
    assert.equal(r.atlasCanvases.at(-1).height, 0);
});

test('a new sprite sheet takes the place of the old one, whose texture goes', () => {
    const r = rig();
    r.renderer.mount('map');
    const build = () => {
        r.renderer.buildSprites(1, true, memoryView(CIRCLE), memoryView(LAYOUT));
        return r.gl.state.units[UNIT_ATLAS].get(r.gl.TEXTURE_2D);
    };
    const old = build();
    const next = build();

    assert.notEqual(next, old);
    assert.deepEqual(r.gl.calls.filter((c) => c[0] === 'deleteTexture'), [['deleteTexture', old.id]]);
});

test('a sprite added later uploads alone into the same texture; without a texture there is nothing to add to', () => {
    const r = rig();
    r.renderer.mount('map');
    const added = Float64Array.of(256, 128, 0, 0, 20, 1, 18, 18);
    assert.equal(r.renderer.buildSprites(1, false, memoryView(CIRCLE), memoryView(added)), false);
    r.renderer.buildSprites(1, true, memoryView(CIRCLE), memoryView(LAYOUT));
    const before = r.gl.calls.length;

    assert.equal(r.renderer.buildSprites(1, false, memoryView(CIRCLE), memoryView(added)), true);

    const calls = r.gl.calls.slice(before);
    assert.ok(!calls.some((c) => ['createTexture', 'texImage2D', 'deleteTexture'].includes(c[0])));
    const uploads = calls.filter((c) => c[0] === 'texSubImage2D');
    assert.deepEqual(uploads.map((c) => c.slice(2, 6)), [[19, 0, 20, 20]]);

    r.canvas.fire('webglcontextlost');
    assert.equal(r.renderer.buildSprites(1, false, memoryView(CIRCLE), memoryView(added)), false);
    assert.equal(r.renderer.buildSprites(1, true, memoryView(CIRCLE), memoryView(LAYOUT)), false, 'no build into a lost context');
});

test('colours resolve theme tokens and pack as little-endian RGBA', () => {
    const r = rig();
    assert.equal(packCssColor('#112233'), (0x11 | (0x22 << 8) | (0x33 << 16) | (255 << 24)) | 0);
    assert.equal(packCssColor('rgba(1, 2, 3, 0.5)'), (1 | (2 << 8) | (3 << 16) | (128 << 24)) | 0);
    assert.equal(packCssColor('rgb(4, 5, 6)'), (4 | (5 << 8) | (6 << 16) | (255 << 24)) | 0);
    for (const other of ['', '#1122334', '1#112233', 'color(rgb(1, 2, 3)', 'rgb(1, 2, 3) x']) {
        assert.equal(packCssColor(other), (255 << 24) | 0, other);
    }
    assert.equal(r.renderer.resolveColor('var(--map-own, #ec4899)'), packCssColor('#112233'));
    assert.equal(r.renderer.resolveColor('var(--no-token)'), packCssColor('#000000'));
});

test('the host shows what C# says: a pointer over what can be tapped, and the attribution', () => {
    const r = rig();
    r.renderer.mount('map');

    r.renderer.setInteractive(true);
    assert.ok(r.host.classes.has('ona-gl-interactive'));
    r.renderer.setInteractive(false);
    assert.ok(!r.host.classes.has('ona-gl-interactive'));

    r.renderer.setAttribution('<a>OSM</a>');
    assert.equal(r.created.find((e) => e.className === 'ona-map-attribution').innerHTML, '<a>OSM</a>');
});

test('the tooltip is placed where C# says', () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.setTooltip('<b>x</b>');

    r.renderer.placeTooltip(100, 50);

    const tooltip = r.created.find((e) => e.className === 'ona-map-tooltip');
    assert.equal(tooltip.style.transform, 'translate3d(40px, 10px, 0)');
});

test('unmount takes everything down, leaves the page\'s element as it was and hands the GPU memory back', async () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.requestFrame();
    r.renderer.addSource(1, 'https://t/{z}/{x}/{y}.png');
    r.renderer.requestTiles(memoryView(Int32Array.of(1, 1, 1, 0, 0)));

    r.renderer.unmount();

    assert.equal(globalThis.__onaMap, undefined);
    assert.equal(r.parent.children.length, 0);
    assert.equal(r.pendingFrames(), 0);
    assert.deepEqual(r.fetches.map((signal) => signal.aborted), [true]);
    assert.ok(r.gl.calls.some((c) => c[0] === 'loseContext'));
    assert.equal(r.canvas.listeners.size, 0);
});

const R8 = 1;

test('created textures: the GPU\'s limit, not the atlas cap; made, filled and freed', () => {
    const r = rig({ gl: { maxTextureSize: 8192 } });
    r.renderer.mount('map');

    assert.equal(r.renderer.maxTextureSize(), 8192);
    assert.equal(r.renderer.createTexture(5, 1024, 8192, R8), true);
    assert.equal(r.renderer.createTexture(6, 8193, 4, R8), false);
    r.renderer.updateTextureRows(5, 10, 2, memoryView(new Uint8Array(2048)));
    assert.equal(r.gl.calls.filter((c) => c[0] === 'texSubImage2D').length, 1);

    r.renderer.freeTexture(5);
    assert.equal(r.renderer.textures.size, 0);
});

test('a lost context forgets the created textures (their owners make them again) and makes none until restored', async () => {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.createTexture(5, 16, 16, R8);
    const deletes = r.gl.calls.filter((c) => c[0] === 'deleteTexture').length;

    r.canvas.fire('webglcontextlost');

    assert.equal(r.renderer.textures.size, 0);
    assert.equal(r.gl.calls.filter((c) => c[0] === 'deleteTexture').length, deletes, 'not deleted: gone with the context');
    assert.equal(r.renderer.createTexture(5, 16, 16, R8), false);
    r.renderer.updateTextureRows(5, 0, 1, memoryView(new Uint8Array(16)));
    r.renderer.freeTexture(5);
    assert.equal(r.gl.calls.filter((c) => c[0] === 'texSubImage2D').length, 0);

    r.canvas.fire('webglcontextrestored');
    assert.equal(r.renderer.createTexture(5, 16, 16, R8), true);
});

// One of all the renderer holds on the GPU.
function fillGpu(r) {
    r.renderer.createTexture(5, 16, 16, R8);
    r.renderer.buildSprites(1, true, memoryView(CIRCLE), memoryView(LAYOUT));
    r.renderer.drawLabels(GLYPH_TEXTURE, 1, 'x', memoryView(LOOKS), ['Ona'], memoryView(Float64Array.of(0, 1, 1, 30, 21)), 1, 512, 256, true);
    r.renderer.pool.add(9, { width: 256, height: 256 });
    r.renderer.uploadBatch(1, BATCH_LINES, 0, 1, 0, 0, byteView(new Float32Array(LINE_FLOATS)));
}

test('nothing of a lost context is deleted, its objects gone with it', () => {
    const r = rig();
    r.renderer.mount('map');
    fillGpu(r);
    const deletes = () => r.gl.calls.filter((c) => c[0].startsWith('delete')).length;
    const before = deletes();

    r.canvas.fire('webglcontextlost');
    r.renderer.unmount();

    assert.equal(deletes(), before);
});

test('unmount deletes all it holds on the GPU: textures, atlases, tiles and batches', () => {
    const r = rig();
    const made = { createTexture: [], createBuffer: [], createVertexArray: [] };
    r.renderer.mount('map');
    // Not the programs' corners, which go with the context.
    for (const [name, objects] of Object.entries(made)) {
        const create = r.gl[name];
        r.gl[name] = () => { objects.push(create()); return objects.at(-1); };
    }
    fillGpu(r);

    r.renderer.unmount();

    assert.deepEqual(Object.values(made).map((objects) => objects.length), [4, 1, 1]);
    for (const [name, objects] of Object.entries(made)) {
        const deleted = r.gl.calls.filter((c) => c[0] === name.replace('create', 'delete')).map((c) => c[1]);
        assert.deepEqual(deleted.sort(), objects.map((o) => o.id).sort(), name);
    }
});

test('a slot colour matrix outlives a context loss: the restored programs draw with it', () => {
    const r = rig();
    r.renderer.mount('map');
    const uniforms = new Float32Array(UNIFORM_LENGTH);
    uniforms[0] = 0.5;
    r.renderer.setSlotColorMatrix(5, memoryView(uniforms), 1, 1);
    r.canvas.fire('webglcontextlost');
    r.canvas.fire('webglcontextrestored');

    r.renderer.uploadBatch(1, BATCH_LINES, 5, 1, 0, 0, byteView(new Float32Array(LINE_FLOATS)));
    assert.equal(r.renderer.batches.get(1).slot, 5, 'the slot lands on the batch');
    r.renderer.setDrawOrder(memoryView(Int32Array.of(1)));
    r.renderer.setCamera(0.5, 0.5, 1024, 0, 1, 800, 600);
    r.renderer.draw();

    const d = r.gl.draws.at(-1);
    assert.equal(d.uniforms.get('u_batch')[3], 1);
    assert.equal(d.uniforms.get('u_colorMatrix')[0], 0.5);
    assert.throws(() => r.renderer.uploadBatch(2, BATCH_LINES, 15, 1, 0, 0, byteView(new Float32Array(LINE_FLOATS))),
        /no scene slot 15/);
});

function drawnRig() {
    const r = rig();
    r.renderer.mount('map');
    r.renderer.setCamera(0.5, 0.5, 256, 0, 1, 800, 600);
    r.renderer.draw();
    return r;
}

test('a draw clears to the background colour of the canvas, opaque', () => {
    assert.deepEqual(drawnRig().clears(), [[221, 221, 221, 255]]);
});

test('a palette class around the chart that changes the background redraws at once', () => {
    const r = drawnRig();
    const html = r.env.document.documentElement;
    r.setClass(r.page, 'night-mode-global', true, 'rgb(42, 8, 8)');
    assert.deepEqual(r.clears().slice(1), [[42, 8, 8, 255]]);
    // <html> following is the same palette.
    r.setClass(html, 'night-mode-global', true, 'rgb(42, 8, 8)');
    assert.equal(r.clears().length, 2);
    r.setClass(html, 'theme-light', true, 'rgb(248, 250, 252)');
    r.setClass(html, 'theme-high-contrast', true, 'rgb(255, 255, 255)');
    assert.deepEqual(r.clears().slice(2), [[248, 250, 252, 255], [255, 255, 255, 255]]);
    assert.equal(r.named('Frame').length, 0, 'without a frame of the engine');

    r.renderer.unmount();
    r.setClass(html, 'theme-dark', true, 'rgb(1, 2, 3)');
    assert.equal(r.clears().length, 4, 'not after unmount');
});

test('another class around the chart does not redraw', () => {
    const r = drawnRig();
    r.setClass(r.page, 'nav-drawer-open', true, 'rgb(1, 2, 3)');
    assert.equal(r.clears().length, 1);
});

test('the canvas is see-through while it has no picture: before the first draw, and from a loss to the next draw', () => {
    const r = rig();
    r.renderer.mount('map');
    assert.equal(r.canvas.style.opacity, '0');
    r.setClass(r.page, 'theme-dark', true, 'rgb(9, 9, 9)');
    assert.equal(r.clears().length, 0, 'nothing to redraw yet');
    r.renderer.setCamera(0.5, 0.5, 256, 0, 1, 800, 600);
    r.renderer.draw();
    assert.equal(r.canvas.style.opacity, '');

    globalThis.__onaMap.loseContext();
    r.gl.flushEvents();
    assert.equal(r.canvas.style.opacity, '0');
    r.setClass(r.page, 'night-mode-global', true, 'rgb(42, 8, 8)');
    globalThis.__onaMap.restoreContext();
    r.gl.flushEvents();
    assert.equal(r.canvas.style.opacity, '0', 'restored, not drawn');
    r.renderer.draw();
    assert.equal(r.canvas.style.opacity, '');
    assert.deepEqual(r.clears(), [[9, 9, 9, 255], [42, 8, 8, 255]]);
});
