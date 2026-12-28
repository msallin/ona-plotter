// The renderer's surface for C#: exactly the functions
// Engine/Interop/GlBridge.cs imports with [JSImport(name, "gl")]
// (GlInteropParityTests pins both directions, names and arity), over the one
// live renderer (glRenderer.js, held by glSession.js). C# imports the module
// and calls connect() once per app, then createRenderer() per map, which
// throws when the browser gives no fitting WebGL2 context (the page then says
// so), and returns the renderer's handle. Every call after takes that handle
// first: a call for a renderer that is no longer the live one (unmounted, or
// replaced by another map's) does nothing and returns the neutral value. So a
// map torn down after the next map started can neither unmount, draw into nor
// clear the wake timer of the new map's renderer, and a late call never
// throws into C#.
//
// Spans from C# arrive as MemoryViews valid during the call only; every
// function here consumes them before it returns.

import { createGlRenderer } from './glRenderer.js';
import { createSession } from './glSession.js';

const ASSEMBLY_EXPORTS_PATH = ['OnaPlotter', 'Engine', 'Interop', 'GlExports'];

let net = null;
const session = createSession();
let makeRenderer = () => createGlRenderer(browserEnv(), net);

/**
 * node:test's way in, not part of the C# surface (GlInteropParityTests
 * pins the exported functions only): a renderer factory without a
 * browser, and the exports object in place of the .NET runtime's.
 */
export const testSeam = Object.freeze({
    use(factory, exports) {
        makeRenderer = factory;
        net = exports;
    },
});

function browserEnv() {
    return {
        document,
        window,
        now: () => performance.now(),
        raf: (cb) => requestAnimationFrame(cb),
        cancelRaf: (id) => cancelAnimationFrame(id),
        setTimeout: (fn, ms, arg) => setTimeout(fn, ms, arg),
        clearTimeout: (id) => clearTimeout(id),
        fetch: (url, init) => fetch(url, init),
        createImageBitmap: (blob, options) => createImageBitmap(blob, options),
        createCanvas: (w, h) => {
            const c = document.createElement('canvas');
            c.width = w;
            c.height = h;
            return c;
        },
        ResizeObserver,
        MutationObserver,
        devicePixelRatio: () => window.devicePixelRatio || 1,
        userAgent: navigator.userAgent,
        platform: navigator.platform,
    };
}

/** Resolves C#'s [JSExport]s (GlExports) from the .NET runtime. */
export async function connect(assemblyName) {
    let exports = await globalThis.getDotnetRuntime(0).getAssemblyExports(assemblyName);
    for (const key of ASSEMBLY_EXPORTS_PATH) exports = exports[key];
    if (typeof exports?.Frame !== 'function') throw new Error('gl: GlExports not found in the .NET exports');
    net = exports;
}

/** Makes a renderer (replacing a live one) and returns its handle. */
export function createRenderer() {
    if (!net) throw new Error('gl: connect() first');
    return session.create(() => makeRenderer());
}

/** Mounts renderer `id`; a handle that is no longer live does nothing. */
export function mount(id, elementId) { session.get(id)?.mount(elementId); }

/** Unmounts and drops renderer `id`; another handle is a no-op. */
export function unmount(id) { session.release(id); }

export function now() { return performance.now(); }

const live = (id) => session.get(id);

export function measureViewport(id, out) { live(id)?.measureViewport(out); }
export function setCamera(id, cx, cy, scale, sin, cos, w, h) { live(id)?.setCamera(cx, cy, scale, sin, cos, w, h); }
export function uploadBatch(id, handle, kind, slot, group, ox, oy, view) {
    live(id)?.uploadBatch(handle, kind, slot, group, ox, oy, view);
}
export function moveBatch(id, handle, ox, oy) { live(id)?.moveBatch(handle, ox, oy); }
export function removeBatch(id, handle) { live(id)?.removeBatch(handle); }
export function setDrawOrder(id, view) { live(id)?.setDrawOrder(view); }
export function draw(id) { live(id)?.draw(); }
export function requestFrame(id) { live(id)?.requestFrame(); }
export function armWake(id, delayMs) { live(id)?.armWake(delayMs); }
export function clearWake(id) { live(id)?.clearWake(); }
export function addSource(id, source, template, kind) { live(id)?.addSource(source, template, kind); }
export function removeSource(id, source) { live(id)?.removeSource(source); }
export function requestTiles(id, view) { live(id)?.requestTiles(view); }
export function cancelTiles(id, view) { live(id)?.cancelTiles(view); }
export function freeTiles(id, view) { live(id)?.freeTiles(view); }
export function takeTileBytes(id, tile, out) { return live(id)?.takeTileBytes(tile, out) ?? false; }

export function buildSprites(id, dpr, reset, sprites, layout) {
    return live(id)?.buildSprites(dpr, reset, sprites, layout) ?? false;
}
export function maxAtlasSize(id) { return live(id)?.maxAtlasSize() ?? 0; }

export function measureLabels(id, dpr, family, looks, texts, lookOf, count, out) {
    live(id)?.measureLabels(dpr, family, looks, texts, lookOf, count, out);
}

export function drawLabels(id, atlas, dpr, family, looks, texts, placements, count, width, height, reset) {
    live(id)?.drawLabels(atlas, dpr, family, looks, texts, placements, count, width, height, reset);
}

export function maxTextureSize(id) { return live(id)?.maxTextureSize() ?? 0; }
export function createTexture(id, texture, width, height, format) {
    return live(id)?.createTexture(texture, width, height, format) ?? false;
}
export function updateTextureRows(id, texture, firstRow, rowCount, view) {
    live(id)?.updateTextureRows(texture, firstRow, rowCount, view);
}
export function freeTexture(id, texture) { live(id)?.freeTexture(texture); }
export function setSlotColorMatrix(id, slot, view, stages, stamp) {
    live(id)?.setSlotColorMatrix(slot, view, stages, stamp);
}

export function resolveColor(id, spec) { return live(id)?.resolveColor(spec) ?? 0; }
export function pageTheme(id) { return live(id)?.pageTheme() ?? 0; }
export function setChartTheme(id, theme) { live(id)?.setChartTheme(theme); }
export function setChartRaster(id, raster) { live(id)?.setChartRaster(raster); }
export function prefersReducedMotion(id) { return live(id)?.prefersReducedMotion() ?? false; }
export function setTooltip(id, html) { live(id)?.setTooltip(html); }
export function placeTooltip(id, x, y) { live(id)?.placeTooltip(x, y); }
export function setInteractive(id, value) { live(id)?.setInteractive(value); }
export function setAttribution(id, html) { live(id)?.setAttribution(html); }
export function setZoomButtons(id, canIn, canOut) { live(id)?.setZoomButtons(canIn, canOut); }
export function restoreContext(id) { return live(id)?.restoreContext() ?? false; }
export function reinit(id) { return live(id)?.reinit() ?? false; }
