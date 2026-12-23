// Tests for gl/glTextures.js with a fake WebGL2 context: created textures
// (immutable storage of the format asked, the filter, clamped, on their
// own unit so the atlases and tile pages keep theirs), the GPU's limit and
// the other refusals, row uploads (tightly packed, at their row, through
// one reused staging array, never premultiplied), replace, free, the
// context loss that forgets them and the destroy that deletes them.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glTextures.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createFakeGl, memoryView } from './fakeWebGl2.mjs';
import {
    createTextureStore, bytesPerTexel, FORMAT_RGBA8, FORMAT_R8, FILTER_NEAREST, FILTER_LINEAR,
} from '../gl/glTextures.js';
import { UNIT_ATLAS, UNIT_TILES, UNIT_GLYPHS, UNIT_TEXTURES } from '../gl/glPrograms.js';

function rig(maxSize = 4096) {
    const gl = createFakeGl({ maxTextureSize: maxSize });
    return { gl, store: createTextureStore(gl, maxSize) };
}

const named = (gl, name) => gl.calls.filter((c) => c[0] === name);

test('a texture is made with immutable storage of its format, its filter, clamped, on the created-texture unit', () => {
    const { gl, store } = rig();

    assert.equal(store.create(7, 256, 2048, FORMAT_R8, FILTER_NEAREST), true);
    assert.equal(store.create(8, 16, 1, FORMAT_RGBA8, FILTER_LINEAR), true);

    const [r8, rgba] = named(gl, 'texStorage2D');
    assert.deepEqual(r8.slice(2), [gl.R8, 256, 2048, UNIT_TEXTURES]);
    assert.deepEqual(rgba.slice(2), [gl.RGBA8, 16, 1, UNIT_TEXTURES]);
    const cells = store.get(7).texture;
    assert.equal(cells.params[gl.TEXTURE_MIN_FILTER], gl.NEAREST);
    assert.equal(cells.params[gl.TEXTURE_MAG_FILTER], gl.NEAREST);
    assert.equal(cells.params[gl.TEXTURE_WRAP_S], gl.CLAMP_TO_EDGE);
    assert.equal(cells.params[gl.TEXTURE_WRAP_T], gl.CLAMP_TO_EDGE);
    assert.equal(store.get(8).texture.params[gl.TEXTURE_MIN_FILTER], gl.LINEAR);
    assert.equal(store.bytes, 256 * 2048 + 16 * 4);
    assert.equal(store.size, 2);
    assert.equal(bytesPerTexel(FORMAT_RGBA8), 4);
    assert.equal(bytesPerTexel(FORMAT_R8), 1);
});

test('the sprite atlas, tile pages and label atlas keep their units: a texture binds on 3 only', () => {
    const { gl, store } = rig();
    const atlas = { id: 'atlas' };
    const page = { id: 'page' };
    const glyphs = { id: 'glyphs' };
    gl.state.units[UNIT_ATLAS].set(gl.TEXTURE_2D, atlas);
    gl.state.units[UNIT_TILES].set(gl.TEXTURE_2D_ARRAY, page);
    gl.state.units[UNIT_GLYPHS].set(gl.TEXTURE_2D, glyphs);

    store.create(1, 4, 4, FORMAT_RGBA8, FILTER_NEAREST);
    store.updateRows(1, 0, 4, memoryView(new Uint8Array(64)));

    assert.equal(gl.state.units[UNIT_ATLAS].get(gl.TEXTURE_2D), atlas);
    assert.equal(gl.state.units[UNIT_TILES].get(gl.TEXTURE_2D_ARRAY), page);
    assert.equal(gl.state.units[UNIT_GLYPHS].get(gl.TEXTURE_2D), glyphs);
    assert.equal(gl.state.units[UNIT_TEXTURES].get(gl.TEXTURE_2D), store.get(1).texture);
});

