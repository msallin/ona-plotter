// The engine's four WebGL2 programs and their record layouts. The layouts
// are C#'s (Engine/Render/RecordLayouts.cs: QuadRecord, LineRecord,
// TriangleVertex, IndexedTriangles, RadarRecord); the offsets here must match them.
//
//   quad  textured quads, one 16-float record per instance: tiles (world
//         sized, a layer of a tile texture array) and sprites (icons and
//         labels from the atlas: anchored in the world, sized in CSS px,
//         turned by their rotation, unrotated ones snapped to device
//         pixels so text stays texel-exact);
//   line  a capsule per 9-float segment record: round caps (so round
//         joins), solid or dashed along the path, anti-aliased;
//   tri   flat triangles, 3 floats per vertex, as a plain list or with 16-bit
//         indices (IndexedTriangles);
//   radar one radar picture per batch (a 17-float record): a world square
//         sampled in polar form, each spoke about the place it was sent
//         from (its origins texture), the cell byte of (spoke, range cell)
//         read from its R8 cell textures (split into up to four parts on a
//         GPU whose MAX_TEXTURE_SIZE is under the spoke count) and coloured
//         through its 256 x 1 colour table, times the picture's opacity.
//         The bearing trim turns it by whole spokes. Its textures are
//         created textures (glTextures.js), bound at draw time: the table on
//         UNIT_TEXTURES, the origins and the parts on the units after it.
//
// The shaders work in device pixels of the real drawing buffer. Every
// program writes premultiplied colour (the context is premultipliedAlpha).
// Single coverage (glDraw.js) uses the depth buffer: u_batch places a
// batch's fragments in its group's depth slice, the line shader deeper
// the more a fragment covers.
//
// Uniforms, packed so a batch costs two calls:
//   u_matrix  per batch, the float64-built world-to-clip matrix;
//   u_batch   per batch, (clip z, depth slice top, slice height, colour
//             matrix on: 1 when the batch's slot has one, else 0);
//   u_frame   per frame, (drawing buffer w, h, device px per CSS px, 0);
//   u_cam     per frame, (sin bearing, cos bearing, CSS px per world unit, 0).
// For a tile record the renderer replaces the texture id (slot 0) with
// its layer in the page the run binds; a sprite's is -1 (the sprite
// atlas) and a label's -2 (the label atlas), both bound for the frame.
//
// Slot colour chain (glColorMatrix.js): every fragment shader includes
// COLOR_MATRIX_GLSL and ends with `if (u_batch.w > 0.5) o_color =
// applySlotColor(o_color);`, and a new program must do the same, so a
// slot's chain (night mode, the chart filter) reaches every batch in it.

import { COLOR_MATRIX_GLSL } from './glColorMatrix.js';

export const BATCH_QUADS = 0;
export const BATCH_LINES = 1;
export const BATCH_TRIANGLES = 2;
export const BATCH_RADAR = 3;
export const BATCH_INDEXED_TRIANGLES = 4;

export const QUAD_FLOATS = 16;
export const QUAD_TEXTURE = 0;
export const ATLAS_TEXTURE = -1;
export const GLYPH_TEXTURE = -2;
export const MAP_NAME_TEXTURE = -3;
export const LINE_FLOATS = 9;
export const TRI_FLOATS = 3;

// IndexedTriangles: two counts, the vertices, then the indices.
export const INDEXED_VERTEX_COUNT = 0;
export const INDEXED_INDEX_COUNT = 1;
export const INDEXED_HEADER_FLOATS = 2;

// RadarRecord: the square's corners, then the textures and the sampling.
export const RADAR_FLOATS = 17;
export const RADAR_LUT = 4;
export const RADAR_PART0 = 5;
export const RADAR_SPOKES = 9;
export const RADAR_CELLS = 10;
export const RADAR_ROWS_PER_PART = 11;
export const RADAR_TRIM = 12;
export const RADAR_OPACITY = 13;
export const RADAR_ORIGINS = 14;
export const RADAR_EXTENT = 15;
export const RADAR_CENTRE_Y = 16;
export const RADAR_MAX_PARTS = 4;

