// The slot colour chains (IGlBridge.SetSlotColorMatrix): per scene slot
// up to MAX_STAGES 4 x 5 matrices, each clamped after it as every function
// of a CSS filter chain is: the night mode and chart filter of the tile and
// radar slots (Engine/Render/ColorChain.cs, which folds a function into a
// stage whenever that provably stays exact), applied to every batch of the
// slot whatever its program. This is the one path for it:
//   - every fragment shader includes COLOR_MATRIX_GLSL and ends with
//     `if (u_batch.w > 0.5) o_color = applySlotColor(o_color);`;
//   - the drawer sets u_batch.w per batch (1 when its slot has a chain)
//     and calls bind() before the draw, which uploads the slot's chain to
//     the program only when the program holds another stamp.
// A slot with no stage is off: no uniform upload, no fragment work, and the
// shader stops after the slot's last stage (u_colorStages, a uniform
// branch).
//
// C# (Engine/Render/SlotColorChains.cs) lays out each slot's chain as the
// uniforms (MAX_STAGES column-major mat4, then MAX_STAGES vec4 offsets, on
// straight colour in 0..1; identity stages pad a shorter chain), counts its
// stages and stamps its values: equal values carry one stamp, so a program
// that holds it needs no upload, and the four tile and radar slots with one
// night chain upload once, not at every slot change in the draw order. This
// module only keeps and uploads what it is given. The shader unpremultiplies,
// applies the stages in turn, clamping after each, and premultiplies again.
//
// The chains are the renderer's state, not the GPU's: they survive a
// context loss (the restored programs hold no stamp, so the first batch of
// each slot uploads again). Nothing here allocates per call: the per-slot
// uniform views are made once.

/** SceneSlot count (Engine/SceneBuffers.cs). */
export const SLOT_COUNT = 15;
/** SlotColorChains.UniformLength: a mat4 and an offset per stage. */
export const UNIFORM_LENGTH = 80;
/** ColorMatrixLayout.MaxStages. */
export const MAX_STAGES = 4;

/** The uniforms and the function every fragment shader includes. */
export const COLOR_MATRIX_GLSL = `
uniform highp mat4 u_colorMatrix[${MAX_STAGES}];
uniform highp vec4 u_colorOffset[${MAX_STAGES}];
uniform int u_colorStages;
// A slot's colour chain on a premultiplied colour, computed as CSS does a
// filter chain: straight colour, each 4 x 5 stage clamped in turn,
// premultiplied.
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
    // Per slot: UNIFORM_LENGTH floats, the mat4s then the offsets.
    const uniforms = new Float32Array(SLOT_COUNT * UNIFORM_LENGTH);
    const matrices = [];
    const offsets = [];
    const slots = [];
    for (let s = 0; s < SLOT_COUNT; s++) {
        const base = s * UNIFORM_LENGTH;
        slots.push(uniforms.subarray(base, base + UNIFORM_LENGTH));
        matrices.push(uniforms.subarray(base, base + 16 * MAX_STAGES));
        offsets.push(uniforms.subarray(base + 16 * MAX_STAGES, base + UNIFORM_LENGTH));
    }
    // Per slot: the stages the shader runs, 0 for off, and the stamp of the
    // values (a program's 0 means "holds nothing").
    const counts = new Int32Array(SLOT_COUNT);
    const stamps = new Int32Array(SLOT_COUNT);

    return {
        /** Sets `slot`'s chain from a MemoryView of UNIFORM_LENGTH floats. */
        set(slot, view, stages, stamp) {
            view.copyTo(slots[slot]);
            counts[slot] = stages;
            stamps[slot] = stamp;
        },

        /** Whether `slot` has a chain that changes something. */
        isOn(slot) { return counts[slot] > 0; },

        /** Uploads `slot`'s chain to the bound `program` unless it holds those values. */
        bind(gl, program, slot) {
            const stamp = stamps[slot];
            if (program.matrixStamp === stamp) return;
            const u = program.uniforms;
            if (u.u_colorMatrix !== null) gl.uniformMatrix4fv(u.u_colorMatrix, false, matrices[slot]);
            if (u.u_colorOffset !== null) gl.uniform4fv(u.u_colorOffset, offsets[slot]);
            if (u.u_colorStages !== null) gl.uniform1i(u.u_colorStages, counts[slot]);
            program.matrixStamp = stamp;
        },
    };
}
