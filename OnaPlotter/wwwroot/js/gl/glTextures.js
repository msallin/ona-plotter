// Engine A's created textures (IGlBridge.CreateTexture): plain 2D textures
// an engine layer owns and fills row by row from C# memory, keyed by an id
// C# chose (GpuTexture.Id, never reused). The generic primitive under the
// radar picture (R8 cells, a colour table) and any later data or external
// picture layer; the tile pool (glTilePool.js) and the two atlases are
// separate and keep their units.
//
// Units. A created texture is bound for upload on UNIT_TEXTURES (3), the
// first unit of the created textures; a program that samples them binds
// them from there up at draw time. Units 0 (sprite atlas), 1 (tile pages)
// and 2 (label atlas) are never touched here, and the drawer rebinds what
// it samples every frame.
//
// Uploads. Rows arrive as a MemoryView over WASM memory (a GpuTexture's
// caller's span, e.g. RadarPolarImage.RowRun). They are copied into one
// reused staging array (let go with the last texture) and handed to
// texSubImage2D with an offset, rows tightly packed (UNPACK_ALIGNMENT 1 for the call),
// uploaded as given (no premultiplication). Once the staging array has
// reached the largest upload nothing here allocates per call. The staging
// array is CPU memory (up to twice the largest upload), not in the bench's
// texture bytes, which count what the GPU holds.
//
// Drawing. A quad record names created texture `id` by the texture value
// -2 - id (QuadRecord.CreatedTexture); its run binds it on UNIT_TEXTURES
// and the quad shader samples it as RGBA (an R8 texture reads (r, 0, 0, 1):
// it needs a program of its own, as the radar's).
//
// Context loss takes every texture: forgetAll() drops them without
// deleting and the owners make them again after the restore (C#'s
// GpuTexture sees the loss and re-creates on the restore's first frame).

import { UNIT_TEXTURES } from './glPrograms.js';

/** TextureFormat (Engine/Render/GpuTexture.cs). */
export const FORMAT_RGBA8 = 0;
export const FORMAT_R8 = 1;
/** TextureFilter. */
export const FILTER_NEAREST = 0;
export const FILTER_LINEAR = 1;

/** Bytes per texel of a format, or 0 for none. */
export function bytesPerTexel(format) {
    switch (format) {
        case FORMAT_RGBA8: return 4;
        case FORMAT_R8: return 1;
        default: return 0;
    }
}

/** `maxSize`: the GPU's MAX_TEXTURE_SIZE, the largest side made. */
export function createTextureStore(gl, maxSize) {
    const textures = new Map();
    let staging = new Uint8Array(0);
    let bytes = 0;

    function bind(entry) {
        gl.activeTexture(gl.TEXTURE0 + UNIT_TEXTURES);
        gl.bindTexture(gl.TEXTURE_2D, entry.texture);
    }

    function drop(id, entry) {
        gl.deleteTexture(entry.texture);
        textures.delete(id);
        bytes -= entry.width * entry.height * entry.bpp;
        if (textures.size === 0) staging = new Uint8Array(0);
    }

    return {
        get size() { return textures.size; },
        /** What the created textures hold on the GPU, for the bench. */
        get bytes() { return bytes; },
        get maxSize() { return maxSize; },

        /** The texture of `id` ({ texture, width, height, format }) or undefined. */
        get(id) { return textures.get(id); },

        /**
         * Makes texture `id` (replacing one it holds), clear, with immutable
         * storage. False, and nothing made, for a side outside 1..maxSize,
         * an unknown format or filter, a lost context, or storage the GPU
         * has no memory for.
         */
        create(id, width, height, format, filter) {
            const bpp = bytesPerTexel(format);
            if (gl.isContextLost() || bpp === 0 || (filter !== FILTER_NEAREST && filter !== FILTER_LINEAR)
                || !(width >= 1 && width <= maxSize && height >= 1 && height <= maxSize)
                || !Number.isInteger(width) || !Number.isInteger(height)) return false;
            const old = textures.get(id);
            if (old) drop(id, old);
            const entry = { texture: gl.createTexture(), width, height, format, bpp };
            bind(entry);
            const sample = filter === FILTER_LINEAR ? gl.LINEAR : gl.NEAREST;
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, sample);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, sample);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
            // WebGL clears immutable storage to 0 before first use. A large
            // texture can exceed the GPU's memory (64 MB at 4096 px RGBA):
            // the error flag is read here, where it is rare, and earlier
            // flags are drained first so only this call's counts.
            for (let i = 0; i < 8 && gl.getError() !== gl.NO_ERROR; i++);
            gl.texStorage2D(gl.TEXTURE_2D, 1, format === FORMAT_R8 ? gl.R8 : gl.RGBA8, width, height);
            if (gl.getError() === gl.OUT_OF_MEMORY) {
                gl.deleteTexture(entry.texture);
                return false;
            }
            textures.set(id, entry);
            bytes += width * height * bpp;
            return true;
        },

        /**
         * Rows firstRow .. firstRow + rowCount - 1 of texture `id` from a
         * MemoryView of rowCount * width * bpp bytes. A texture it does not
         * hold is a no-op; rows outside the texture or a view of another
         * length throw (a bug in C#, which checks the same).
         */
        updateRows(id, firstRow, rowCount, view) {
            const entry = textures.get(id);
            if (!entry || gl.isContextLost()) return;
            const length = rowCount * entry.width * entry.bpp;
            if (!(firstRow >= 0 && rowCount >= 0 && firstRow + rowCount <= entry.height)) {
                throw new Error(`gl: rows ${firstRow} + ${rowCount} outside texture ${id} of ${entry.height}`);
            }
            if (view.byteLength !== length) {
                throw new Error(`gl: ${rowCount} rows of texture ${id} are ${length} bytes, not ${view.byteLength}`);
            }
            if (rowCount === 0) return;
            if (staging.length < length) {
                let n = Math.max(64, staging.length);
                while (n < length) n *= 2;
                staging = new Uint8Array(n);
            }
            view.copyTo(staging);
            bind(entry);
            gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1);
            try {
                gl.texSubImage2D(gl.TEXTURE_2D, 0, 0, firstRow, entry.width, rowCount,
                    entry.format === FORMAT_R8 ? gl.RED : gl.RGBA, gl.UNSIGNED_BYTE, staging, 0);
            } finally {
                gl.pixelStorei(gl.UNPACK_ALIGNMENT, 4);
            }
        },

        /** Frees texture `id`; one it does not hold is a no-op. */
        free(id) {
            const entry = textures.get(id);
            if (entry) drop(id, entry);
        },

        /** The context is gone: forget every texture without deleting. */
        forgetAll() {
            textures.clear();
            bytes = 0;
            staging = new Uint8Array(0);
        },

        destroy() {
            for (const entry of textures.values()) gl.deleteTexture(entry.texture);
            this.forgetAll();
        },
    };
}
