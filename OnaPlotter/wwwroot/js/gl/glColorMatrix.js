// The slot colour chains (IGlBridge.SetSlotColorMatrix): per scene slot
// one to MAX_STAGES 4 x 5 matrices, each clamped after it as every
// function of a CSS filter chain is: the night mode and chart filter of
// the tile and radar slots (WP-A3, Engine/Render/ColorChain.cs, which
// folds a function into a stage whenever that provably stays exact), applied to every
// batch of the slot whatever its program. This is the one path for it:
//   - every fragment shader includes COLOR_MATRIX_GLSL and ends with
//     `if (u_batch.w > 0.5) o_color = applySlotColor(o_color);`;
//   - the drawer sets u_batch.w per batch (1 when its slot has a chain)
//     and calls bind() before the draw, which uploads the slot's chain to
//     the program only when the program holds other values.
// A slot set to the identity is off: no uniform upload, no fragment work.
// A shorter chain is padded with identity stages (uploaded, so the stamps
// compare whole chains), and the shader stops after the slot's last stage
// that is not the identity (u_colorStages, a uniform branch): the night
// chain alone costs one stage per fragment.
//
// Stamps. Each slot's chain carries a stamp that names its values: a set
// with the values another slot holds takes that slot's stamp, other values
// a new one. A program remembers the stamp it was last given, so the four
// tile and radar slots with one night chain upload once, not at every
// slot change in the draw order.
//
// Layout (Engine/Render/ColorMatrixLayout.cs): 20 floats a stage, row by
// row as feColorMatrix's values; row i is [m_i0, m_i1, m_i2, m_i3,
// offset_i], on straight colour in 0..1. The shader takes each stage's
// 4 x 4 part as a column-major mat4 (u_colorMatrix[i]) and its offsets as
// a vec4 (u_colorOffset[i]), unpremultiplies, applies the stages in turn,
// clamping after each, and premultiplies again.
//
// The chains are the renderer's state, not the GPU's: they survive a
// context loss (the restored programs hold no stamp, so the first batch of
// each slot uploads again). Nothing here allocates per call: the per-slot
// uniform views are made once.

/** SceneSlot count (Engine/SceneBuffers.cs). */
export const SLOT_COUNT = 12;
/** ColorMatrixLayout.Length: the floats of one stage. */
export const MATRIX_LENGTH = 20;
/** ColorMatrixLayout.MaxStages. */
export const MAX_STAGES = 4;

const CHAIN_LENGTH = MAX_STAGES * MATRIX_LENGTH;
const IDENTITY = Object.freeze([1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0]);

/** The uniforms and the function every fragment shader includes. */
export const COLOR_MATRIX_GLSL = `
uniform highp mat4 u_colorMatrix[${MAX_STAGES}];
uniform highp vec4 u_colorOffset[${MAX_STAGES}];
uniform int u_colorStages;
// A slot's colour chain on a premultiplied colour, as a CSS filter chain on
// its pane: straight colour, each 4 x 5 stage clamped in turn, premultiplied.
vec4 applySlotColor(vec4 c) {
    highp vec4 s = c.a > 0.0 ? vec4(c.rgb / c.a, c.a) : vec4(0.0);
    for (int i = 0; i < ${MAX_STAGES}; i++) {
        if (i >= u_colorStages) break;
        s = clamp(u_colorMatrix[i] * s + u_colorOffset[i], 0.0, 1.0);
    }
    return vec4(s.rgb * s.a, s.a);
}
`;

export function createSlotMatrices() {
    // Per slot: the MAX_STAGES x 20 floats as set (padded), and the
    // MAX_STAGES mat4 (column-major) then MAX_STAGES offsets as uploaded.
    const values = new Float32Array(SLOT_COUNT * CHAIN_LENGTH);
    const packed = new Float32Array(SLOT_COUNT * CHAIN_LENGTH);
    const matrices = [];
    const offsets = [];
    for (let s = 0; s < SLOT_COUNT; s++) {
        const base = s * CHAIN_LENGTH;
        matrices.push(packed.subarray(base, base + 16 * MAX_STAGES));
        offsets.push(packed.subarray(base + 16 * MAX_STAGES, base + CHAIN_LENGTH));
    }
    const on = new Uint8Array(SLOT_COUNT);
    // Per slot: the stages up to the last that is not the identity.
    const counts = new Int32Array(SLOT_COUNT);
    // 0: the identity (never uploaded); a program's 0 means "holds nothing".
    const stamps = new Int32Array(SLOT_COUNT);
    const scratch = new Float32Array(CHAIN_LENGTH);
    let lastStamp = 0;

    function sameAs(slot) {
        const base = slot * CHAIN_LENGTH;
        for (let i = 0; i < CHAIN_LENGTH; i++) if (values[base + i] !== scratch[i]) return false;
        return true;
    }

    return {
        /** Sets `slot`'s chain from a MemoryView of 20, 40, ... floats. */
        set(slot, view) {
            if (!(Number.isInteger(slot) && slot >= 0 && slot < SLOT_COUNT)) throw new Error(`gl: no scene slot ${slot}`);
            const length = view.length;
            if (length < MATRIX_LENGTH || length > CHAIN_LENGTH || length % MATRIX_LENGTH !== 0) {
                throw new Error(`gl: a slot colour chain is 1 to ${MAX_STAGES} stages of ${MATRIX_LENGTH} floats, not ${length} floats`);
            }
            view.copyTo(scratch);
            for (let i = length; i < CHAIN_LENGTH; i++) scratch[i] = IDENTITY[i % MATRIX_LENGTH];
            let count = 0;
            for (let i = 0; i < CHAIN_LENGTH; i++) if (scratch[i] !== IDENTITY[i % MATRIX_LENGTH]) count = Math.floor(i / MATRIX_LENGTH) + 1;
            const identity = count === 0;
            let stamp = 0;
            if (!identity) {
                for (let s = 0; s < SLOT_COUNT && stamp === 0; s++) if (on[s] === 1 && sameAs(s)) stamp = stamps[s];
                if (stamp === 0) stamp = ++lastStamp;
            }
            values.set(scratch, slot * CHAIN_LENGTH);
            const m = matrices[slot];
            const o = offsets[slot];
            for (let stage = 0; stage < MAX_STAGES; stage++) {
                const src = stage * MATRIX_LENGTH;
                for (let row = 0; row < 4; row++) {
                    for (let col = 0; col < 4; col++) m[stage * 16 + col * 4 + row] = scratch[src + row * 5 + col];
                    o[stage * 4 + row] = scratch[src + row * 5 + 4];
                }
            }
            on[slot] = identity ? 0 : 1;
            counts[slot] = count;
            stamps[slot] = stamp;
        },

        /** Whether `slot` has a chain other than the identity. */
        isOn(slot) { return on[slot] === 1; },

        /** The stages the shader runs for `slot`. */
        stagesOf(slot) { return counts[slot]; },

        /** Uploads `slot`'s chain to the bound `program` unless it holds those values. */
        bind(gl, program, slot) {
            const stamp = stamps[slot];
            if (program.matrixStamp === stamp) return;
            const u = program.uniforms;
            if (u.u_colorMatrix !== null) gl.uniformMatrix4fv(u.u_colorMatrix, false, matrices[slot]);
            if (u.u_colorOffset !== null) gl.uniform4fv(u.u_colorOffset, offsets[slot]);
            if (u.u_colorStages !== null && u.u_colorStages !== undefined) gl.uniform1i(u.u_colorStages, counts[slot]);
            program.matrixStamp = stamp;
        },
    };
}
