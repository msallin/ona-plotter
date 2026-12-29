// One chart renderer: the canvas and its WebGL2 context, the batch
// store, the tile pool and loader, the sprite and label atlases, the
// created textures (glTextures.js) and slot colour chains
// (glColorMatrix.js), input and page chrome, the frame loop and the
// context-loss handling.
// glInterop.js holds the live one and exposes it to C#; this module takes
// its browser dependencies as `env` so node:test drives it with fakes.
//
// Frame loop. C# asks for frames (requestFrame) and keeps the one wake
// timer (armWake); a pointerdown starts the loop at once. Each animation
// frame calls C#'s Frame(t), which runs the engine and calls draw() when
// something changed; C# stops asking at rest, so an idle map costs
// nothing. A frame first uploads a few of the decoded tiles that wait
// (glTiles.js), and asks for the next itself while more do. The wake
// timer calls C#'s Wake(now), which decides whether anything is due; the
// browser's `online` event calls NetworkOnline(now).
//
// Context loss. On webglcontextlost the default is prevented (so the
// browser restores), the loop and the wake timer stop, every request is
// aborted and every GPU object forgotten (the created textures too:
// their owners make them again), and C# is told; on
// webglcontextrestored everything on the GPU is built again as at the
// start, its limits read again (another GPU or a software rasteriser may
// have taken over), and C# re-uploads everything. While
// lost the wake timer still runs for the one timer C# arms then, its
// restore deadline: a context that does not come back is asked to restore
// once, then C# reports the engine failed. A restore whose rebuild throws
// reports RendererFailed. Either way the page says that the chart is
// unavailable; the rest of the app goes on. A later restore that builds
// draws the chart again.
//
// reinit() is a loss and a restore on purpose (C# starts the engine
// afresh with it): it loses the context through the extension and restores it
// from the lost handler, on a later task.
//
// DOM. The renderer mounts into an element of its own inside the page's
// map element, so Blazor's element keeps its classes and children and
// unmount leaves it as it was. That element is the map container of the
// data-ona-* hooks (OnaPlotter.UiTests/README.md): data-ona-map once
// the canvas, the input handlers and the chrome are attached.

import { createPrograms, GLYPH_TEXTURE, MAP_NAME_TEXTURE, UNIT_ATLAS, UNIT_GLYPHS, UNIT_MAP_NAMES } from './glPrograms.js';
import { createBatchStore } from './glBuffers.js';
import { createDrawer, MIN_DEPTH_BITS } from './glDraw.js';
import { createTilePool } from './glTilePool.js';
import { createTextureStore } from './glTextures.js';
import { createSlotMatrices } from './glColorMatrix.js';
import { createTileLoader } from './glTiles.js';
import { rasterizeSprites, addSprites, measureLabels, rasterizeLabels, addLabels,
    SPRITE_LAYOUT_HEADER } from './glAtlas.js';
import { attachInput } from './glInput.js';
import { createChrome } from './glChrome.js';
import { cameraToHandle, cameraScreenPoint, CAM_LENGTH } from './glCamera.js';
import { resolveColor as resolveCssVar } from '../cssColor.js';
import { EFFECTIVE_LIGHT_CLASS, PALETTE_CLASSES } from '../themeClasses.js';
import { ATTR } from '../domHookKinds.js';
import { installTestHandle, removeTestHandle } from '../mapTestHandle.js';

export const CONTEXT_ATTRIBUTES = Object.freeze({
    // Opaque, so the compositor need not blend the whole chart over the
    // page: the drawer clears to the chart theme's background colour.
    alpha: false,
    antialias: false,
    depth: true,
    stencil: false,
    premultipliedAlpha: true,
    preserveDrawingBuffer: false,
    powerPreference: 'default',
    // A software rasteriser (SwiftShader, llvmpipe) draws a moving chart at
    // a few frames a second, which beats no chart.
    failIfMajorPerformanceCaveat: false,
});

/** The largest atlas side: 4096, or less where the GPU's textures are smaller. */
export const ATLAS_MAX_SIZE = 4096;

export function atlasMaxSize(maxTextureSize) {
    return Math.min(ATLAS_MAX_SIZE, maxTextureSize > 0 ? maxTextureSize : ATLAS_MAX_SIZE);
}

