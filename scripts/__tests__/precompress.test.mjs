// Tests for precompress.mjs: the .br / .gz siblings of the Release publish
// that the plugin shim (npm/index.js) serves. Run via:
//   node --test scripts/__tests__/precompress.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { brotliDecompressSync, gunzipSync } from 'node:zlib';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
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

test('compresses every kind of text the publish holds, and no image or font', (t) => {
    const dir = tempDir(t);
    const text = ['a.css', 'a.html', 'a.js', 'a.js.map', 'a.json', 'a.mjs', 'a.svg', 'B.JS'];
    for (const name of [...text, 'icon.png', 'font.woff2']) writeFileSync(join(dir, name), 'aaaaaaaa'.repeat(100));
    precompressDir(dir);
    assert.deepEqual(readdirSync(dir).filter((name) => name.endsWith('.br')).sort(), text.map((name) => `${name}.br`).sort());
});

test('a file that does not shrink has no sibling, nor keeps an earlier one', (t) => {
    const dir = tempDir(t);
    writeFileSync(join(dir, 'tiny.js'), 'x');
    writeFileSync(join(dir, 'tiny.js.br'), 'of a longer tiny.js');
    // Brotli makes 12 bytes of these 12.
    writeFileSync(join(dir, 'same.js'), 'abababababab');
    assert.equal(precompressDir(dir), 0);
    assert.deepEqual(readdirSync(dir).sort(), ['same.js', 'tiny.js']);
});

test('a missing directory fails the publish by its name', (t) => {
    assert.throws(() => precompressDir(join(tempDir(t), 'nope')), /nope/);
});

/** Runs the script as the publish target does. */
const cli = (...args) => spawnSync(process.execPath,
    [fileURLToPath(new URL('../precompress.mjs', import.meta.url)), ...args], { encoding: 'utf8' });

test('CLI: compresses every directory named and says how many siblings it wrote', (t) => {
    const dirs = [tempDir(t), tempDir(t)];
    for (const dir of dirs) writeFileSync(join(dir, 'app.js'), 'const a = 1;\n'.repeat(100));
    const { status, stdout, stderr } = cli(...dirs);
    assert.equal(status, 0, stderr);
    assert.equal(stdout, 'precompress: wrote 4 .br/.gz siblings\n');
});

test('CLI: without a directory it exits 2 with the usage', () => {
    const { status, stderr } = cli();
    assert.equal(status, 2);
    assert.match(stderr, /^usage: precompress\.mjs /);
});

test('a link among the files fails the publish by its name, not left out in silence', (t) => {
    const dir = tempDir(t);
    writeFileSync(join(dir, 'app.js'), 'x');
    symlinkSync('app.js', join(dir, 'linked.js'));
    assert.throws(() => precompressDir(dir), /linked\.js is neither a file nor a directory/);
});