// Texture units: the sprite atlas stays bound on 0 and the label atlas on
// 2 for the frame; tile pages bind on 1, the unit left active while the
// batches draw. Created textures (glTextures.js) upload on 3; the
// radar program binds its colour table on 3, its spoke origins on 4 and
// its cell parts on 5..8, then sets UNIT_TILES active again. The atlas of
// the map's names stays bound on the unit after those.
export const UNIT_ATLAS = 0;
export const UNIT_TILES = 1;
export const UNIT_GLYPHS = 2;
export const UNIT_TEXTURES = 3;
export const UNIT_MAP_NAMES = 9;

const QUAD_VS = `#version 300 es
in vec2 a_corner;
in float a_layer;
in vec4 a_geo;
in vec4 a_px;
in vec2 a_rot;
in vec4 a_uv;
in vec4 a_color;
uniform mat4 u_matrix;
uniform vec4 u_frame;
uniform vec4 u_cam;
uniform vec4 u_batch;
out vec2 v_uv;
out vec4 v_color;
flat out float v_layer;
void main() {
    vec4 clip = u_matrix * vec4(a_geo.xy + a_corner * a_geo.zw, 0.0, 1.0);
    if (a_px.z != 0.0 || a_px.w != 0.0) {
        vec2 device = u_frame.xy;
        float dpr = u_frame.z;
        vec2 anchor = (clip.xy * 0.5 + 0.5) * device;
        // Clockwise on screen; north-up rotations turn with the map.
        float s = sin(a_rot.x), c = cos(a_rot.x);
        if (a_rot.y != 0.0) {
            float s2 = s * u_cam.y - c * u_cam.x;
            c = c * u_cam.y + s * u_cam.x;
            s = s2;
        }
        vec2 pos;
        if (s == 0.0 && c == 1.0) {
            // Unrotated: the top-left on a device pixel, then whole
            // device pixels (the atlas rect is whole device pixels).
            vec2 tl = floor(anchor + vec2(a_px.x, -a_px.y) * dpr + 0.5);
            pos = tl + vec2(a_corner.x * a_px.z, -a_corner.y * a_px.w) * dpr;
        } else {
            vec2 o = a_px.xy + a_corner * a_px.zw;
            vec2 r = vec2(o.x * c - o.y * s, o.x * s + o.y * c);
            pos = anchor + vec2(r.x, -r.y) * dpr;
        }
        clip.xy = pos / device * 2.0 - 1.0;
    }
    gl_Position = vec4(clip.xy, u_batch.x, 1.0);
    v_uv = mix(a_uv.xy, a_uv.zw, a_corner);
    v_color = vec4(a_color.rgb * a_color.a, a_color.a);
    v_layer = a_layer;
}`;

// highp: an atlas up to 4096 px wide needs more than mediump's 10 bits
// to address a texel.
const QUAD_FS = `#version 300 es
precision highp float;
precision highp sampler2DArray;
in vec2 v_uv;
in vec4 v_color;
flat in float v_layer;
uniform sampler2D u_atlas;
uniform sampler2D u_glyphs;
uniform sampler2D u_names;
uniform sampler2DArray u_tiles;
uniform vec4 u_batch;
out vec4 o_color;
${COLOR_MATRIX_GLSL}
void main() {
    vec4 texel = v_layer < -2.5 ? texture(u_names, v_uv)
        : v_layer < -1.5 ? texture(u_glyphs, v_uv)
        : v_layer < 0.0 ? texture(u_atlas, v_uv) : texture(u_tiles, vec3(v_uv, v_layer));
    o_color = texel * v_color;
    if (u_batch.w > 0.5) o_color = applySlotColor(o_color);
}`;

