// Fills drawn through an index buffer (BatchKind.IndexedTriangles) in a real
// WebGL2 context: the pixels are those of the same triangles as a plain list,
// in one batch of as many vertices as 16-bit indices name or in two parts of
// one coverage group, and again after a lost and restored context. The
// renderer's own modules, on a server of this spec's own (no app, no Signal
// K), driven the way the engine drives them.

import { test, expect } from './fixtures.js';
import { readFile } from 'node:fs/promises';
import http from 'node:http';

const JS = new URL('../OnaPlotter/wwwroot/js/', import.meta.url);
const SIZE = 200;

let server;

test.use({ storageState: undefined });

test.beforeEach(async ({ page }) => {
    server = http.createServer(async (request, response) => {
        if (!request.url.startsWith('/js/')) {
            response.setHeader('content-type', 'text/html');
            response.end(`<!doctype html><title>fills</title><style>#map { width: ${SIZE}px; height: ${SIZE}px }
                .ona-gl-map, canvas { width: 100%; height: 100%; display: block; background: #fff }</style><div id="map"></div>`);
            return;
        }
        response.setHeader('content-type', 'text/javascript');
        response.end(await readFile(new URL(request.url.slice('/js/'.length), JS)));
    });
    await new Promise((listening) => { server.listen(0, listening); });
    await page.goto(`http://localhost:${server.address().port}/`);
});

test.afterEach(() => { server?.close(); });

