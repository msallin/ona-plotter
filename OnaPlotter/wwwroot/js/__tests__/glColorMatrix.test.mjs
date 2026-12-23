// Tests for gl/glColorMatrix.js and its one path through the drawer and
// the programs: the 4 x 5 matrix (feColorMatrix order) reaches the shader
// as a column-major mat4 and an offset that compute the same colour, a
// chain of stages clamps after each as a CSS filter chain does, a short
// chain is padded with identity stages, the identity is off, a bad slot
// or length throws, a program gets a matrix
// only when it holds other values (slots with one matrix share a stamp),
// every fragment shader applies it behind
// u_batch.w, a batch draws with its own slot's matrix and nothing else's,
// and the matrices outlive a context loss in the renderer.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glColorMatrix.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createFakeGl, memoryView, byteView } from './fakeWebGl2.mjs';
import { createSlotMatrices, SLOT_COUNT, MATRIX_LENGTH, MAX_STAGES, COLOR_MATRIX_GLSL } from '../gl/glColorMatrix.js';
import {
    createPrograms, BATCH_QUADS, BATCH_LINES, BATCH_TRIANGLES, QUAD_FLOATS, LINE_FLOATS, TRI_FLOATS,
} from '../gl/glPrograms.js';
import { createBatchStore } from '../gl/glBuffers.js';
import { createTilePool } from '../gl/glTilePool.js';
import { createDrawer } from '../gl/glDraw.js';
import { createTextureStore } from '../gl/glTextures.js';

const BASE_CHARTS = 0;
const RADAR_SWEEP = 3;
const TRACKS = 5;
const ICONS = 8;

const IDENTITY = [1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0];
// Not symmetric, every entry distinct: a transposed or shifted packing shows.
const SOME = Float32Array.from({ length: MATRIX_LENGTH }, (_, i) => (i + 1) / 32);
const CAM = Float64Array.of(0.5, 0.5, 256 * 2 ** 10, 0, 1, 1024, 768);

// The 4 x 5 matrix on a straight colour, as feColorMatrix defines it.
function feColorMatrix(m, c) {
    return [0, 1, 2, 3].map((row) => m[row * 5] * c[0] + m[row * 5 + 1] * c[1] + m[row * 5 + 2] * c[2] + m[row * 5 + 3] * c[3] + m[row * 5 + 4]);
}

// What the shader computes from the uniforms: mat4 (column-major) * c + offset.
function shader(mat4, offset, c) {
    return [0, 1, 2, 3].map((row) => mat4[row] * c[0] + mat4[4 + row] * c[1] + mat4[8 + row] * c[2] + mat4[12 + row] * c[3] + offset[row]);
}

function fakeProgram(gl) {
    const program = gl.createProgram();
    const shaderObject = gl.createShader(gl.FRAGMENT_SHADER);
    gl.shaderSource(shaderObject, COLOR_MATRIX_GLSL);
    gl.attachShader(program, shaderObject);
    gl.useProgram(program);
    return {
        program,
        uniforms: {
            u_colorMatrix: gl.getUniformLocation(program, 'u_colorMatrix'),
            u_colorOffset: gl.getUniformLocation(program, 'u_colorOffset'),
            u_colorStages: gl.getUniformLocation(program, 'u_colorStages'),
        },
        matrixStamp: 0,
    };
}

test('the uniforms compute exactly the 4 x 5 matrix, offsets included', () => {
    const gl = createFakeGl();
    const matrices = createSlotMatrices();
    const program = fakeProgram(gl);

    matrices.set(RADAR_SWEEP, memoryView(SOME));
    matrices.bind(gl, program, RADAR_SWEEP);

    const mat4 = program.program.uniforms.get('u_colorMatrix');
    const offset = program.program.uniforms.get('u_colorOffset');
    for (const c of [[0.2, 0.4, 0.6, 1], [1, 0, 0.5, 0.25], [0, 0, 0, 0]]) {
        const want = feColorMatrix(SOME, c);
        const got = shader(mat4, offset, c);
        want.forEach((w, i) => assert.ok(Math.abs(w - got[i]) < 1e-6, `${c}: ${got} vs ${want}`));
    }
});