test('a side over MAX_TEXTURE_SIZE, an empty or fractional side, an unknown format or filter, or a lost context make nothing', () => {
    const { gl, store } = rig(4096);

    assert.equal(store.create(1, 4097, 16, FORMAT_R8, FILTER_NEAREST), false);
    assert.equal(store.create(1, 16, 8192, FORMAT_R8, FILTER_NEAREST), false);
    assert.equal(store.create(1, 0, 16, FORMAT_R8, FILTER_NEAREST), false);
    assert.equal(store.create(1, 1.5, 16, FORMAT_R8, FILTER_NEAREST), false);
    assert.equal(store.create(1, 16, 16, 9, FILTER_NEAREST), false);
    assert.equal(store.create(1, 16, 16, FORMAT_R8, 9), false);
    gl.state.lost = true;
    assert.equal(store.create(1, 16, 16, FORMAT_R8, FILTER_NEAREST), false);

    assert.equal(store.size, 0);
    assert.equal(named(gl, 'texStorage2D').length, 0);
    gl.state.lost = false;
    assert.equal(store.create(1, 4096, 4096, FORMAT_R8, FILTER_NEAREST), true, 'the limit itself fits');
});

test('storage the GPU has no memory for makes nothing and counts nothing; an earlier error does not count', () => {
    const { gl, store } = rig();
    gl.state.outOfMemory = true;
    assert.equal(store.create(1, 4096, 4096, FORMAT_RGBA8, FILTER_LINEAR), false);
    assert.equal(store.size, 0);
    assert.equal(store.bytes, 0);
    assert.equal(named(gl, 'deleteTexture').length, 1, 'the texture object goes');

    gl.state.outOfMemory = false;
    gl.state.error = gl.OUT_OF_MEMORY;
    assert.equal(store.create(1, 16, 16, FORMAT_RGBA8, FILTER_LINEAR), true);
});

test('a tile page added after a texture upload binds on the tile unit, not the one the upload left active', async () => {
    const { createTilePool } = await import('../gl/glTilePool.js');
    const { gl, store } = rig();
    const pool = createTilePool(gl, 4);
    store.create(1, 4, 4, FORMAT_R8, FILTER_NEAREST);
    store.updateRows(1, 0, 4, memoryView(new Uint8Array(16)));

    pool.add(9, { width: 256, height: 256 });

    assert.equal(gl.state.units[UNIT_TILES].get(gl.TEXTURE_2D_ARRAY), pool.page(1));
    assert.equal(gl.state.units[UNIT_TEXTURES].get(gl.TEXTURE_2D_ARRAY), undefined);
});

test('rows of another format than the storage\'s would fail on a GPU: R8 uploads RED, RGBA8 RGBA', () => {
    const { gl, store } = rig();
    store.create(1, 2, 2, FORMAT_R8, FILTER_NEAREST);
    store.create(2, 2, 2, FORMAT_RGBA8, FILTER_NEAREST);
    // The fake refuses a mismatch as GL_INVALID_OPERATION would.
    assert.doesNotThrow(() => store.updateRows(1, 0, 2, memoryView(new Uint8Array(4))));
    assert.doesNotThrow(() => store.updateRows(2, 0, 2, memoryView(new Uint8Array(16))));
    assert.equal(gl.state.alignment, 4);
});

test('rows upload at their row, tightly packed, as given, through one reused staging array', () => {
    const { gl, store } = rig();
    store.create(3, 3, 8, FORMAT_R8, FILTER_NEAREST);
    // Three-byte rows: a driver at the default alignment of 4 would read past them.
    const rows = Uint8Array.of(1, 2, 3, 4, 5, 6);

    store.updateRows(3, 5, 2, memoryView(rows));
    store.updateRows(3, 0, 1, memoryView(Uint8Array.of(9, 8, 7)));

    const [first, second] = named(gl, 'texSubImage2D');
    // [id, x, y, w, h, premultiply, unit, format, array, bytes, alignment]
    assert.deepEqual(first.slice(2, 9), [0, 5, 3, 2, false, UNIT_TEXTURES, gl.RED]);
    assert.deepEqual(Array.from(first[10]), [1, 2, 3, 4, 5, 6]);
    assert.equal(first[11], 1, 'rows tightly packed during the upload');
    assert.deepEqual(second.slice(2, 6), [0, 0, 3, 1]);
    assert.deepEqual(Array.from(second[10]), [9, 8, 7]);
    assert.equal(second[9], first[9], 'the staging array is reused');
    assert.equal(gl.state.alignment, 4, 'the default is back for the other uploads');
});