/** Packs "#rrggbb" / "rgb(a)(...)" (a canvas's normalised fillStyle) as Rgba.Packed. */
export function packCssColor(normalized) {
    let r = 0, g = 0, b = 0, a = 255;
    const hex = /^#([0-9a-f]{6})$/i.exec(normalized);
    if (hex) {
        const v = parseInt(hex[1], 16);
        r = v >> 16; g = (v >> 8) & 0xff; b = v & 0xff;
    } else {
        const m = /^rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)\s*(?:,\s*([\d.]+)\s*)?\)$/i.exec(normalized);
        if (m) {
            r = Math.round(Number(m[1])); g = Math.round(Number(m[2])); b = Math.round(Number(m[3]));
            a = m[4] === undefined ? 255 : Math.round(Number(m[4]) * 255);
        }
    }
    return (r | (g << 8) | (b << 16) | (a << 24)) | 0;
}

/**
 * env: { document, window, now, raf, cancelRaf, setTimeout, clearTimeout,
 *        fetch, createImageBitmap, createCanvas(w, h), ResizeObserver,
 *        MutationObserver, devicePixelRatio(), userAgent, platform }
 * net: the C# exports (GlExports).
 * Throws when the browser gives no fitting WebGL2 context (none, or one with
 * a depth buffer under MIN_DEPTH_BITS).
 */
