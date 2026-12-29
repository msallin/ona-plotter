// The GPU side of the scene: one vertex buffer and VAO per batch
// handle (C#'s BatchHandle, the same int on both sides), with an index
// buffer for indexed triangles, the draw order,
// and for quad batches the runs of records that share a texture page (one
// instanced draw per run).
//
// Uploads come as MemoryViews over WASM memory. They are copied into one
// reused staging array and handed to bufferData with an explicit length;
// once the staging array has reached the largest batch, an upload
// allocates nothing in this module (the runtime's MemoryView.copyTo makes
// one view object per call). It shrinks again when the largest batch of
// STAGING_REVIEW uploads needs less than a quarter of it. For a
// quad batch the texture id of each tile record is replaced, in staging,
// by its layer in the tile pool (glTilePool.js), and the runs are split
// where the page changes. The draw path (pointAt) creates nothing, by
// construction rather than by measurement.

import {
    BATCH_QUADS, BATCH_LINES, BATCH_RADAR, BATCH_INDEXED_TRIANGLES, QUAD_FLOATS, QUAD_TEXTURE, ATLAS_TEXTURE,
    RADAR_LUT, RADAR_PART0, RADAR_SPOKES, RADAR_CELLS, RADAR_ROWS_PER_PART, RADAR_TRIM, RADAR_OPACITY, RADAR_ORIGINS,
    RADAR_EXTENT, RADAR_CENTRE_Y, RADAR_MAX_PARTS, INDEXED_VERTEX_COUNT, INDEXED_INDEX_COUNT, INDEXED_HEADER_FLOATS, programFor,
} from './glPrograms.js';
import { SLOT_PAGE } from './glTilePool.js';
import { SLOT_COUNT } from './glColorMatrix.js';

/** Run page of the atlases (all stay bound for the frame). */
export const RUN_ATLAS = -1;
/** Run page of tiles the pool no longer holds: not drawn. */
export const RUN_MISSING = -2;

/** Uploads between two looks at whether the staging array is far too large. */
export const STAGING_REVIEW = 512;
/** Bytes of staging that are always kept. */
export const STAGING_KEEP = 65536;

function grow(array, length, Type) {
    if (array.length >= length) return array;
    let n = Math.max(64, array.length);
    while (n < length) n *= 2;
    return new Type(n);
}

/**
 * Rewrites a quad batch's texture slots for the GPU and splits it into
 * runs of consecutive records on the same page, written as
 * [start, count, page] triples into batch.runs (grown as needed) with
 * batch.runCount. A sprite keeps -1, a label -2 and a name of the map -3 (the
 * shader picks the atlas by it), all on RUN_ATLAS; a tile takes its layer and runs on its
 * page; a tile the pool lacks runs on RUN_MISSING. Example: ids
 * [7, 7, 9, -1] with 7 and 9 on page 3 layers 0 and 4 -> layers
 * [0, 0, 4, -1], runs [0, 3, 3,  3, 1, -1].
 */
export function splitRuns(batch, ints, floats, records, pool) {
    batch.runs = grow(batch.runs, records * 3, Int32Array);
    const runs = batch.runs;
    let n = 0;
    for (let i = 0; i < records; i++) {
        const at = i * QUAD_FLOATS + QUAD_TEXTURE;
        const id = ints[at];
        let page = RUN_ATLAS;
        let layer = id;
        if (id > ATLAS_TEXTURE) {
            const slot = pool.slot(id);
            page = slot < 0 ? RUN_MISSING : Math.floor(slot / SLOT_PAGE);
            layer = slot < 0 ? 0 : slot % SLOT_PAGE;
        }
        floats[at] = layer;
        if (n > 0 && runs[(n - 1) * 3 + 2] === page) {
            runs[(n - 1) * 3 + 1]++;
            continue;
        }
        runs[n * 3] = i;
        runs[n * 3 + 1] = 1;
        runs[n * 3 + 2] = page;
        n++;
    }
    batch.runCount = n;
}

