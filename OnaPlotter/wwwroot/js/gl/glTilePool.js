// Engine A's tile textures: pages of TEXTURE_2D_ARRAY, one size class per
// tile size, each tile a layer named by its request id. A tile layer then
// draws one instanced call per page its tiles sit on, with the layer index
// in the record, instead of a texture bind and attribute re-point per tile.
//
// Pages are a fixed number of layers (about 16 MB each at 256 px), added
// when a size class is full and deleted when one empties, so a layer never
// moves and a batch's layer indices stay valid while its tiles are
// resident (the engine never evicts a tile it draws). The engine's texture
// accounting (MapFrame.TextureBytes) counts the tiles; `allocatedBytes` is
// what the pages hold on the GPU, which the bench reports. A page goes only
// once it is empty, so after evictions a size class can hold up to all but
// one layer of every page as slack: allocatedBytes is the honest number,
// the tile count the lower bound.
//
// A slot is one number: page id * 65536 + layer. Pages bind on their own
// unit (UNIT_TILES), whatever unit an upload before left active.

import { UNIT_TILES } from './glPrograms.js';

export const SLOT_PAGE = 65536;
const PAGE_BYTES = 16 * 1024 * 1024;

export function createTilePool(gl, maxLayers) {
    const classes = new Map();
    const pages = new Map();
    const slots = new Map();
    let nextPage = 1;
    let allocated = 0;

    function layersFor(w, h) {
        return Math.max(1, Math.min(maxLayers, Math.floor(PAGE_BYTES / (w * h * 4))));
    }

    function addPage(cls) {
        const texture = gl.createTexture();
        gl.activeTexture(gl.TEXTURE0 + UNIT_TILES);
        gl.bindTexture(gl.TEXTURE_2D_ARRAY, texture);
        gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
        gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
        gl.texStorage3D(gl.TEXTURE_2D_ARRAY, 1, gl.RGBA8, cls.w, cls.h, cls.layers);
        const free = new Int32Array(cls.layers);
        for (let i = 0; i < cls.layers; i++) free[i] = cls.layers - 1 - i;
        const page = { id: nextPage++, cls, texture, free, freeCount: cls.layers };
        pages.set(page.id, page);
        cls.pages.push(page);
        allocated += cls.w * cls.h * 4 * cls.layers;
        return page;
    }

    function removePage(page) {
        gl.deleteTexture(page.texture);
        pages.delete(page.id);
        const list = page.cls.pages;
        list.splice(list.indexOf(page), 1);
        allocated -= page.cls.w * page.cls.h * 4 * page.cls.layers;
    }

    return {
        get allocatedBytes() { return allocated; },
        get resident() { return slots.size; },

        /** Uploads a decoded tile as the layer of request `id`; false when
         *  the context is gone. The bitmap is premultiplied already, and
         *  UNPACK_PREMULTIPLY_ALPHA is set as well for browsers that apply
         *  it to ImageBitmap sources. */
        add(id, bitmap) {
            if (gl.isContextLost()) return false;
            // A reload of a tile the pool holds: its old layer goes first.
            if (slots.has(id)) this.free(id);
            const w = bitmap.width;
            const h = bitmap.height;
            const key = w * 65536 + h;
            let cls = classes.get(key);
            if (!cls) {
                cls = { w, h, layers: layersFor(w, h), pages: [] };
                classes.set(key, cls);
            }
            let page = null;
            for (let i = 0; i < cls.pages.length && page === null; i++) if (cls.pages[i].freeCount > 0) page = cls.pages[i];
            page ??= addPage(cls);
            const layer = page.free[--page.freeCount];
            gl.activeTexture(gl.TEXTURE0 + UNIT_TILES);
            gl.bindTexture(gl.TEXTURE_2D_ARRAY, page.texture);
            gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true);
            try {
                gl.texSubImage3D(gl.TEXTURE_2D_ARRAY, 0, 0, 0, layer, w, h, 1, gl.RGBA, gl.UNSIGNED_BYTE, bitmap);
            } catch (e) {
                // The layer was never filled: it goes back, and a page that
                // holds nothing goes with it.
                page.free[page.freeCount++] = layer;
                if (page.freeCount === page.cls.layers) removePage(page);
                throw e;
            } finally {
                gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, false);
            }
            slots.set(id, page.id * SLOT_PAGE + layer);
            return true;
        },

        /** The slot of request `id`, or -1 when it holds none. */
        slot(id) {
            return slots.get(id) ?? -1;
        },

        page(pageId) {
            return pages.get(pageId)?.texture ?? null;
        },

        free(id) {
            const slot = slots.get(id);
            if (slot === undefined) return;
            slots.delete(id);
            const page = pages.get(Math.floor(slot / SLOT_PAGE));
            if (!page) return;
            page.free[page.freeCount++] = slot % SLOT_PAGE;
            if (page.freeCount === page.cls.layers) removePage(page);
        },

        /** The context is gone: forget every page without deleting it. */
        reset() {
            classes.clear();
            pages.clear();
            slots.clear();
            allocated = 0;
        },

        destroy() {
            for (const page of [...pages.values()]) removePage(page);
            this.reset();
        },
    };
}
