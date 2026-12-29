// Draws the scene: every batch in C#'s draw order with its own
// float64-built matrix, premultiplied blending, and single coverage.
//
// Single coverage. A batch's coverage group (C#'s SceneBatch.CoverageGroup:
// a tile layer, a path, a fill) must not paint a pixel twice where its geometry
// overlaps: a tile layer's ancestor under its loaded children, the round
// caps where two segments of a track meet, a track crossing itself. Each
// group gets the next slice of the depth range, below every earlier one,
// so it always passes over what was drawn before; inside the slice a
// fragment goes deeper the more it covers (lines), or all equally deep
// (tiles, fills), and the depth test LESS lets no weaker-or-equal fragment
// blend over a stronger one. Interiors therefore blend once, as an SVG
// stroke with stroke-opacity does, and a layer's tint alpha is a layer
// opacity; only an anti-aliased fringe can take a stronger fragment over
// a weaker one. A loaded child's transparent texels hide its ancestor
// there too: intended, the child is the better picture of that place.
// Batches without a group (sprites) draw with the depth test off.
//
// Casing. A theme may give the lines over the chart a rim (the token
// --map-casing, on a dark chart). Such batches draw twice: first the lines of
// the whole coverage group, then the rim at their sides, which the depth test
// keeps off every one of them, so that no line blends over its own group's
// rim. Lines of the tile slots are the chart's own and have none.
//
// Slot colour chain. A batch whose slot has a colour chain draws with
// u_batch.w = 1 and that chain on its program (glColorMatrix.js), which
// uploads only when the program holds other values; with none it is 0 and
// the shader skips it.
//
// Radar pictures. A radar batch (one picture) binds its colour table on
// UNIT_TEXTURES, its spoke origins and its cell parts on the units after it, then sets
// UNIT_TILES active again; a picture any of whose textures the store does
// not hold (not made yet, or not again after a restore) is not drawn at
// all, never in part.
//
// Depth precision. A slice holds 2^(DEPTH_BITS - 8) groups' worth of
// steps: 256 coverage levels per group; the number of groups per depth
// clear follows from the context's depth bits (at least 16, or the
// renderer refuses the context and the page has no chart).
//
// Per frame nothing here creates an object, array, closure or string: the
// uniforms are packed into Float32Arrays made once. That is by
// construction, not measured (node:test has no allocation counter, and
// V8 may still box a double).

import {
    BATCH_QUADS, BATCH_LINES, BATCH_RADAR, BATCH_INDEXED_TRIANGLES, UNIT_ATLAS, UNIT_GLYPHS, UNIT_MAP_NAMES, UNIT_TILES, UNIT_TEXTURES,
    RADAR_MAX_PARTS, programFor,
} from './glPrograms.js';
import { RUN_ATLAS, RUN_MISSING } from './glBuffers.js';
import {
    worldToClip, snapToDevicePixels, CAM_LENGTH, CAM_SCALE, CAM_SIN, CAM_COS,
} from './glCamera.js';

export const MIN_DEPTH_BITS = 16;
/** The first SceneSlot (Engine/SceneBuffers.cs) whose lines take the casing:
 * Regions; all from there lie over the chart. */
export const FIRST_CASED_SLOT = 7;
export const CASING_WIDTH_PX = 1;
const MAX_GROUPS_PER_CLEAR = 1024;

/** Groups per depth clear for a depth buffer of `bits`: 256 levels each. */
export function groupsPerClear(bits) {
    return Math.max(16, Math.min(MAX_GROUPS_PER_CLEAR, 2 ** (bits - 8)));
}

/** The top of the n-th group's depth slice (n from 0). */
export function groupDepthHi(n, perClear) {
    return 1 - n / perClear;
}

/**
 * `depthBits` sizes the slices; `pool` holds the tile pages
 * (glTilePool.js); `matrices` are the slot colour chains
 * (glColorMatrix.js); `textures` the created textures (glTextures.js),
 * which a radar batch names by id;
 * `background` the clear colour (r, g, b in 0..1), read at every draw.
 */