/**
 * Reads a radar batch's one record into batch.radar: the colour table, spoke
 * origins and part texture ids (0 past the last part) and the sampling uniforms, which
 * the drawer binds and sets (glDraw.js). Throws for any other record count.
 */
export function readRadar(batch, ints, floats, records) {
    if (records !== 1) throw new Error(`gl: a radar batch holds one picture, not ${records}`);
    batch.radar ??= { textures: new Int32Array(2 + RADAR_MAX_PARTS), params: new Float32Array(4), opacity: 1, extent: 1, centreY: 0 };
    const r = batch.radar;
    r.textures[0] = ints[RADAR_LUT];
    r.textures[1] = ints[RADAR_ORIGINS];
    for (let k = 0; k < RADAR_MAX_PARTS; k++) r.textures[2 + k] = ints[RADAR_PART0 + k];
    r.params[0] = floats[RADAR_SPOKES];
    r.params[1] = floats[RADAR_CELLS];
    r.params[2] = floats[RADAR_ROWS_PER_PART];
    r.params[3] = floats[RADAR_TRIM];
    r.opacity = floats[RADAR_OPACITY];
    r.extent = floats[RADAR_EXTENT];
    r.centreY = floats[RADAR_CENTRE_Y];
}

/** Records (instances, or vertices for a plain list of triangles) in `bytes` of a kind. */
function recordCount(kind, bytes, programs) {
    return Math.floor(bytes / programFor(programs, kind).stride);
}