/** Draws the fills in each way, before and after the context is lost, and returns [name, RGBA bytes] per picture. */
const pictures = (page, size) => page.evaluate(async (side) => {
    const { createGlRenderer } = await import('/js/gl/glRenderer.js');
    const { BATCH_TRIANGLES, BATCH_INDEXED_TRIANGLES, INDEXED_HEADER_FLOATS, TRI_FLOATS } = await import('/js/gl/glPrograms.js');

    // Two halves of red and green that overlap in the middle, seen through:
    // red is first, so the overlap is red, and tinted once. Each is a grid
    // of so many corners, in world units from the batch's origin.
    const word = (r, g, b, a) => (r | (g << 8) | (b << 16) | (a << 24)) | 0;
    const grid = (left, right, columns, rows, colour) => {
        const vertices = [];
        const indices = [];
        for (let y = 0; y < rows; y++) {
            for (let x = 0; x < columns; x++) {
                vertices.push([left + (right - left) * x / (columns - 1), 0.8 * y / (rows - 1) - 0.4, colour]);
                if (x === 0 || y === 0) continue;
                const at = y * columns + x;
                indices.push(at - columns - 1, at - columns, at, at - columns - 1, at, at - 1);
            }
        }
        return { vertices, indices };
    };
    const red = grid(-0.4, 0.1, 255, 128, word(220, 0, 0, 128));
    const green = grid(-0.1, 0.4, 255, 129, word(0, 160, 0, 128));
    const joined = {
        vertices: [...red.vertices, ...green.vertices],
        indices: [...red.indices, ...green.indices.map((i) => i + red.vertices.length)],
    };

    const write = (floats, at, vertices) => {
        const ints = new Int32Array(floats.buffer);
        vertices.forEach(([x, y, colour], k) => {
            floats[at + k * TRI_FLOATS] = x;
            floats[at + k * TRI_FLOATS + 1] = y;
            ints[at + k * TRI_FLOATS + 2] = colour;
        });
    };
    const view = (floats) => {
        const bytes = new Uint8Array(floats.buffer);
        return { byteLength: bytes.byteLength, copyTo: (target) => target.set(bytes) };
    };
    const plain = ({ vertices, indices }) => {
        const floats = new Float32Array(indices.length * TRI_FLOATS);
        write(floats, 0, indices.map((i) => vertices[i]));
        return { kind: BATCH_TRIANGLES, view: view(floats) };
    };
    const indexed = ({ vertices, indices }) => {
        const floats = new Float32Array(INDEXED_HEADER_FLOATS + vertices.length * TRI_FLOATS + Math.ceil(indices.length / 2));
        new Int32Array(floats.buffer).set([vertices.length, indices.length]);
        write(floats, INDEXED_HEADER_FLOATS, vertices);
        new Uint16Array(floats.buffer).set(indices, 2 * (INDEXED_HEADER_FLOATS + vertices.length * TRI_FLOATS));
        return { kind: BATCH_INDEXED_TRIANGLES, view: view(floats) };
    };
    const ways = [
        ['a plain list', [plain(joined)]],
        [`${joined.vertices.length} vertices, indexed`, [indexed(joined)]],
        ['in two parts', [indexed(red), indexed(green)]],
    ];

    let restored;
    const net = new Proxy({}, { get: (_, name) => (name === 'ContextRestored' ? () => restored() : () => {}) });
    const env = {
        document, window, ResizeObserver, MutationObserver,
        now: () => performance.now(), raf: (cb) => requestAnimationFrame(cb), cancelRaf: (id) => cancelAnimationFrame(id),
        setTimeout: (fn, ms, arg) => setTimeout(fn, ms, arg), clearTimeout: (id) => clearTimeout(id),
        createCanvas: (width, height) => Object.assign(document.createElement('canvas'), { width, height }),
        devicePixelRatio: () => 1, userAgent: navigator.userAgent, platform: navigator.platform,
    };
    const renderer = createGlRenderer(env, net);
    renderer.mount('map');
    renderer.setCamera(0.5, 0.5, side, 0, 1, side, side);

    const { gl } = renderer;
    const drawn = [];
    const draw = (when) => {
        for (const [name, parts] of ways) {
            parts.forEach((part, k) => renderer.uploadBatch(k + 1, part.kind, 0, 1, 0.5, 0.5, part.view));
            const handles = Int32Array.from(parts, (_, k) => k + 1);
            renderer.setDrawOrder({ length: handles.length, copyTo: (target) => target.set(handles) });
            renderer.draw();
            const pixels = new Uint8Array(side * side * 4);
            gl.readPixels(0, 0, side, side, gl.RGBA, gl.UNSIGNED_BYTE, pixels);
            if (gl.getError() !== gl.NO_ERROR) throw new Error(`${name}: a GL error`);
            drawn.push([`${name}, ${when}`, Array.from(pixels)]);
            parts.forEach((_, k) => renderer.removeBatch(k + 1));
        }
    };
    draw('at first');
    const back = new Promise((done) => { restored = done; });
    await new Promise((lost) => {
        renderer.canvas.addEventListener('webglcontextlost', () => setTimeout(lost, 0), { once: true });
        window.__onaMap.loseContext();
    });
    renderer.restoreContext();
    await back;
    draw('after a restore');
    renderer.unmount();
    return drawn;
}, size);

test('indexed fills draw the pixels of the plain list, in one batch or in parts, also after a lost context', async ({ page }) => {
    const [[, plain], ...others] = await pictures(page, SIZE);

    const at = (x) => plain.slice((SIZE / 2 * SIZE + x) * 4, (SIZE / 2 * SIZE + x) * 4 + 3);
    const near = (colour, expected) => colour.every((v, i) => Math.abs(v - expected[i]) <= 2);
    // Half of each colour over white; the background; the overlap is red's.
    expect(near(at(40), [237, 127, 127]), `${at(40)}`).toBe(true);
    expect(near(at(160), [127, 207, 127]), `${at(160)}`).toBe(true);
    expect(near(at(100), [237, 127, 127]), `${at(100)}`).toBe(true);
    expect(at(5)).toEqual([255, 255, 255]);

    expect(others.map(([name]) => name)).toEqual([
        '65535 vertices, indexed, at first', 'in two parts, at first',
        'a plain list, after a restore', '65535 vertices, indexed, after a restore', 'in two parts, after a restore',
    ]);
    for (const [name, pixels] of others) {
        expect(pixels.findIndex((v, i) => v !== plain[i]), `${name}: the first byte that differs`).toBe(-1);
    }
});