test('the identity is off; any other matrix is on, per slot', () => {
    const matrices = createSlotMatrices();
    for (let s = 0; s < SLOT_COUNT; s++) assert.equal(matrices.isOn(s), false, 'every slot starts off');

    matrices.set(BASE_CHARTS, memoryView(SOME));
    assert.equal(matrices.isOn(BASE_CHARTS), true);
    assert.equal(matrices.isOn(TRACKS), false);
    matrices.set(BASE_CHARTS, memoryView(Float32Array.from(IDENTITY)));
    assert.equal(matrices.isOn(BASE_CHARTS), false);
});

test('a slot outside the scene or a matrix of another length throws', () => {
    const matrices = createSlotMatrices();
    assert.throws(() => matrices.set(SLOT_COUNT, memoryView(SOME)), /no scene slot 12/);
    assert.throws(() => matrices.set(-1, memoryView(SOME)), /no scene slot -1/);
    assert.throws(() => matrices.set(0, memoryView(new Float32Array(16))), /1 to 4 stages of 20 floats, not 16 floats/);
    assert.throws(() => matrices.set(0, memoryView(new Float32Array(30))), /not 30 floats/);
    assert.throws(() => matrices.set(0, memoryView(new Float32Array((MAX_STAGES + 1) * MATRIX_LENGTH))), /not 100 floats/);
    for (let s = 0; s < SLOT_COUNT; s++) assert.equal(matrices.isOn(s), false);
});

test('a program gets a slot\'s matrix only when it holds other values: slots with one matrix share it', () => {
    const gl = createFakeGl();
    const matrices = createSlotMatrices();
    const program = fakeProgram(gl);
    let uploads = 0;
    const upload = gl.uniformMatrix4fv;
    gl.uniformMatrix4fv = (...a) => { uploads++; upload(...a); };
    // A3's night matrix on the charts and the radar.
    matrices.set(BASE_CHARTS, memoryView(SOME));
    matrices.set(RADAR_SWEEP, memoryView(SOME));

    matrices.bind(gl, program, BASE_CHARTS);
    matrices.bind(gl, program, RADAR_SWEEP);
    matrices.bind(gl, program, BASE_CHARTS);
    assert.equal(uploads, 1, 'one set of values, one upload');

    const half = Float32Array.from(SOME, (v) => v / 2);
    matrices.set(RADAR_SWEEP, memoryView(half));
    matrices.bind(gl, program, RADAR_SWEEP);
    assert.equal(uploads, 2);
    assert.ok(Math.abs(program.program.uniforms.get('u_colorMatrix')[0] - half[0]) < 1e-9);
    matrices.bind(gl, program, BASE_CHARTS);
    assert.equal(uploads, 3, 'back to the charts\' values');
    assert.ok(Math.abs(program.program.uniforms.get('u_colorMatrix')[0] - SOME[0]) < 1e-9);

    // The charts take the radar's values: the radar's stamp, which the
    // program does not hold now, so one upload, of those values.
    matrices.set(BASE_CHARTS, memoryView(half));
    matrices.bind(gl, program, BASE_CHARTS);
    matrices.bind(gl, program, RADAR_SWEEP);
    assert.equal(uploads, 4);
    assert.ok(Math.abs(program.program.uniforms.get('u_colorMatrix')[0] - half[0]) < 1e-9);
    // Off, then on again: never the values of a stamp it held before.
    matrices.set(BASE_CHARTS, memoryView(Float32Array.from(IDENTITY)));
    matrices.set(BASE_CHARTS, memoryView(SOME));
    matrices.bind(gl, program, BASE_CHARTS);
    assert.equal(uploads, 5);
    assert.ok(Math.abs(program.program.uniforms.get('u_colorMatrix')[0] - SOME[0]) < 1e-9);
});

test('every fragment shader declares the matrix and applies it behind u_batch.w', () => {
    const gl = createFakeGl();
    const programs = createPrograms(gl);
    for (const p of [programs.quad, programs.line, programs.tri]) {
        const fs = gl.state.programs.get(p.program.id).shaders.find((s) => s.type === gl.FRAGMENT_SHADER).source;
        assert.ok(fs.includes(COLOR_MATRIX_GLSL), 'the shared GLSL');
        assert.match(fs, /if \(u_batch\.w > 0\.5\) o_color = applySlotColor\(o_color\);\n\}$/, 'the last statement');
        assert.notEqual(p.uniforms.u_colorMatrix, null);
        assert.notEqual(p.uniforms.u_colorOffset, null);
        assert.notEqual(p.uniforms.u_colorStages, null);
        assert.equal(p.matrixStamp, 0, 'holds no matrix');
    }
});