test('an RGBA texture takes four bytes a texel; a larger upload grows the staging array once', () => {
    const { gl, store } = rig();
    store.create(4, 2, 64, FORMAT_RGBA8, FILTER_LINEAR);

    store.updateRows(4, 0, 1, memoryView(new Uint8Array(8)));
    store.updateRows(4, 0, 64, memoryView(new Uint8Array(512).fill(5)));
    store.updateRows(4, 10, 2, memoryView(new Uint8Array(16)));

    const uploads = named(gl, 'texSubImage2D');
    assert.equal(uploads[1][8], gl.RGBA);
    assert.equal(uploads[1][10].length, 512);
    assert.notEqual(uploads[1][9], uploads[0][9], 'grown for 512 bytes');
    assert.equal(uploads[2][9], uploads[1][9], 'then kept');
});

test('the staging array goes with the last texture', () => {
    const { gl, store } = rig();
    store.create(3, 64, 64, FORMAT_R8, FILTER_NEAREST);
    store.updateRows(3, 0, 64, memoryView(new Uint8Array(64 * 64)));
    store.free(3);
    store.create(4, 1, 1, FORMAT_R8, FILTER_NEAREST);
    store.updateRows(4, 0, 1, memoryView(Uint8Array.of(1)));

    const uploads = named(gl, 'texSubImage2D');
    assert.ok(uploads[1][9].length < uploads[0][9].length);
});

test('rows outside the texture or a view of another length throw; an unknown texture or no rows is a no-op', () => {
    const { gl, store } = rig();
    store.create(5, 2, 4, FORMAT_R8, FILTER_NEAREST);

    assert.throws(() => store.updateRows(5, 3, 2, memoryView(new Uint8Array(4))), /outside texture 5/);
    assert.throws(() => store.updateRows(5, -1, 1, memoryView(new Uint8Array(2))), /outside texture 5/);
    assert.throws(() => store.updateRows(5, 0, 1, memoryView(new Uint8Array(3))), /are 2 bytes, not 3/);
    store.updateRows(99, 0, 1, memoryView(new Uint8Array(2)));
    store.updateRows(5, 0, 0, memoryView(new Uint8Array(0)));

    assert.equal(named(gl, 'texSubImage2D').length, 0);
});

test('making an id it holds replaces the texture; free deletes it, and an unknown id is a no-op', () => {
    const { gl, store } = rig();
    store.create(6, 4, 4, FORMAT_R8, FILTER_NEAREST);
    const old = store.get(6).texture;

    store.create(6, 8, 8, FORMAT_RGBA8, FILTER_NEAREST);
    assert.deepEqual(named(gl, 'deleteTexture').map((c) => c[1]), [old.id]);
    assert.equal(store.bytes, 8 * 8 * 4);

    store.free(6);
    store.free(6);
    store.free(42);
    assert.equal(named(gl, 'deleteTexture').length, 2);
    assert.equal(store.size, 0);
    assert.equal(store.bytes, 0);
});

test('a lost context forgets every texture without deleting; destroy deletes what is held', () => {
    const { gl, store } = rig();
    store.create(1, 4, 4, FORMAT_R8, FILTER_NEAREST);
    store.create(2, 4, 4, FORMAT_R8, FILTER_NEAREST);

    store.forgetAll();
    assert.equal(store.size, 0);
    assert.equal(store.bytes, 0);
    assert.equal(named(gl, 'deleteTexture').length, 0, 'a lost context\'s objects are gone already');
    // The owner's re-upload for a texture it has not made again is a no-op.
    store.updateRows(1, 0, 1, memoryView(new Uint8Array(4)));
    assert.equal(named(gl, 'texSubImage2D').length, 0);

    store.create(1, 4, 4, FORMAT_R8, FILTER_NEAREST);
    store.create(3, 4, 4, FORMAT_RGBA8, FILTER_NEAREST);
    store.destroy();
    assert.equal(named(gl, 'deleteTexture').length, 2);
    assert.equal(store.size, 0);
});