const LINE_VS = `#version 300 es
in vec2 a_corner;
in vec4 a_seg;
in float a_len;
in vec3 a_style;
in vec4 a_color;
uniform mat4 u_matrix;
uniform vec4 u_frame;
uniform vec4 u_cam;
uniform highp vec2 u_rim;
out float v_rim;
out vec2 v_local;
out float v_length;
out float v_radius;
out float v_start;
out vec2 v_dash;
out vec4 v_color;
void main() {
    vec2 device = u_frame.xy;
    float dpr = u_frame.z;
    vec2 p0 = ((u_matrix * vec4(a_seg.xy, 0.0, 1.0)).xy * 0.5 + 0.5) * device;
    vec2 p1 = ((u_matrix * vec4(a_seg.zw, 0.0, 1.0)).xy * 0.5 + 0.5) * device;
    vec2 d = p1 - p0;
    float len = length(d);
    vec2 dir = len > 1e-6 ? d / len : vec2(1.0, 0.0);
    vec2 n = vec2(-dir.y, dir.x);
    float radius = a_style.x * 0.5 * dpr;
    v_rim = u_rim.x * dpr;
    float reach = radius + v_rim + 1.0;
    float along = mix(-reach, len + reach, a_corner.x);
    float across = a_corner.y * reach;
    vec2 pos = p0 + dir * along + n * across;
    gl_Position = vec4(pos / device * 2.0 - 1.0, 0.0, 1.0);
    v_local = vec2(along, across);
    v_length = len;
    v_radius = radius;
    v_start = a_len * u_cam.z * dpr;
    v_dash = a_style.yz * dpr;
    v_color = vec4(a_color.rgb * a_color.a, a_color.a);
}`;

const LINE_FS = `#version 300 es
precision highp float;
in vec2 v_local;
in float v_length;
in float v_radius;
in float v_start;
in vec2 v_dash;
in vec4 v_color;
in float v_rim;
uniform vec4 u_batch;
uniform highp vec2 u_rim;
uniform vec4 u_casing;
out vec4 o_color;
${COLOR_MATRIX_GLSL}
// Distance along the line from x to the interval [a, b] clipped to the
// segment [0, length]; a large value when the clip is empty.
float toInterval(float x, float a, float b) {
    a = max(a, 0.0);
    b = min(b, v_length);
    if (a > b) return 1e9;
    return x < a ? a - x : (x > b ? x - b : 0.0);
}
void main() {
    float x = v_local.x;
    float along;
    if (v_dash.x > 0.0) {
        float period = v_dash.x + v_dash.y;
        float k = floor((v_start + x) / period);
        float a = k * period - v_start;
        along = min(toInterval(x, a, a + v_dash.x),
                    min(toInterval(x, a - period, a - period + v_dash.x),
                        toInterval(x, a + period, a + period + v_dash.x)));
    } else {
        along = toInterval(x, 0.0, v_length);
    }
    float dist = length(vec2(along, v_local.y));
    float coverage = clamp(v_radius - dist + 0.5, 0.0, 1.0);
    if (v_rim <= 0.0) {
        if (coverage <= 0.0) discard;
        gl_FragDepth = u_batch.y - u_batch.z * (0.01 + 0.98 * coverage);
        o_color = v_color * coverage;
    } else {
        // The casing is as see-through as its line.
        float alpha = u_casing.a * v_color.a;
        vec4 casing = vec4(u_casing.rgb * alpha, alpha);
        if (u_rim.y < 0.5) {
            // The line, its soft edge over the casing: in the deeper half of
            // the slice, so that no casing covers it.
            if (coverage <= 0.0) discard;
            gl_FragDepth = u_batch.y - u_batch.z * (0.5 + 0.49 * coverage);
            o_color = mix(casing, v_color, coverage);
        } else {
            float outer = clamp(v_radius + v_rim - dist + 0.5, 0.0, 1.0);
            if (coverage > 0.0 || outer <= 0.0) discard;
            gl_FragDepth = u_batch.y - u_batch.z * (0.01 + 0.48 * outer);
            o_color = casing * outer;
        }
    }
    if (u_batch.w > 0.5) o_color = applySlotColor(o_color);
}`;

