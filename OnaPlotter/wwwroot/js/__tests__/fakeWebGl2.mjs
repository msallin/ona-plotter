// A recording stand-in for a WebGL2RenderingContext, enough for the chart's
// renderer (js/gl/) under node:test. Every call that matters is logged as
// [name, ...args] in `calls`; objects it creates are plain tagged objects.
//
// It holds the renderer to the rules a real context enforces, so a bug
// that only a GPU would show fails here:
//   - uniforms belong to their program: setting one through a location of
//     another program than the bound one throws (GL_INVALID_OPERATION),
//     and each program keeps its own values;
//   - getUniformLocation / getAttribLocation answer null / -1 for a name
//     the program's shaders do not declare (a driver numbers the attributes
//     in the order they are declared), and an attribute call for -1 throws;
//   - only a compiled shader links, and a deleted program cannot be used;
//   - a draw that would read an enabled attribute past the end of its
//     buffer throws (the instanced over-read a driver may let through);
//   - a drawElements reads its indices from the buffer the bound VAO holds,
//     throws when there is none or it is too short, when an index names a
//     vertex past the attributes' buffer, and for the index 65535, where
//     WebGL2 ends a primitive;
//   - clear(DEPTH_BUFFER_BIT) with the depth mask off clears no depth;
//   - a texSubImage3D outside the bound array texture's storage throws, and
//     so does a texSubImage2D of raw rows outside the texture or past the
//     end of its data (rows padded to UNPACK_ALIGNMENT, as a driver reads
//     them) or in another format than its storage's; texStorage2D on a
//     texture that has storage throws, and with `state.outOfMemory` it
//     makes none and getError answers OUT_OF_MEMORY;
//   - the lose-context extension raises real webglcontextlost /
//     webglcontextrestored events, on a later task as browsers do, through
//     `gl.dispatch` (the test wires it to its canvas) when `flushEvents()`
//     runs; a lost context gives out no extensions.
// Draw calls record the state at the moment they are issued (`draws`), and
// what the vertex shader reads there: `read(name, vertex, instance)`.

let nextId = 1;

const CONSTANTS = {
    ARRAY_BUFFER: 0x8892, ELEMENT_ARRAY_BUFFER: 0x8893, UNSIGNED_SHORT: 0x1403, STATIC_DRAW: 0x88e4, DYNAMIC_DRAW: 0x88e8, FLOAT: 0x1406, UNSIGNED_BYTE: 0x1401,
    TRIANGLES: 0x0004, TRIANGLE_STRIP: 0x0005, VERTEX_SHADER: 0x8b31, FRAGMENT_SHADER: 0x8b30,
    COMPILE_STATUS: 0x8b81, LINK_STATUS: 0x8b82, COLOR_BUFFER_BIT: 0x4000, DEPTH_BUFFER_BIT: 0x0100,
    BLEND: 0x0be2, DEPTH_TEST: 0x0b71, ONE: 1, ONE_MINUS_SRC_ALPHA: 0x0303, LESS: 0x0201,
    TEXTURE_2D: 0x0de1, TEXTURE_2D_ARRAY: 0x8c1a, TEXTURE0: 0x84c0, TEXTURE_MIN_FILTER: 0x2801,
    TEXTURE_MAG_FILTER: 0x2800, TEXTURE_WRAP_S: 0x2802, TEXTURE_WRAP_T: 0x2803, LINEAR: 0x2601,
    CLAMP_TO_EDGE: 0x812f, RGBA: 0x1908, RGBA8: 0x8058, UNPACK_PREMULTIPLY_ALPHA_WEBGL: 0x9241,
    NEAREST: 0x2600, RED: 0x1903, R8: 0x8229, UNPACK_ALIGNMENT: 0x0cf5, NO_ERROR: 0, OUT_OF_MEMORY: 0x0505,
    DEPTH_BITS: 0x0d56, MAX_TEXTURE_SIZE: 0x0d33, MAX_ARRAY_TEXTURE_LAYERS: 0x88ff,
};