export function createBatchStore(gl, programs, pool) {
    const batches = new Map();
    let staging = new Uint8Array(0);
    let stagingPeak = 0;
    let stagingUploads = 0;
    let stagingInts = new Int32Array(0);
    let stagingFloats = new Float32Array(0);
    let order = new Int32Array(64);
    let orderLength = 0;

    function setStaging(bytes) {
        staging = bytes;
        stagingInts = new Int32Array(staging.buffer);
        stagingFloats = new Float32Array(staging.buffer);
    }

    // Staging for an upload of `bytes`.
    function stage(bytes) {
        stagingPeak = Math.max(stagingPeak, bytes);
        if (++stagingUploads >= STAGING_REVIEW) {
            if (staging.length > STAGING_KEEP && staging.length > 4 * stagingPeak) staging = new Uint8Array(0);
            stagingPeak = bytes;
            stagingUploads = 0;
        }
        const sized = grow(staging, bytes, Uint8Array);
        if (sized.buffer !== stagingInts.buffer) setStaging(sized);
    }

    function bindInstanceAttributes(program, buffer, firstRecord, enable) {
        gl.bindBuffer(gl.ARRAY_BUFFER, buffer);
        const base = firstRecord * program.stride;
        const instanced = program === programs.tri ? 0 : 1;
        for (const a of program.instance) {
            if (a.location < 0) continue;
            if (enable) {
                gl.enableVertexAttribArray(a.location);
                gl.vertexAttribDivisor(a.location, instanced);
            }
            gl.vertexAttribPointer(a.location, a.size, a.type, a.normalized, program.stride, base + a.offset);
        }
    }

    function buildVao(batch) {
        const program = programFor(programs, batch.kind);
        if (batch.vao) gl.deleteVertexArray(batch.vao);
        batch.vao = gl.createVertexArray();
        gl.bindVertexArray(batch.vao);
        if (program.corner >= 0) {
            gl.bindBuffer(gl.ARRAY_BUFFER, batch.kind === BATCH_LINES ? programs.lineCorners : programs.quadCorners);
            gl.enableVertexAttribArray(program.corner);
            gl.vertexAttribPointer(program.corner, 2, gl.FLOAT, false, 0, 0);
            gl.vertexAttribDivisor(program.corner, 0);
        }
        bindInstanceAttributes(program, batch.buffer, 0, true);
        // The VAO keeps its index buffer.
        if (batch.kind === BATCH_INDEXED_TRIANGLES) gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, batch.indices);
        gl.bindVertexArray(null);
        batch.vaoKind = batch.kind;
        batch.pointedAt = 0;
    }

    function uploadRecords(batch, bytes) {
        batch.count = recordCount(batch.kind, bytes, programs);
        if (batch.kind === BATCH_QUADS) splitRuns(batch, stagingInts, stagingFloats, batch.count, pool);
        else batch.runCount = 0;
        if (batch.kind === BATCH_RADAR) readRadar(batch, stagingInts, stagingFloats, batch.count);
        gl.bindBuffer(gl.ARRAY_BUFFER, batch.buffer);
        gl.bufferData(gl.ARRAY_BUFFER, staging, gl.DYNAMIC_DRAW, 0, bytes);
    }

    // The staged vertices and indices into a buffer each: WebGL keeps the two
    // apart. No VAO is bound here, or it would take the index buffer.
    function uploadIndexed(batch) {
        const vertexBytes = stagingInts[INDEXED_VERTEX_COUNT] * programs.tri.stride;
        const vertices = INDEXED_HEADER_FLOATS * 4;
        batch.count = stagingInts[INDEXED_INDEX_COUNT];
        gl.bindBuffer(gl.ARRAY_BUFFER, batch.buffer);
        gl.bufferData(gl.ARRAY_BUFFER, staging, gl.DYNAMIC_DRAW, vertices, vertexBytes);
        batch.indices ??= gl.createBuffer();
        gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, batch.indices);
        gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, staging, gl.DYNAMIC_DRAW, vertices + vertexBytes, batch.count * 2);
    }

    return {
        /** How many batches are held (tests). */
        get size() { return batches.size; },
        get(handle) { return batches.get(handle); },

        /** Creates or replaces a batch from a MemoryView (or any object
         *  with byteLength and copyTo(target)); `slot` is its SceneSlot,
         *  whose colour matrix it draws with (glColorMatrix.js). */
        upload(handle, kind, slot, group, ox, oy, view) {
            if (!(Number.isInteger(slot) && slot >= 0 && slot < SLOT_COUNT)) throw new Error(`gl: no scene slot ${slot}`);
            let batch = batches.get(handle);
            if (!batch) {
                batch = {
                    kind, slot, group, ox, oy, buffer: gl.createBuffer(), indices: null, vao: null, vaoKind: -1, pointedAt: 0,
                    count: 0, runs: new Int32Array(0), runCount: 0,
                };
                batches.set(handle, batch);
            }
            const bytes = view.byteLength;
            stage(bytes);
            view.copyTo(staging);
            batch.kind = kind;
            batch.slot = slot;
            batch.group = group;
            batch.ox = ox;
            batch.oy = oy;
            if (kind === BATCH_INDEXED_TRIANGLES) uploadIndexed(batch);
            else uploadRecords(batch, bytes);
            if (batch.vaoKind !== kind) buildVao(batch);
        },

        /** Another origin for a batch whose records stay. */
        move(handle, ox, oy) {
            const batch = batches.get(handle);
            if (!batch) return;
            batch.ox = ox;
            batch.oy = oy;
        },

        remove(handle) {
            const batch = batches.get(handle);
            if (!batch) return;
            gl.deleteBuffer(batch.buffer);
            if (batch.indices) gl.deleteBuffer(batch.indices);
            if (batch.vao) gl.deleteVertexArray(batch.vao);
            batches.delete(handle);
        },

        /** The draw order from a MemoryView of handles. */
        setOrder(view) {
            order = grow(order, view.length, Int32Array);
            view.copyTo(order);
            orderLength = view.length;
        },

        get order() { return order; },
        get orderLength() { return orderLength; },

        /** Points the batch's instance attributes at record `first` (a
         *  quad run) inside its own VAO, which must be bound. */
        pointAt(batch, first) {
            if (batch.pointedAt === first) return;
            bindInstanceAttributes(programFor(programs, batch.kind), batch.buffer, first, false);
            batch.pointedAt = first;
        },

        /** The GPU objects are gone (context lost): forget them without
         *  deleting. C# uploads every batch into the restore's new store. */
        forgetAll() {
            batches.clear();
            orderLength = 0;
            setStaging(new Uint8Array(0));
        },

        destroy() {
            for (const handle of [...batches.keys()]) this.remove(handle);
            this.forgetAll();
        },
    };
}