const TRI_VS = `#version 300 es
in vec2 a_pos;
in vec4 a_color;
uniform mat4 u_matrix;
uniform vec4 u_batch;
out vec4 v_color;
void main() {
    vec4 clip = u_matrix * vec4(a_pos, 0.0, 1.0);
    gl_Position = vec4(clip.xy, u_batch.x, 1.0);
    v_color = vec4(a_color.rgb * a_color.a, a_color.a);
}`;

const TRI_FS = `#version 300 es
precision mediump float;
in vec4 v_color;
uniform highp vec4 u_batch;
out vec4 o_color;
${COLOR_MATRIX_GLSL}
void main() {
    o_color = v_color;
    if (u_batch.w > 0.5) o_color = applySlotColor(o_color);
}`;

const RADAR_VS = `#version 300 es
in vec2 a_corner;
in vec4 a_rect;
uniform mat4 u_matrix;
uniform vec4 u_batch;
out vec2 v_uv;
void main() {
    vec4 clip = u_matrix * vec4(mix(a_rect.xy, a_rect.zw, a_corner), 0.0, 1.0);
    gl_Position = vec4(clip.xy, u_batch.x, 1.0);
    v_uv = a_corner;
}`;

// v_uv is (0, 0) at the north-west corner, (1, 1) at the south-east; p is the
// position from the antenna in cells (y down) over the ground, without the
// stretch of Mercator. Spoke i covers i - 0.5 .. i + 0.5
// spokes clockwise from north; cell c covers distances c .. c + 1.
// RadarRecord's remarks are the reference for this sampling, and
// RadarPolarSampler (tests) its CPU twin.
const RADAR_FS = `#version 300 es
precision highp float;
precision highp int;
in vec2 v_uv;
uniform sampler2D u_lut;
uniform highp sampler2D u_origins;
uniform sampler2D u_part0;
uniform sampler2D u_part1;
uniform sampler2D u_part2;
uniform sampler2D u_part3;
uniform vec4 u_radar;
uniform float u_radarOpacity;
uniform float u_radarExtent;
uniform float u_radarCentreY;
uniform vec4 u_batch;
out vec4 o_color;
${COLOR_MATRIX_GLSL}
// The picture row whose spoke covers q, cells from where the spoke was sent.
// Index and wrap in integers: spoke in -n/2 .. n/2 and the trim in
// -n/2 .. n/2, so adding 2n keeps the % operands positive (GLSL leaves % of
// a negative undefined). atan(0, 0) is undefined too: there it is spoke 0.
int rowAt(vec2 q) {
    float n = u_radar.x;
    int spokes = int(n);
    float turns = q.x == 0.0 && q.y == 0.0 ? 0.0 : atan(q.x, -q.y) / 6.283185307179586;
    int spoke = int(floor(turns * n + 0.5));
    return (spoke - int(round(u_radar.w)) + 2 * spokes) % spokes;
}
// Where the row's spoke was sent from, cells from the boat (RadarSpokeOrigins).
vec2 originOf(int row) {
    vec4 t = floor(texelFetch(u_origins, ivec2(row & 63, row >> 6), 0) * 255.0 + 0.5);
    return (t.xz + t.yw * 256.0 - 32768.0) / 16.0;
}
void main() {
    float cells = u_radar.y;
    vec2 v = v_uv * (2.0 * u_radarExtent) - u_radarExtent - vec2(0.0, u_radarCentreY);
    vec2 p = v + u_radarCentreY / (cells * cells) * vec2(2.0 * v.x * v.y, v.y * v.y - v.x * v.x);
    // The row over p, seen from that row's own origin. The first guess is the
    // boat; each round looks from the last row's origin, until it stays. Two
    // rows sent from within a cell of each other may take turns for ever:
    // either will do. Further apart, at the seam between the newest spoke and
    // the oldest, hardly ever did a spoke see p: an echo there could be a
    // false one.
    int row = 0;
    vec2 origin = vec2(0.0);
    float moved = 0.0;
    for (int i = 0; i < 6; i++) {
        row = rowAt(p - origin);
        vec2 from = originOf(row);
        moved = length(from - origin);
        origin = from;
        if (moved == 0.0) break;
    }
    if (moved > 1.0) discard;
    float dist = length(p - origin);
    if (dist >= cells) discard;
    int rows = int(u_radar.z);
    int part = row / rows;
    ivec2 at = ivec2(min(int(dist), int(cells) - 1), row - part * rows);
    float level = part == 0 ? texelFetch(u_part0, at, 0).r
        : part == 1 ? texelFetch(u_part1, at, 0).r
        : part == 2 ? texelFetch(u_part2, at, 0).r : texelFetch(u_part3, at, 0).r;
    vec4 color = texelFetch(u_lut, ivec2(int(level * 255.0 + 0.5), 0), 0);
    if (color.a == 0.0) discard;
    o_color = color * u_radarOpacity;
    if (u_batch.w > 0.5) o_color = applySlotColor(o_color);
}`;