export function createDrawer(gl, depthBits, pool, matrices, textures, background, casing = new Float32Array(4)) {
    const perClear = groupsPerClear(depthBits);
    const slice = 1 / perClear;
    const matrix = new Float32Array(16);
    const snapped = new Float64Array(CAM_LENGTH);
    const frameUniform = new Float32Array(4);
    const camUniform = new Float32Array(4);
    const batchUniform = new Float32Array(4);
    let current = null;
    let frameId = 0;

    // A radar batch's textures, looked up once: the table, the origins, then its parts.
    const radarTextures = new Array(2 + RADAR_MAX_PARTS).fill(null);

    // Whether every texture of a radar batch is held; then binds them, the
    // table on UNIT_TEXTURES and the others after it, and leaves UNIT_TILES
    // active.
    function bindRadar(radar) {
        const ids = radar.textures;
        let held = 0;
        for (; held < radarTextures.length && (held < 2 || ids[held] !== 0); held++) {
            const entry = textures.get(ids[held]);
            if (entry === undefined) return false;
            radarTextures[held] = entry.texture;
        }
        for (let k = 0; k < held; k++) {
            gl.activeTexture(gl.TEXTURE0 + UNIT_TEXTURES + k);
            gl.bindTexture(gl.TEXTURE_2D, radarTextures[k]);
        }
        gl.activeTexture(gl.TEXTURE0 + UNIT_TILES);
        return true;
    }

    function use(program) {
        if (current === program) return;
        current = program;
        gl.useProgram(program.program);
        // Per-frame uniforms, once per program and frame.
        if (program.frame === frameId) return;
        program.frame = frameId;
        const u = program.uniforms;
        if (u.u_frame !== null) gl.uniform4fv(u.u_frame, frameUniform);
        if (u.u_cam !== null) gl.uniform4fv(u.u_cam, camUniform);
    }

    // What every batch sets: its program, matrix, depth slice (top `hi`),
    // colour chain and vertex array.
    function prepare(programs, batch, hi) {
        const program = programFor(programs, batch.kind);
        use(program);
        const u = program.uniforms;
        worldToClip(snapped, batch.ox, batch.oy, matrix);
        gl.uniformMatrix4fv(u.u_matrix, false, matrix);
        // Full coverage sits at hi - 0.99 slice, so the next group
        // (below hi - 1 slice) always passes over it.
        batchUniform[0] = (hi - 0.99 * slice) * 2 - 1;
        batchUniform[1] = hi;
        batchUniform[2] = slice;
        // The slot's colour chain (glColorMatrix.js): on, the
        // program gets the slot's chain unless it has it already.
        const colored = matrices.isOn(batch.slot);
        batchUniform[3] = colored ? 1 : 0;
        if (colored) matrices.bind(gl, program, batch.slot);
        gl.uniform4fv(u.u_batch, batchUniform);
        gl.bindVertexArray(batch.vao);
        return u;
    }

    function casingWidth(batch) {
        return casing[3] > 0 && batch.kind === BATCH_LINES && batch.slot >= FIRST_CASED_SLOT ? CASING_WIDTH_PX : 0;
    }

    // The rims of one coverage group, the draw order's [from, to).
    function drawCasing(store, programs, from, to, hi) {
        const order = store.order;
        for (let i = from; i < to; i++) {
            const batch = store.get(order[i]);
            if (!batch || batch.count === 0) continue;
            const rim = casingWidth(batch);
            if (rim === 0) continue;
            const u = prepare(programs, batch, hi);
            gl.uniform2f(u.u_rim, rim, 1);
            gl.uniform4fv(u.u_casing, casing);
            gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, batch.count);
        }
    }

    /**
     * Draws the store's batches with the camera export `exported` (drawn
     * snapped to device pixels, glCamera.js), the sprite atlas texture and
     * those of the labels and of the map's names.
     */
    function draw(store, programs, exported, atlas, glyphs = null, names = null) {
        frameId++;
        current = null;
        const width = gl.drawingBufferWidth;
        const height = gl.drawingBufferHeight;
        const dpr = width / exported[5];
        snapToDevicePixels(exported, dpr, snapped);
        frameUniform[0] = width;
        frameUniform[1] = height;
        frameUniform[2] = dpr;
        camUniform[0] = snapped[CAM_SIN];
        camUniform[1] = snapped[CAM_COS];
        camUniform[2] = snapped[CAM_SCALE];
        gl.viewport(0, 0, width, height);
        gl.clearColor(background[0], background[1], background[2], 1);
        gl.clearDepth(1);
        gl.depthMask(true);
        gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
        gl.enable(gl.BLEND);
        gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
        gl.depthFunc(gl.LESS);
        gl.disable(gl.DEPTH_TEST);
        gl.activeTexture(gl.TEXTURE0 + UNIT_ATLAS);
        gl.bindTexture(gl.TEXTURE_2D, atlas);
        gl.activeTexture(gl.TEXTURE0 + UNIT_GLYPHS);
        gl.bindTexture(gl.TEXTURE_2D, glyphs);
        gl.activeTexture(gl.TEXTURE0 + UNIT_MAP_NAMES);
        gl.bindTexture(gl.TEXTURE_2D, names);
        gl.activeTexture(gl.TEXTURE0 + UNIT_TILES);
        let depthOn = false;
        let lastGroup = -2;
        let groups = 0;
        let hi = 1;
        // Where in the draw order the group that still lacks its rims began.
        let casingFrom = -1;
        const order = store.order;
        const n = store.orderLength;
        for (let i = 0; i < n; i++) {
            const batch = store.get(order[i]);
            if (!batch || batch.count === 0) continue;
            // Before the next group takes its slice or the depth test goes off.
            if (casingFrom >= 0 && batch.group !== lastGroup) {
                drawCasing(store, programs, casingFrom, i, hi);
                casingFrom = -1;
            }
            if (batch.group >= 0) {
                if (!depthOn) {
                    gl.enable(gl.DEPTH_TEST);
                    gl.depthMask(true);
                    depthOn = true;
                }
                if (batch.group !== lastGroup) {
                    if (groups === perClear) {
                        // The mask is on (just above): a clear with it off
                        // would leave the old slices in place.
                        gl.clear(gl.DEPTH_BUFFER_BIT);
                        groups = 0;
                    }
                    hi = groupDepthHi(groups++, perClear);
                    lastGroup = batch.group;
                }
            } else {
                lastGroup = -2;
                if (depthOn) {
                    gl.disable(gl.DEPTH_TEST);
                    gl.depthMask(false);
                    depthOn = false;
                }
            }
            const u = prepare(programs, batch, hi);
            if (batch.kind === BATCH_QUADS) {
                const runs = batch.runs;
                for (let r = 0; r < batch.runCount; r++) {
                    const page = runs[r * 3 + 2];
                    if (page === RUN_MISSING) continue;
                    if (page !== RUN_ATLAS) {
                        const texture = pool.page(page);
                        if (texture === null) continue;
                        gl.bindTexture(gl.TEXTURE_2D_ARRAY, texture);
                    }
                    store.pointAt(batch, runs[r * 3]);
                    gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, runs[r * 3 + 1]);
                }
            } else if (batch.kind === BATCH_LINES) {
                const rim = casingWidth(batch);
                gl.uniform2f(u.u_rim, rim, 0);
                if (rim > 0) {
                    gl.uniform4fv(u.u_casing, casing);
                    if (casingFrom < 0) casingFrom = i;
                }
                gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, batch.count);
            } else if (batch.kind === BATCH_RADAR) {
                if (!bindRadar(batch.radar)) continue;
                gl.uniform4fv(u.u_radar, batch.radar.params);
                gl.uniform1f(u.u_radarOpacity, batch.radar.opacity);
                gl.uniform1f(u.u_radarExtent, batch.radar.extent);
                gl.uniform1f(u.u_radarCentreY, batch.radar.centreY);
                gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, 1);
            } else if (batch.kind === BATCH_INDEXED_TRIANGLES) {
                gl.drawElements(gl.TRIANGLES, batch.count, gl.UNSIGNED_SHORT, 0);
            } else {
                gl.drawArrays(gl.TRIANGLES, 0, batch.count);
            }
        }
        if (casingFrom >= 0) drawCasing(store, programs, casingFrom, n, hi);
        gl.bindVertexArray(null);
        if (depthOn) gl.disable(gl.DEPTH_TEST);
        return groups;
    }

    return { draw };
}