export function createGlRenderer(env, net) {
    const canvas = env.document.createElement('canvas');
    const gl = canvas.getContext('webgl2', CONTEXT_ATTRIBUTES);
    if (!gl) throw new Error('gl: WebGL2 is not available');
    // Taken now: a lost context answers getExtension with null, and the
    // restore needs this object.
    const loseExtension = gl.getExtension('WEBGL_lose_context');
    // Renderer state, not GPU state: kept across a context loss.
    const matrices = createSlotMatrices();
    const background = new Float32Array(3);
    // The lines' casing, red, green, blue and alpha; none while alpha is 0.
    const casing = new Float32Array(4);
    let depthBits, maxTextureSize, atlasMax, pool, programs, store, textures, drawer;

    // The context's limits and all that is built on them, at the start and
    // for a restored context. Throws for one that cannot draw the chart.
    function buildGpu() {
        depthBits = gl.getParameter(gl.DEPTH_BITS);
        if (!(depthBits >= MIN_DEPTH_BITS)) throw new Error(`gl: a ${depthBits}-bit depth buffer, ${MIN_DEPTH_BITS} needed`);
        maxTextureSize = gl.getParameter(gl.MAX_TEXTURE_SIZE);
        atlasMax = atlasMaxSize(maxTextureSize);
        pool = createTilePool(gl, gl.getParameter(gl.MAX_ARRAY_TEXTURE_LAYERS));
        programs = createPrograms(gl);
        store = createBatchStore(gl, programs, pool);
        textures = createTextureStore(gl, maxTextureSize);
        drawer = createDrawer(gl, depthBits, pool, matrices, textures, background, casing);
    }

    try {
        buildGpu();
    } catch (e) {
        loseExtension?.loseContext();
        throw e;
    }
    const camera = new Float64Array(CAM_LENGTH);
    const drawn = new Float64Array(CAM_LENGTH);
    let hasDrawn = false;
    // Whether the canvas holds a picture. An opaque canvas without one is
    // black, so until then it is see-through and the host's background shows.
    let shown = false;
    let lost = false;
    let reiniting = false;
    let rafId = 0;
    let wakeId = 0;
    let restoreId = 0;
    let atlas = null;
    // The label atlases' textures, by what the records call them.
    const LABEL_UNITS = { [GLYPH_TEXTURE]: UNIT_GLYPHS, [MAP_NAME_TEXTURE]: UNIT_MAP_NAMES };
    const labelTextures = { [GLYPH_TEXTURE]: null, [MAP_NAME_TEXTURE]: null };
    let parent = null;
    let host = null;
    let input = null;
    let chrome = null;
    let observer = null;
    let themeObserver = null;
    let ratioQuery = null;
    // Its matches follows the system.
    const reducedMotion = env.window.matchMedia?.('(prefers-reduced-motion: reduce)');
    let targetWidth = 1;
    let targetHeight = 1;
    let interactive = false;
    const measured = new Float64Array(3);
    let ints = new Int32Array(0);
    const colorCanvas = env.createCanvas(1, 1).getContext('2d');
    // Text is measured on a 1 x 1 canvas made once; only its font changes.
    const measureCtx = env.createCanvas(1, 1).getContext('2d');
    let sizesScratch = new Float64Array(0);
    // The canvas each added sprite and label is drawn into (slotFor).
    let slotCanvas = null;

    const loader = createTileLoader({
        fetch: env.fetch,
        decode: (blob) => env.createImageBitmap(blob, { premultiplyAlpha: 'premultiply', colorSpaceConversion: 'none' }),
        upload: (id, bitmap) => (lost ? null : pool.add(id, bitmap)),
        release: (id) => { if (!lost) pool.free(id); },
        onLoaded: (id, w, h, page, t) => net.TileLoaded(id, w, h, page.id, page.layers, t),
        onBytes: (id, length, t) => net.TileBytesReady(id, length, t),
        onFailed: (id, status, t) => net.TileFailed(id, status, t),
        // A hidden page runs no frames, and has none an upload could hold up.
        onReady: () => {
            if (env.document.hidden) loader.uploadReady(env.now(), true);
            else requestFrame();
        },
        now: env.now,
        setTimeout: env.setTimeout,
        clearTimeout: env.clearTimeout,
    });

    const onFrame = (t) => {
        rafId = 0;
        if (lost) return;
        // Before the engine's frame, which then draws them. The next frame
        // takes the rest, also on a chart that is otherwise still.
        if (loader.uploadReady(t)) requestFrame();
        net.Frame(t);
    };
    // Also while lost: C# keeps its context-restore deadline on it.
    const onWake = () => {
        wakeId = 0;
        net.Wake(env.now());
    };
    const onOnline = () => net.NetworkOnline(env.now());

    function requestFrame() {
        if (rafId !== 0 || lost) return;
        rafId = env.raf(onFrame);
    }

    // A 2D texture for an atlas, bound on `unit`, linear and clamped.
    function createAtlasTexture(unit) {
        const texture = gl.createTexture();
        gl.activeTexture(gl.TEXTURE0 + unit);
        gl.bindTexture(gl.TEXTURE_2D, texture);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
        return texture;
    }

    function forgetLabelTextures() {
        labelTextures[GLYPH_TEXTURE] = labelTextures[MAP_NAME_TEXTURE] = null;
    }

    // Uploads a canvas into the bound 2D texture at (x, y), premultiplied.
    function uploadCanvas(canvas, x, y) {
        gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true);
        gl.texSubImage2D(gl.TEXTURE_2D, 0, x, y, gl.RGBA, gl.UNSIGNED_BYTE, canvas);
        gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
    }

    // Lets a canvas's backing store go now (up to 64 MB at 4096 px, and iOS
    // counts every canvas against one small budget) rather than at garbage
    // collection.
    function release(canvas) {
        canvas.width = 0;
        canvas.height = 0;
    }

    // The one slot canvas, kept with its context from call to call; its
    // backing store is let go (release) before each call returns (contract
    // §5.3). A new one where the browser lost its 2D context, which would
    // upload blank.
    function slotFor() {
        if (slotCanvas === null || slotCanvas.getContext('2d')?.isContextLost?.()) slotCanvas = env.createCanvas(1, 1);
        return slotCanvas;
    }

    function clearWake() {
        if (wakeId !== 0) env.clearTimeout(wakeId);
        wakeId = 0;
    }

    const onRestoreTimer = () => {
        restoreId = 0;
        loseExtension.restoreContext();
    };

    const onLost = (e) => {
        e.preventDefault();
        // Lost again while it was restored, the wake is C#'s restore
        // deadline, which it arms once per loss it hears of: it runs on.
        if (!lost) clearWake();
        lost = true;
        hideCanvas();
        if (rafId !== 0) env.cancelRaf(rafId);
        rafId = 0;
        loader.reset();
        pool.reset();
        // The restore makes new stores (buildGpu), but until then these are
        // what uploads and frees act on: none may free an object of the
        // context that is gone. The owners send their content again after the
        // restore.
        textures.forgetAll();
        store.forgetAll();
        atlas = null;
        slotCanvas = null;
        forgetLabelTextures();
        net.ContextLost(env.now());
        if (reiniting) {
            reiniting = false;
            restoreId = env.setTimeout(onRestoreTimer, 0);
        }
    };
    const onRestored = () => {
        try {
            buildGpu();
        } catch {
            // Lost again while building: the next restore builds, or C#'s
            // restore deadline runs out.
            if (gl.isContextLost()) return;
            // The context came back but cannot draw the chart (its programs
            // do not build, a shallow depth buffer): C# reports the engine
            // failed, and the page says that the chart is unavailable.
            net.RendererFailed(env.now());
            return;
        }
        lost = false;
        net.ContextRestored(env.now());
    };
    canvas.addEventListener('webglcontextlost', onLost);
    canvas.addEventListener('webglcontextrestored', onRestored);

    function measure() {
        if (!host) return;
        // The unrounded CSS box: a fractional width (a 50% column, a
        // zoomed page) gets the backing store it really covers.
        const rect = host.getBoundingClientRect();
        const dpr = env.devicePixelRatio() || 1;
        measured[0] = rect.width;
        measured[1] = rect.height;
        measured[2] = dpr;
        targetWidth = Math.max(1, Math.round(rect.width * dpr));
        targetHeight = Math.max(1, Math.round(rect.height * dpr));
    }

    function hideCanvas() {
        shown = false;
        // Not visibility, which would also stop the pointer events.
        canvas.style.opacity = '0';
    }

    function draw() {
        if (lost || !host) return;
        if (canvas.width !== targetWidth) canvas.width = targetWidth;
        if (canvas.height !== targetHeight) canvas.height = targetHeight;
        drawer.draw(store, programs, camera, atlas, labelTextures[GLYPH_TEXTURE], labelTextures[MAP_NAME_TEXTURE]);
        drawn.set(camera);
        hasDrawn = true;
        if (!shown) {
            shown = true;
            canvas.style.opacity = '';
        }
    }

    // Reads the canvas's CSS background colour and the lines' casing, which
    // are the chart theme's. The background also goes to the host, which shows
    // while the canvas has no picture and where a resize has not reached.
    // Whether either changed.
    function readChartColors() {
        const style = env.window.getComputedStyle(canvas);
        host.style.background = style.backgroundColor;
        const background32 = packCssColor(style.backgroundColor);
        colorCanvas.fillStyle = 'rgba(0, 0, 0, 0)';
        colorCanvas.fillStyle = style.getPropertyValue('--map-casing').trim();
        const casing32 = packCssColor(String(colorCanvas.fillStyle));
        const changedBackground = unpack(background32, background);
        return unpack(casing32, casing) || changedBackground;
    }

    // A packed colour into 0..1 channels, as many as `into` holds. Whether
    // they changed.
    function unpack(packed, into) {
        let changed = false;
        for (let k = 0; k < into.length; k++) {
            const before = into[k];
            into[k] = ((packed >>> (8 * k)) & 0xff) / 255;
            if (into[k] !== before) changed = true;
        }
        return changed;
    }

    // Which of PALETTE_CLASSES the chart's ancestors carry, one bit each:
    // the classes the background follows.
    function paletteKey() {
        let key = 0;
        for (let el = parent; el; el = el.parentElement) {
            for (let i = 0; i < PALETTE_CLASSES.length; i++) {
                if (el.classList.contains(PALETTE_CLASSES[i])) key |= 1 << i;
            }
        }
        return key;
    }

    // The theme and night classes sit on the page's elements around the
    // chart, and change without a frame of the engine's. Other classes of
    // theirs change far more often, and leave the background be.
    function watchBackground() {
        readChartColors();
        let paletteBits = paletteKey();
        themeObserver = new env.MutationObserver(() => {
            const key = paletteKey();
            if (key === paletteBits) return;
            paletteBits = key;
            // Read also while nothing is shown: the next draw clears to it.
            if (readChartColors() && shown) draw();
        });
        for (let el = parent; el; el = el.parentElement) {
            themeObserver.observe(el, { attributes: true, attributeFilter: ['class'] });
        }
    }

    function report() {
        measure();
        input?.invalidateRect();
        net.Resize(measured[0], measured[1], measured[2]);
    }

    function watchRatio() {
        ratioQuery?.removeEventListener('change', onRatio);
        ratioQuery = env.window.matchMedia?.(`(resolution: ${env.devicePixelRatio()}dppx)`) ?? null;
        ratioQuery?.addEventListener('change', onRatio);
    }

    function onRatio() {
        watchRatio();
        input?.updateRatio();
        report();
    }

    function onReducedMotion() {
        net.ReducedMotion(reducedMotion.matches);
    }

    function loseContext() {
        if (!loseExtension || lost) return false;
        loseExtension.loseContext();
        return true;
    }

    function restoreContext() {
        if (!loseExtension || !lost) return false;
        loseExtension.restoreContext();
        return true;
    }

    // The test handle's scratch: a screen point.
    const point = new Float64Array(2);
    const handle = {
        cameraInto(out) { cameraToHandle(hasDrawn ? drawn : camera, out); },
        setCamera(lat, lon, zoom, bearingDeg) { net.CameraStep(lat, lon, zoom, bearingDeg); },
        endCamera() { net.CameraEnd(); },
        // Settled moves (mapTestHandle.js) from C#'s camera, so a second
        // one before the next frame adds to the first.
        panBy(dx, dy) { net.CameraPanBy(dx, dy); },
        setView(lat, lon, zoom) { net.CameraJump(lat, lon, zoom); },
        screenPointOf(lat, lon) {
            cameraScreenPoint(hasDrawn ? drawn : camera, lat, lon, point);
            const box = host?.getBoundingClientRect();
            return { x: (box?.left ?? 0) + point[0], y: (box?.top ?? 0) + point[1] };
        },
        loseContext,
        restoreContext,
    };

    // C#'s ids, copied into one array that is kept: valid until the next call,
    // its first view.length entries.
    function readIds(view) {
        if (ints.length < view.length) ints = new Int32Array(Math.max(view.length, ints.length * 2, 64));
        view.copyTo(ints);
        return ints;
    }

    return {
        // What the tests look at; C# reads none of it.
        canvas,
        gl,
        get isLost() { return lost; },
        get tiles() { return loader; },
        get pool() { return pool; },
        get textures() { return textures; },
        get batches() { return store; },
        get depthBits() { return depthBits; },
        get element() { return host; },

        mount(elementId) {
            const target = env.document.getElementById(elementId);
            if (!target) throw new Error(`gl: no element #${elementId}`);
            if (host) throw new Error('gl: already mounted');
            parent = target;
            host = env.document.createElement('div');
            host.className = 'ona-gl-map';
            canvas.className = 'ona-gl-canvas';
            host.append(canvas);
            hideCanvas();
            parent.append(host);
            watchBackground();
            chrome = createChrome(host, env.document, (dir) => net.ZoomButton(dir));
            input = attachInput(canvas, {
                pointer: (type, id, x, y, dx, dy, t, buttons, kind) => net.Pointer(type, id, x, y, dx, dy, t, buttons, kind),
                leave: (t) => net.PointerLeave(t),
                cancelAll: (t) => net.CancelInput(t),
                startFrame: requestFrame,
            }, env);
            observer = new env.ResizeObserver(report);
            observer.observe(host);
            env.window.addEventListener('online', onOnline);
            watchRatio();
            reducedMotion?.addEventListener('change', onReducedMotion);
            measure();
            host.setAttribute(ATTR.map, '');
            installTestHandle(handle);
        },

        unmount() {
            if (rafId !== 0) env.cancelRaf(rafId);
            rafId = 0;
            clearWake();
            if (restoreId !== 0) env.clearTimeout(restoreId);
            restoreId = 0;
            reiniting = false;
            input?.detach();
            observer?.disconnect();
            themeObserver?.disconnect();
            ratioQuery?.removeEventListener('change', onRatio);
            reducedMotion?.removeEventListener('change', onReducedMotion);
            env.window.removeEventListener('online', onOnline);
            chrome?.destroy();
            removeTestHandle(handle);
            canvas.removeEventListener('webglcontextlost', onLost);
            canvas.removeEventListener('webglcontextrestored', onRestored);
            loader.destroy();
            if (!lost) {
                store.destroy();
                pool.destroy();
                textures.destroy();
                if (atlas) gl.deleteTexture(atlas);
                for (const texture of Object.values(labelTextures)) if (texture) gl.deleteTexture(texture);
            }
            atlas = null;
            slotCanvas = null;
            forgetLabelTextures();
            // Let the drawing buffer go also when the context is lost (no
            // extension call can reach a lost context); the canvas is
            // garbage once dropped.
            canvas.width = 0;
            canvas.height = 0;
            canvas.remove();
            host?.remove();
            parent = host = input = chrome = observer = themeObserver = ratioQuery = null;
            // Hand the GPU memory back now rather than at garbage collection.
            if (!lost) loseExtension?.loseContext();
        },

        measureViewport(out) {
            measure();
            out.set(measured);
        },

        setCamera(cx, cy, scale, sin, cos, width, height) {
            camera[0] = cx; camera[1] = cy; camera[2] = scale; camera[3] = sin;
            camera[4] = cos; camera[5] = width; camera[6] = height;
        },

        uploadBatch(handleId, kind, slot, group, ox, oy, view) {
            if (!lost) store.upload(handleId, kind, slot, group, ox, oy, view);
        },
        moveBatch(handleId, ox, oy) { if (!lost) store.move(handleId, ox, oy); },
        removeBatch(handleId) { if (!lost) store.remove(handleId); },
        setDrawOrder(view) { if (!lost) store.setOrder(view); },

        draw,

        requestFrame,
        armWake(delayMs) {
            clearWake();
            wakeId = env.setTimeout(onWake, delayMs);
        },
        clearWake,

        addSource(source, template, kind) { loader.addSource(source, template, kind); },
        removeSource(source) { loader.removeSource(source); },
        requestTiles(view) {
            if (!lost) loader.request(readIds(view), view.length);
        },
        cancelTiles(view) { loader.cancel(readIds(view), view.length); },
        freeTiles(view) { loader.free(readIds(view), view.length); },
        takeTileBytes(id, view) { return loader.takeBytes(id, view); },

        /**
         * Sprites into the sprite atlas where C# placed them (see
         * IGlBridge.BuildSprites). reset: a new texture of the sheet's size,
         * what is drawn of it uploaded once. Otherwise each is uploaded alone
         * into the free room; false without a texture.
         */
        buildSprites(dpr, reset, specsView, layoutView) {
            if (lost || (!reset && !atlas)) return false;
            const specs = specsView.slice();
            const layout = layoutView.slice();
            const rects = layout.subarray(SPRITE_LAYOUT_HEADER);
            if (reset) {
                if (atlas) gl.deleteTexture(atlas);
                atlas = createAtlasTexture(UNIT_ATLAS);
                const canvas = rasterizeSprites(env.createCanvas, layout[2], layout[3], dpr, specs, rects);
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, layout[0], layout[1], 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
                uploadCanvas(canvas, 0, 0);
                release(canvas);
            } else {
                gl.activeTexture(gl.TEXTURE0 + UNIT_ATLAS);
                gl.bindTexture(gl.TEXTURE_2D, atlas);
                const slot = slotFor();
                try {
                    addSprites(slot, dpr, specs, rects, uploadCanvas);
                } finally {
                    release(slot);
                }
            }
            return true;
        },

        /** The largest atlas side (the atlases are sized within it). */
        maxAtlasSize() { return atlasMax; },

        /** The GPU's MAX_TEXTURE_SIZE: the largest side of a created texture. */
        maxTextureSize() { return maxTextureSize; },
        /** False, nothing made, while lost or for a size the GPU cannot hold. */
        createTexture(texture, width, height, format) {
            return !lost && textures.create(texture, width, height, format);
        },
        updateTextureRows(texture, firstRow, rowCount, view) {
            if (!lost) textures.updateRows(texture, firstRow, rowCount, view);
        },
        freeTexture(texture) { if (!lost) textures.free(texture); },
        /** Kept while lost: a matrix is the renderer's, not the GPU's. */
        setSlotColorMatrix(slot, view, stages, stamp) { matrices.set(slot, view, stages, stamp); },

        measureLabels(dpr, family, looksView, texts, lookView, count, outView) {
            const looks = looksView.slice();
            const lookOf = lookView.slice();
            if (sizesScratch.length < 2 * count) sizesScratch = new Float64Array(2 * count);
            measureLabels(measureCtx, dpr, family, looks, texts, lookOf, count, sizesScratch);
            outView.set(sizesScratch.subarray(0, Math.min(2 * count, outView.length)));
        },

        /**
         * Labels into the label atlas `id` (GLYPH_TEXTURE or
         * MAP_NAME_TEXTURE; GlyphAtlas.cs decides where). reset:
         * a new texture of width x height, clear (0 x 0: none), and every
         * placement drawn into one canvas, uploaded once. Otherwise each
         * placement is drawn into the slot canvas at the size of its slot
         * (the box and its clear padding) and uploaded there alone.
         */
        drawLabels(id, dpr, family, looksView, texts, placementView, count, width, height, reset) {
            if (lost) return;
            const looks = looksView.slice();
            const placements = placementView.slice();
            if (reset) {
                if (labelTextures[id]) gl.deleteTexture(labelTextures[id]);
                labelTextures[id] = null;
                if (!(width > 0 && height > 0)) return;
                labelTextures[id] = createAtlasTexture(LABEL_UNITS[id]);
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, width, height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
                const canvas = rasterizeLabels(env.createCanvas, dpr, family, looks, texts, placements, count);
                if (canvas) {
                    uploadCanvas(canvas, 0, 0);
                    release(canvas);
                }
                return;
            }
            if (!labelTextures[id] || count === 0) return;
            gl.activeTexture(gl.TEXTURE0 + LABEL_UNITS[id]);
            gl.bindTexture(gl.TEXTURE_2D, labelTextures[id]);
            const slot = slotFor();
            try {
                addLabels(slot, dpr, family, looks, texts, placements, count, uploadCanvas);
            } finally {
                release(slot);
            }
        },

        /**
         * The theme themeApply.js put on the page, as C# numbers its looks:
         * 0 dark, 1 light, 2 high contrast, which also has the light class.
         */
        pageTheme() {
            const classes = env.document.documentElement?.classList;
            if (classes?.contains('theme-high-contrast')) return 2;
            return classes?.contains('theme-effective-light') ? 1 : 0;
        },

        /** The canvas takes this look's colour tokens (app.css). */
        setChartTheme(theme) {
            canvas.setAttribute('data-chart-theme', theme);
            if (host && readChartColors() && shown) draw();
        },

        setChartRaster(raster) {
            if (raster) canvas.setAttribute('data-chart-raster', '');
            else canvas.removeAttribute('data-chart-raster');
            if (host && readChartColors() && shown) draw();
        },

        /** Whether themeApply.js put the page in its light palette. */
        isLightTheme() {
            return env.document.documentElement?.classList?.contains(EFFECTIVE_LIGHT_CLASS) === true;
        },

        /** Whether the system asks for less motion (app.css's reduced-motion rules). */
        prefersReducedMotion() {
            return reducedMotion?.matches === true;
        },

        resolveColor(spec) {
            const style = env.window.getComputedStyle(canvas);
            const css = resolveCssVar(spec, (name) => style.getPropertyValue(name));
            colorCanvas.fillStyle = '#000000';
            colorCanvas.fillStyle = css;
            return packCssColor(String(colorCanvas.fillStyle));
        },

        setTooltip(html) { chrome?.setTooltip(html); },
        placeTooltip(x, y) { chrome?.placeTooltip(x, y); },
        setInteractive(value) {
            if (value === interactive) return;
            interactive = value;
            host?.classList.toggle('ona-gl-interactive', value);
        },
        setAttribution(html) { chrome?.setAttribution(html); },
        setZoomButtons(canIn, canOut) { chrome?.setZoomButtons(canIn, canOut); },
        loseContext,
        restoreContext,

        /** Loses the context and restores it on a later task; false (and
         *  nothing pending) without the extension or while lost. */
        reinit() {
            if (!loseExtension || lost || reiniting) return false;
            reiniting = true;
            loseExtension.loseContext();
            return true;
        },
    };
}