// Instance attributes per program: [name, components, type, normalized,
// first float of the record], named after the C# record's fields. A
// colour is four bytes packed into one float slot.
const FLOAT = 0x1406;
const UNSIGNED_BYTE = 0x1401;
const FLOAT_BYTES = Float32Array.BYTES_PER_ELEMENT;
const QUAD_ATTRIBS = [
    ['a_layer', 1, FLOAT, false, QUAD_TEXTURE],
    ['a_geo', 4, FLOAT, false, 1],      // X, Y, W, H
    ['a_px', 4, FLOAT, false, 5],       // OffsetX, OffsetY, OffsetW, OffsetH
    ['a_rot', 2, FLOAT, false, 9],      // Rotation, NorthUp
    ['a_uv', 4, FLOAT, false, 11],      // U0, V0, U1, V1
    ['a_color', 4, UNSIGNED_BYTE, true, 15],
];
const LINE_ATTRIBS = [
    ['a_seg', 4, FLOAT, false, 0],      // X0, Y0, X1, Y1
    ['a_len', 1, FLOAT, false, 4],      // Length
    ['a_style', 3, FLOAT, false, 5],    // Width, Dash, Gap
    ['a_color', 4, UNSIGNED_BYTE, true, 8],
];
const RADAR_ATTRIBS = [
    ['a_rect', 4, FLOAT, false, 0],     // the square's corners
];
const TRI_ATTRIBS = [
    ['a_pos', 2, FLOAT, false, 0],      // X, Y
    ['a_color', 4, UNSIGNED_BYTE, true, 2],
];

const UNIFORMS = [
    'u_matrix', 'u_frame', 'u_cam', 'u_batch', 'u_rim', 'u_casing', 'u_atlas', 'u_glyphs', 'u_names', 'u_tiles', 'u_texture', 'u_colorMatrix', 'u_colorOffset', 'u_colorStages',
    'u_radar', 'u_radarOpacity', 'u_radarExtent', 'u_radarCentreY', 'u_lut', 'u_origins', 'u_part0', 'u_part1', 'u_part2', 'u_part3',
];

function compile(gl, type, source) {
    const shader = gl.createShader(type);
    gl.shaderSource(shader, source);
    gl.compileShader(shader);
    return shader;
}

// Starts a program's build; nothing here waits for the driver.
function start(gl, vs, fs) {
    const program = gl.createProgram();
    const shaders = [compile(gl, gl.VERTEX_SHADER, vs), compile(gl, gl.FRAGMENT_SHADER, fs)];
    for (const shader of shaders) gl.attachShader(program, shader);
    gl.linkProgram(program);
    return { program, shaders };
}

function failure(gl, { program, shaders }) {
    const broken = shaders.find((s) => !gl.getShaderParameter(s, gl.COMPILE_STATUS));
    return broken
        ? `gl: shader did not compile: ${gl.getShaderInfoLog(broken)}`
        : `gl: program did not link: ${gl.getProgramInfoLog(program)}`;
}

/** The program's locations, and its record of `floats` floats as byte
 *  offsets and stride. */
