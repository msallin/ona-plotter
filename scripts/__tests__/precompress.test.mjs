// Tests for precompress.mjs: the .br / .gz siblings of the Release publish
// that the plugin shim (npm/index.js) serves. Run via:
//   node --test scripts/__tests__/precompress.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { brotliDecompressSync, gunzipSync } from 'node:zlib';
import { precompressDir } from '../precompress.mjs';

/** An empty temp dir, removed after the test. */
function tempDir(t) {
    const dir = mkdtempSync(join(tmpdir(), 'precompress-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    return dir;
}

test('writes br and gz siblings that decode to the original', (t) => {
    const dir = tempDir(t);
    mkdirSync(join(dir, 'sub'));
    const file = join(dir, 'sub', 'app.css');
    const css = 'body { color: red; }\n'.repeat(200);
    writeFileSync(file, css);
    assert.equal(precompressDir(dir), 2);
    assert.equal(brotliDecompressSync(readFileSync(file + '.br')).toString(), css);
    assert.equal(gunzipSync(readFileSync(file + '.gz')).toString(), css);
});

test('skips images and files that do not shrink', (t) => {
    const dir = tempDir(t);
    writeFileSync(join(dir, 'icon.png'), Buffer.alloc(4096, 7));
    writeFileSync(join(dir, 'tiny.js'), 'x');
    assert.equal(precompressDir(dir), 0);
    assert.deepEqual(readdirSync(dir).sort(), ['icon.png', 'tiny.js']);
});

test('ignores a missing directory', (t) => {
    assert.equal(precompressDir(join(tempDir(t), 'nope')), 0);
});