function declares(program, kind, name) {
    // An array uniform answers to its bare name, as WebGL's location of
    // element 0.
    const pattern = new RegExp(`\\b${kind}\\s+(?:highp\\s+|mediump\\s+|lowp\\s+)?\\w+\\s+${name}\\s*(?:\\[\\d+\\])?\\s*;`);
    return program.shaders.some((s) => pattern.test(s.source));
}

export function createFakeGl({
    failCompile = false, width = 1024, height = 768, depthBits = 24, maxTextureSize = 16384, maxLayers = 256,
} = {}) {
    const calls = [];
    const draws = [];
    const queued = [];
    const state = {
        program: null, unit: 0, units: Array.from({ length: 16 }, () => new Map()), vao: null,
        vaos: new Map(), depthTest: false, depthMask: true, blend: false, premultiply: false, alignment: 4,
        error: 0, outOfMemory: false,
        blendFunc: null, viewport: null,
        buffers: new Map(), boundBuffer: null, indexBuffers: new Map(), lost: false, programs: new Map(), depthClears: 0,
    };
    const attributes = () => {
        const key = state.vao?.id ?? 0;
        if (!state.vaos.has(key)) state.vaos.set(key, new Map());
        return state.vaos.get(key);
    };
    const attribute = (loc) => {
        if (!(loc >= 0)) throw new Error(`gl: no attribute ${loc}`);
        const map = attributes();
        if (!map.has(loc)) map.set(loc, { enabled: false, divisor: 0, buffer: null, size: 0, stride: 0, offset: 0 });
        return map.get(loc);
    };
    const bufferAt = (target) => (target === CONSTANTS.ELEMENT_ARRAY_BUFFER
        ? state.indexBuffers.get(state.vao?.id ?? 0) : state.boundBuffer);
    const setUniform = (loc, value) => {
        if (loc === null) return;
        if (state.program?.id !== loc.program) {
            throw new Error(`gl: uniform ${loc.name} of program ${loc.program} set while program ${state.program?.id} is bound`);
        }
        state.program.uniforms.set(loc.name, value);
    };
    const bound = (target) => state.units[state.unit].get(target) ?? null;
    const extension = {
        loseContext: () => {
            calls.push(['loseContext']);
            if (state.lost) return;
            state.lost = true;
            queued.push('webglcontextlost');
        },
        restoreContext: () => {
            calls.push(['restoreContext']);
            if (!state.lost) return;
            queued.push('webglcontextrestored');
        },
    };
    const gl = {
        ...CONSTANTS,
        calls,
        draws,
        state,
        drawingBufferWidth: width,
        drawingBufferHeight: height,
        /** Set by the test: delivers a context event to the canvas. */
        dispatch: null,
        /** Delivers the context events the extension raised, as a later task would. */
        flushEvents() {
            while (queued.length > 0) {
                const type = queued.shift();
                if (type === 'webglcontextrestored') state.lost = false;
                gl.dispatch?.(type);
            }
        },
        isContextLost: () => state.lost,
        /** The first error since the last call, as GL keeps it; `state.outOfMemory` makes storage fail. */
        getError: () => {
            const e = state.error;
            state.error = CONSTANTS.NO_ERROR;
            return e;
        },
        getParameter: (p) => {
            switch (p) {
                case CONSTANTS.DEPTH_BITS: return depthBits;
                case CONSTANTS.MAX_TEXTURE_SIZE: return maxTextureSize;
                case CONSTANTS.MAX_ARRAY_TEXTURE_LAYERS: return maxLayers;
                default: throw new Error(`gl: fake has no parameter ${p}`);
            }
        },
        createShader: (type) => ({ kind: 'shader', type, id: nextId++, source: '' }),
        shaderSource: (s, src) => { s.source = src; },
        compileShader: (s) => { s.compiled = !failCompile; },
        getShaderParameter: (s) => s.compiled === true,
        getShaderInfoLog: () => 'syntax error',
        deleteShader: (s) => calls.push(['deleteShader', s.id]),
        createProgram: () => {
            const p = { kind: 'program', id: nextId++, attribs: new Map(), shaders: [], uniforms: new Map() };
            state.programs.set(p.id, p);
            return p;
        },
        attachShader: (p, s) => p.shaders.push(s),
        linkProgram: (p) => calls.push(['linkProgram', p.id]),
        getProgramParameter: (p) => p.shaders.every((s) => gl.getShaderParameter(s)),
        getProgramInfoLog: () => '',
        deleteProgram: (p) => { p.deleted = true; calls.push(['deleteProgram', p.id]); },
        getUniformLocation: (p, name) => (declares(p, 'uniform', name) ? { program: p.id, name } : null),
        getAttribLocation: (p, name) => {
            const vertex = p.shaders.find((s) => s.type === CONSTANTS.VERTEX_SHADER);
            const names = [...(vertex?.source ?? '').matchAll(/^in\s+\w+\s+(\w+)\s*;/gm)].map((m) => m[1]);
            names.forEach((n, k) => p.attribs.set(n, k));
            return p.attribs.get(name) ?? -1;
        },
        createBuffer: () => ({ kind: 'buffer', id: nextId++ }),
        deleteBuffer: (b) => { if (b) calls.push(['deleteBuffer', b.id]); },
        bindBuffer: (target, b) => {
            if (target === CONSTANTS.ELEMENT_ARRAY_BUFFER) state.indexBuffers.set(state.vao?.id ?? 0, b);
            else state.boundBuffer = b;
        },
        bufferData: (target, data, usage, srcOffset, length) => {
            const n = length ?? data.byteLength;
            const bytes = data instanceof Uint8Array ? data : new Uint8Array(data.buffer ?? data);
            const id = bufferAt(target)?.id;
            state.buffers.set(id, bytes.slice(srcOffset ?? 0, (srcOffset ?? 0) + n));
            calls.push(['bufferData', id, n, data]);
        },
        createVertexArray: () => ({ kind: 'vao', id: nextId++ }),
        deleteVertexArray: (v) => { if (v) calls.push(['deleteVertexArray', v.id]); },
        bindVertexArray: (v) => { state.vao = v; },
        enableVertexAttribArray: (loc) => { attribute(loc).enabled = true; },
        vertexAttribDivisor: (loc, d) => { attribute(loc).divisor = d; },
        vertexAttribPointer: (loc, size, type, norm, stride, offset) => {
            const a = attribute(loc);
            a.buffer = state.boundBuffer;
            a.size = size;
            a.bytes = type === CONSTANTS.UNSIGNED_BYTE ? size : size * 4;
            a.stride = stride || a.bytes;
            a.offset = offset;
            a.type = type;
            a.normalized = norm;
            calls.push(['vertexAttribPointer', loc, size, type, norm, stride, offset]);
        },
        useProgram: (p) => {
            if (p?.deleted) throw new Error(`gl: program ${p.id} is deleted`);
            state.program = p; calls.push(['useProgram', p?.id ?? null]);
        },
        // As GL keeps it: column-major, `t` for a row-major `m`.
        uniformMatrix4fv: (loc, t, m) => setUniform(loc, Float64Array.from(m, (v, k) => {
            const e = k % 16;
            return t ? m[k - e + (e % 4) * 4 + Math.floor(e / 4)] : v;
        })),
        uniform4fv: (loc, v) => setUniform(loc, Float64Array.from(v)),
        uniform1f: (loc, v) => setUniform(loc, v),
        uniform2f: (loc, a, b) => setUniform(loc, [a, b]),
        uniform1i: (loc, v) => setUniform(loc, v),
        viewport: (...a) => { state.viewport = a; },
        clearColor: (...rgba) => calls.push(['clearColor', ...rgba]),
        depthMask: (v) => { state.depthMask = v; },
        clear: (bits) => {
            const depth = (bits & CONSTANTS.DEPTH_BUFFER_BIT) !== 0 && state.depthMask;
            if (depth) state.depthClears++;
            calls.push(['clear', bits, depth]);
        },
        enable: (cap) => { if (cap === CONSTANTS.DEPTH_TEST) state.depthTest = true; if (cap === CONSTANTS.BLEND) state.blend = true; },
        disable: (cap) => { if (cap === CONSTANTS.DEPTH_TEST) state.depthTest = false; },
        blendFunc: (...a) => { state.blendFunc = a; },
        activeTexture: (unit) => { state.unit = unit - CONSTANTS.TEXTURE0; },
        createTexture: () => ({ kind: 'texture', id: nextId++ }),
        deleteTexture: (t) => { if (t) calls.push(['deleteTexture', t.id]); },
        bindTexture: (target, t) => { state.units[state.unit].set(target, t); calls.push(['bindTexture', target, t?.id ?? null]); },
        texParameteri: (target, p, v) => {
            const t = bound(target);
            if (t) (t.params ??= {})[p] = v;
        },
        pixelStorei: (p, v) => {
            if (p === CONSTANTS.UNPACK_PREMULTIPLY_ALPHA_WEBGL) state.premultiply = v;
            if (p === CONSTANTS.UNPACK_ALIGNMENT) state.alignment = v;
            calls.push(['pixelStorei', p, v]);
        },
        texStorage2D: (target, levels, format, w, h) => {
            const t = bound(target);
            if (t.storage) throw new Error(`gl: texture ${t.id} already has immutable storage`);
            if (state.outOfMemory) {
                state.error = CONSTANTS.OUT_OF_MEMORY;
                return;
            }
            t.storage = { w, h, format };
            t.size = { w, h };
            calls.push(['texStorage2D', t.id, format, w, h, state.unit]);
        },
        texImage2D: (...a) => {
            // (target, level, internal, w, h, border, format, type, data) or
            // (target, level, internal, format, type, source).
            const t = bound(a[0]);
            if (t) t.size = a.length === 9 ? { w: a[3], h: a[4] } : { w: a[5].width, h: a[5].height };
            calls.push(['texImage2D', a[a.length - 1], state.premultiply, t?.id]);
        },
        texSubImage2D: (target, level, x, y, ...rest) => {
            const t = bound(target);
            if (rest.length === 6) {
                // (w, h, format, type, ArrayBufferView, srcOffset): rows of raw texels.
                const [w, h, format, , data, offset] = rest;
                const bpp = format === CONSTANTS.RED ? 1 : 4;
                const rowBytes = Math.ceil((w * bpp) / state.alignment) * state.alignment;
                const needed = offset + (h - 1) * rowBytes + w * bpp;
                if (!t?.size || x < 0 || y < 0 || x + w > t.size.w || y + h > t.size.h || data.byteLength < needed) {
                    throw new Error(`gl: texSubImage2D outside texture ${t?.id} or its data`);
                }
                // GL_INVALID_OPERATION: the format must match the storage's.
                const fits = t.storage?.format === undefined
                    || (format === CONSTANTS.RED) === (t.storage.format === CONSTANTS.R8);
                if (!fits) throw new Error(`gl: texSubImage2D format ${format} into storage ${t.storage.format}`);
                // The array itself (is it reused?) and what it held then.
                calls.push(['texSubImage2D', t.id, x, y, w, h, state.premultiply, state.unit, format, data,
                    data.slice(offset, needed), state.alignment]);
                return;
            }
            const source = rest[2];
            if (!t?.size || x < 0 || y < 0 || x + source.width > t.size.w || y + source.height > t.size.h) {
                throw new Error(`gl: texSubImage2D outside texture ${t?.id}`);
            }
            calls.push(['texSubImage2D', t.id, x, y, source.width, source.height, state.premultiply, state.unit]);
        },
        texStorage3D: (target, levels, format, w, h, layers) => {
            const t = bound(target);
            t.storage = { w, h, layers };
            calls.push(['texStorage3D', t.id, w, h, layers]);
        },
        texSubImage3D: (target, level, x, y, layer, w, h, depth, format, type, source) => {
            const t = bound(target);
            if (!t?.storage || layer < 0 || layer + depth > t.storage.layers || w > t.storage.w || h > t.storage.h) {
                throw new Error(`gl: texSubImage3D outside the storage of texture ${t?.id}`);
            }
            calls.push(['texSubImage3D', t.id, layer, source, state.premultiply]);
        },
        drawArraysInstanced: (mode, first, count, instances) => record('instanced', mode, first, count, instances),
        drawArrays: (mode, first, count) => record('arrays', mode, first, count, 1),
        drawElements: (mode, count, type, offset) => {
            const bytes = state.buffers.get(bufferAt(CONSTANTS.ELEMENT_ARRAY_BUFFER)?.id);
            if (!bytes || type !== CONSTANTS.UNSIGNED_SHORT || offset + count * 2 > bytes.byteLength) {
                throw new Error(`gl: drawElements of ${count} indices without them in the VAO's buffer`);
            }
            const indices = new Uint16Array(bytes.slice(offset, offset + count * 2).buffer);
            const last = indices.reduce((a, b) => Math.max(a, b), -1);
            if (last === 0xffff) throw new Error('gl: the index 65535 restarts the primitive');
            record('elements', mode, 0, last + 1, 1);
            Object.assign(draws.at(-1), { count, indices: Array.from(indices) });
        },
        // As in browsers, a lost context has no extensions to give out.
        getExtension: (name) => (name === 'WEBGL_lose_context' && !state.lost ? extension : null),
    };

    function checkReads(first, count, instances) {
        for (const [loc, a] of attributes()) {
            if (!a.enabled || a.buffer === null) continue;
            const bytes = state.buffers.get(a.buffer.id)?.byteLength ?? 0;
            const n = a.divisor > 0 ? Math.ceil(instances / a.divisor) : first + count;
            const end = a.offset + (n - 1) * a.stride + a.bytes;
            if (n > 0 && end > bytes) {
                throw new Error(`gl: attribute ${loc} reads ${end} bytes of a ${bytes}-byte buffer`);
            }
        }
    }

    function record(type, mode, first, count, instances) {
        checkReads(first, count, instances);
        const pointers = new Map();
        for (const [loc, a] of attributes()) pointers.set(loc, a.offset);
        const program = state.program;
        const sources = new Map([...attributes()].map(([loc, a]) => [loc, { ...a, bytes: state.buffers.get(a.buffer?.id) }]));
        const read = (name, vertex = 0, instance = 0) => {
            const a = sources.get(program.attribs.get(name));
            // What GL answers for an attribute no array feeds.
            if (!a?.enabled) return [0, 0, 0, 1];
            const at = a.offset + (a.divisor > 0 ? Math.floor(instance / a.divisor) : vertex) * a.stride;
            const view = new DataView(a.bytes.buffer, a.bytes.byteOffset, a.bytes.byteLength);
            return Array.from({ length: a.size }, (_, k) => (a.type === CONSTANTS.UNSIGNED_BYTE
                ? view.getUint8(at + k) / (a.normalized ? 255 : 1)
                : view.getFloat32(at + 4 * k, true)));
        };
        draws.push({
            type, mode, count, instances, read,
            blend: state.blend ? state.blendFunc : null,
            viewport: state.viewport,
            program: state.program?.id,
            atlas: state.units[0].get(CONSTANTS.TEXTURE_2D) ?? null,
            page: state.units[1].get(CONSTANTS.TEXTURE_2D_ARRAY) ?? null,
            // The TEXTURE_2D bound on each unit (the radar program reads 3..7).
            textures2d: state.units.map((u) => u.get(CONSTANTS.TEXTURE_2D) ?? null),
            activeUnit: state.unit,
            vao: state.vao?.id,
            depthTest: state.depthTest,
            depthMask: state.depthMask,
            uniforms: new Map(state.program?.uniforms ?? []),
            // The bound VAO's attribute offsets, by location.
            pointers,
        });
    }

    return gl;
}

/**
 * A MemoryView stand-in over a typed array (what [JSImport] spans arrive
 * as). As the .NET runtime's, copyTo and set take only a typed array of
 * the view's own element type: a Span<byte> copies into a Uint8Array, a
 * Span<int> into an Int32Array.
 */
export function memoryView(typed) {
    const check = (other) => {
        if (!other || other.constructor !== typed.constructor) {
            throw new Error(`memoryView: expected ${typed.constructor.name}, got ${other?.constructor?.name}`);
        }
    };
    return {
        get length() { return typed.length; },
        get byteLength() { return typed.byteLength; },
        copyTo(target) { check(target); target.set(typed); },
        set(source) { check(source); typed.set(source); },
        slice() { return typed.slice(); },
    };
}

/** A byte view over a typed array's bytes: what a Span<byte> of records is. */
export function byteView(typed) {
    return memoryView(new Uint8Array(typed.buffer, typed.byteOffset, typed.byteLength));
}