function finish(gl, { program }, attribs, floats) {
    const uniforms = {};
    for (const name of UNIFORMS) uniforms[name] = gl.getUniformLocation(program, name);
    const instance = attribs.map(([name, size, type, normalized, field]) => ({
        location: gl.getAttribLocation(program, name), size, type, normalized, offset: field * FLOAT_BYTES,
    }));
    const stride = floats * FLOAT_BYTES;
    // The frame these per-frame uniforms were last set for (glDraw.js), and
    // the stamp of the colour chain it holds, 0 for none (glColorMatrix.js).
    return {
        program, uniforms, corner: gl.getAttribLocation(program, 'a_corner'), instance, stride, frame: -1,
        matrixStamp: 0,
    };
}

/**
 * Compiles the four programs and the two shared corner buffers, and
 * binds the quad program's samplers to their units. Every query of a
 * status or location waits for the driver, so all are compiled and linked
 * first, which lets it build them side by side. Throws when a shader fails
 * (never for a lost context, which restore redoes).
 */
export function createPrograms(gl) {
    const builds = [[QUAD_VS, QUAD_FS], [LINE_VS, LINE_FS], [TRI_VS, TRI_FS], [RADAR_VS, RADAR_FS]]
        .map(([vs, fs]) => start(gl, vs, fs));
    const failed = builds.find((b) => !gl.getProgramParameter(b.program, gl.LINK_STATUS));
    const error = failed && !gl.isContextLost() ? failure(gl, failed) : null;
    for (const { program, shaders } of builds) {
        for (const shader of shaders) gl.deleteShader(shader);
        if (error !== null) gl.deleteProgram(program);
    }
    if (error !== null) throw new Error(error);
    const quad = finish(gl, builds[0], QUAD_ATTRIBS, QUAD_FLOATS);
    const line = finish(gl, builds[1], LINE_ATTRIBS, LINE_FLOATS);
    const tri = finish(gl, builds[2], TRI_ATTRIBS, TRI_FLOATS);
    const radar = finish(gl, builds[3], RADAR_ATTRIBS, RADAR_FLOATS);
    gl.useProgram(quad.program);
    gl.uniform1i(quad.uniforms.u_atlas, UNIT_ATLAS);
    gl.uniform1i(quad.uniforms.u_glyphs, UNIT_GLYPHS);
    gl.uniform1i(quad.uniforms.u_names, UNIT_MAP_NAMES);
    gl.uniform1i(quad.uniforms.u_tiles, UNIT_TILES);
    gl.useProgram(radar.program);
    gl.uniform1i(radar.uniforms.u_lut, UNIT_TEXTURES);
    gl.uniform1i(radar.uniforms.u_origins, UNIT_TEXTURES + 1);
    for (let k = 0; k < RADAR_MAX_PARTS; k++) gl.uniform1i(radar.uniforms[`u_part${k}`], UNIT_TEXTURES + 2 + k);
    gl.useProgram(null);
    // Unit quad as a triangle strip; the line quad spans -1..1 across.
    const quadCorners = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, quadCorners);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([0, 0, 1, 0, 0, 1, 1, 1]), gl.STATIC_DRAW);
    const lineCorners = gl.createBuffer();
    gl.bindBuffer(gl.ARRAY_BUFFER, lineCorners);
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([0, -1, 0, 1, 1, -1, 1, 1]), gl.STATIC_DRAW);
    gl.bindBuffer(gl.ARRAY_BUFFER, null);
    return { quad, line, tri, radar, quadCorners, lineCorners };
}

/** The program for a batch kind. */
export function programFor(programs, kind) {
    switch (kind) {
        case BATCH_QUADS: return programs.quad;
        case BATCH_LINES: return programs.line;
        case BATCH_TRIANGLES:
        case BATCH_INDEXED_TRIANGLES: return programs.tri;
        case BATCH_RADAR: return programs.radar;
        default: throw new Error(`gl: unknown batch kind ${kind}`);
    }
}