function drawRig() {
    const gl = createFakeGl();
    const programs = createPrograms(gl);
    const pool = createTilePool(gl, 16);
    pool.add(11, { width: 256, height: 256 });
    const store = createBatchStore(gl, programs, pool);
    const matrices = createSlotMatrices();
    const drawer = createDrawer(gl, 24, pool, matrices, createTextureStore(gl, 4096));
    const tile = new Float32Array(QUAD_FLOATS);
    new Int32Array(tile.buffer)[0] = 11;
    store.upload(1, BATCH_QUADS, BASE_CHARTS, 1, 0, 0, byteView(tile));
    store.upload(2, BATCH_LINES, TRACKS, 2, 0, 0, byteView(new Float32Array(LINE_FLOATS)));
    store.upload(3, BATCH_TRIANGLES, RADAR_SWEEP, 3, 0, 0, byteView(new Float32Array(3 * TRI_FLOATS)));
    const sprite = new Float32Array(QUAD_FLOATS);
    new Int32Array(sprite.buffer)[0] = -1;
    store.upload(4, BATCH_QUADS, ICONS, -1, 0, 0, byteView(sprite));
    store.setOrder(memoryView(Int32Array.of(1, 3, 2, 4)));
    return { gl, programs, store, matrices, draw: () => drawer.draw(store, programs, CAM, null) };
}

test('a batch draws with its own slot\'s matrix; batches of slots without one skip it', () => {
    const r = drawRig();
    const night = Float32Array.from(SOME);
    r.matrices.set(BASE_CHARTS, memoryView(night));
    r.matrices.set(RADAR_SWEEP, memoryView(Float32Array.from(SOME, (v) => -v)));

    r.draw();

    const [chart, radar, track, icon] = r.gl.draws;
    assert.equal(chart.uniforms.get('u_batch')[3], 1);
    assert.equal(radar.uniforms.get('u_batch')[3], 1);
    assert.equal(track.uniforms.get('u_batch')[3], 0, 'the track slot has none');
    assert.equal(icon.uniforms.get('u_batch')[3], 0, 'icons keep their C# palette');
    // m[0][1] of each slot, column-major at [4].
    assert.ok(Math.abs(chart.uniforms.get('u_colorMatrix')[4] - SOME[1]) < 1e-7);
    assert.ok(Math.abs(radar.uniforms.get('u_colorMatrix')[4] + SOME[1]) < 1e-7);
    assert.ok(Math.abs(radar.uniforms.get('u_colorOffset')[0] + SOME[4]) < 1e-7);
});

test('a steady frame uploads no matrix again, with one matrix on several slots of a program; a change reaches the next frame', () => {
    const r = drawRig();
    let uploads = 0;
    const upload = r.gl.uniformMatrix4fv;
    r.gl.uniformMatrix4fv = (loc, t, m) => { if (loc?.name === 'u_colorMatrix') uploads++; upload(loc, t, m); };
    // The quad program draws the charts and the icons, the tri program the radar.
    for (const slot of [BASE_CHARTS, RADAR_SWEEP, ICONS]) r.matrices.set(slot, memoryView(SOME));
    r.draw();
    assert.equal(uploads, 2, 'once per program');

    r.draw();
    assert.equal(uploads, 2, 'the programs still hold it');

    for (const slot of [BASE_CHARTS, RADAR_SWEEP, ICONS]) r.matrices.set(slot, memoryView(Float32Array.from(IDENTITY)));
    r.draw();
    assert.equal(uploads, 2, 'off: nothing to upload');
    assert.equal(r.gl.draws.at(-4).uniforms.get('u_batch')[3], 0);
});

// The shader's chain on a straight colour: each stage it runs, then the clamp.
function shaderChain(mat4s, offsets, c, stages = MAX_STAGES) {
    let s = c;
    for (let stage = 0; stage < stages; stage++) {
        s = shader(mat4s.subarray(stage * 16, stage * 16 + 16), offsets.subarray(stage * 4, stage * 4 + 4), s)
            .map((v) => Math.min(1, Math.max(0, v)));
    }
    return s;
}

