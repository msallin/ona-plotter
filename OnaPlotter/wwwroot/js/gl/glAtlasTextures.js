// The atlas textures of the renderer (glRenderer.js): the sprites', the
// labels' and that of the map's names, each uploaded from a canvas that
// glAtlas.js draws into.
//
// Context loss takes every texture: forgetAll() drops them without
// deleting, and C# has them built again after the restore.

import { GLYPH_TEXTURE, MAP_NAME_TEXTURE, UNIT_ATLAS, UNIT_GLYPHS, UNIT_MAP_NAMES } from './glPrograms.js';
import { rasterizeSprites, addSprites, rasterizeLabels, addLabels, SPRITE_LAYOUT_HEADER } from './glAtlas.js';

// The label atlases' units, by what the records call them.
const LABEL_UNITS = { [GLYPH_TEXTURE]: UNIT_GLYPHS, [MAP_NAME_TEXTURE]: UNIT_MAP_NAMES };

/** `env`: createCanvas(w, h). */
export function createAtlasTextures(gl, env) {
    let sprites = null;
    const labels = { [GLYPH_TEXTURE]: null, [MAP_NAME_TEXTURE]: null };
    // The canvas each added sprite and label is drawn into (slotFor).
    let slotCanvas = null;

    function bind(unit, texture) {
        gl.activeTexture(gl.TEXTURE0 + unit);
        gl.bindTexture(gl.TEXTURE_2D, texture);
    }

    // A 2D texture for an atlas, bound on `unit`, linear and clamped.
    function createAtlasTexture(unit) {
        const texture = gl.createTexture();
        bind(unit, texture);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
        return texture;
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

    // Calls draw(slot) with the slot canvas and lets its backing store go.
    function withSlot(draw) {
        const slot = slotFor();
        try {
            draw(slot);
        } finally {
            release(slot);
        }
    }

    function forgetAll() {
        sprites = null;
        labels[GLYPH_TEXTURE] = labels[MAP_NAME_TEXTURE] = null;
        slotCanvas = null;
    }

    return {
        /** The sprite atlas's texture, or null. */
        get sprites() { return sprites; },

        /** The texture of label atlas `id`, or null. */
        labels(id) { return labels[id]; },

        /**
         * Sprites into the sprite atlas where C# placed them (see
         * IGlBridge.BuildSprites). reset: a new texture of the sheet's size,
         * what is drawn of it uploaded once. Otherwise each is uploaded alone
         * into the free room; false without a texture.
         */
        buildSprites(dpr, reset, specsView, layoutView) {
            if (!reset && !sprites) return false;
            const specs = specsView.slice();
            const layout = layoutView.slice();
            const rects = layout.subarray(SPRITE_LAYOUT_HEADER);
            if (reset) {
                if (sprites) gl.deleteTexture(sprites);
                sprites = createAtlasTexture(UNIT_ATLAS);
                const canvas = rasterizeSprites(env.createCanvas, layout[2], layout[3], dpr, specs, rects);
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, layout[0], layout[1], 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
                uploadCanvas(canvas, 0, 0);
                release(canvas);
            } else {
                bind(UNIT_ATLAS, sprites);
                withSlot((slot) => addSprites(slot, dpr, specs, rects, uploadCanvas));
            }
            return true;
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
            const looks = looksView.slice();
            const placements = placementView.slice();
            if (reset) {
                if (labels[id]) gl.deleteTexture(labels[id]);
                labels[id] = null;
                if (!(width > 0 && height > 0)) return;
                labels[id] = createAtlasTexture(LABEL_UNITS[id]);
                gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, width, height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
                const canvas = rasterizeLabels(env.createCanvas, dpr, family, looks, texts, placements, count);
                if (canvas) {
                    uploadCanvas(canvas, 0, 0);
                    release(canvas);
                }
                return;
            }
            if (!labels[id] || count === 0) return;
            bind(LABEL_UNITS[id], labels[id]);
            withSlot((slot) => addLabels(slot, dpr, family, looks, texts, placements, count, uploadCanvas));
        },

        /** The context is gone: forget every texture without deleting. */
        forgetAll,

        destroy() {
            if (sprites) gl.deleteTexture(sprites);
            for (const texture of Object.values(labels)) if (texture) gl.deleteTexture(texture);
            forgetAll();
        },
    };
}