test('a chain clamps after each stage, as a CSS filter chain; a short one is padded with identity stages', () => {
    const gl = createFakeGl();
    const matrices = createSlotMatrices();
    const program = fakeProgram(gl);
    // contrast(2) then brightness(0.5): CSS clamps white's 1.5 to 1 before
    // halving (0.5), where one folded matrix would give 0.75.
    const contrast2 = [2, 0, 0, 0, -0.5, 0, 2, 0, 0, -0.5, 0, 0, 2, 0, -0.5, 0, 0, 0, 1, 0];
    const half = [0.5, 0, 0, 0, 0, 0, 0.5, 0, 0, 0, 0, 0, 0.5, 0, 0, 0, 0, 0, 1, 0];
    matrices.set(BASE_CHARTS, memoryView(Float32Array.from([...contrast2, ...half])));
    matrices.bind(gl, program, BASE_CHARTS);

    const mat4s = Float64Array.from(program.program.uniforms.get('u_colorMatrix'));
    const offsets = Float64Array.from(program.program.uniforms.get('u_colorOffset'));
    assert.equal(mat4s.length, 16 * MAX_STAGES, 'every stage uploads, the padding too');
    assert.equal(offsets.length, 4 * MAX_STAGES);
    const stages = program.program.uniforms.get('u_colorStages');
    assert.equal(stages, 2, 'the shader runs the two stages set, not the padding');
    assert.equal(matrices.stagesOf(BASE_CHARTS), 2);
    const white = shaderChain(mat4s, offsets, [1, 1, 1, 1], stages);
    assert.deepEqual(white.map((v) => +v.toFixed(6)), [0.5, 0.5, 0.5, 1]);
    const mid = shaderChain(mat4s, offsets, [0.6, 0.5, 0.25, 1], stages);
    assert.deepEqual(mid.map((v) => +v.toFixed(6)), [0.35, 0.25, 0, 1]);
    // Stages 3 and 4 are the identity.
    for (let stage = 2; stage < MAX_STAGES; stage++) {
        assert.deepEqual(Array.from(mat4s.subarray(stage * 16, stage * 16 + 16)), [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
        assert.deepEqual(Array.from(offsets.subarray(stage * 4, stage * 4 + 4)), [0, 0, 0, 0]);
    }
});

test('a chain of identity stages is off; the longest chain is taken; stamps name the whole chain', () => {
    const matrices = createSlotMatrices();
    matrices.set(BASE_CHARTS, memoryView(Float32Array.from([...IDENTITY, ...IDENTITY])));
    assert.equal(matrices.isOn(BASE_CHARTS), false);

    const gl = createFakeGl();
    const program = fakeProgram(gl);
    let uploads = 0;
    const upload = gl.uniformMatrix4fv;
    gl.uniformMatrix4fv = (...a) => { uploads++; upload(...a); };
    // Two chains with the same first stage, apart only in their last.
    const firstSame = Float32Array.from([...SOME, ...IDENTITY, ...IDENTITY, ...SOME]);
    const lastOther = Float32Array.from([...SOME, ...IDENTITY, ...IDENTITY, ...SOME.map((v) => v / 2)]);
    matrices.set(BASE_CHARTS, memoryView(firstSame));
    matrices.set(RADAR_SWEEP, memoryView(lastOther));
    assert.equal(matrices.isOn(BASE_CHARTS), true);
    assert.equal(matrices.stagesOf(BASE_CHARTS), MAX_STAGES, 'an identity stage inside a chain still runs');
    matrices.bind(gl, program, BASE_CHARTS);
    matrices.bind(gl, program, RADAR_SWEEP);
    assert.equal(uploads, 2, 'chains that differ only in their last stage are other values');
    matrices.set(RADAR_SWEEP, memoryView(SOME));
    matrices.bind(gl, program, RADAR_SWEEP);
    assert.equal(uploads, 3);
    assert.equal(matrices.stagesOf(RADAR_SWEEP), 1, 'one stage set, one run');
    // One stage equals the same stage padded with an identity.
    matrices.set(TRACKS, memoryView(Float32Array.from([...SOME, ...IDENTITY])));
    matrices.bind(gl, program, TRACKS);
    assert.equal(uploads, 3, 'the radar\'s stamp, which the program holds');
});
