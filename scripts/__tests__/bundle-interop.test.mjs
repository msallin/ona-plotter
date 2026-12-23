// Tests for bundle-interop.mjs against the real source tree: every entry
// becomes one flat hashed bundle the service worker routes as immutable,
// each published entry re-exports its bundle by a path that resolves, a
// rebuild replaces the previous bundles, and bench.js stays a shared
// runtime import instead of a second copy with its own provider state.
// Run with: node --test scripts/__tests__/bundle-interop.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { bundleInterop, ENTRIES, HASHED_BUNDLE } from '../bundle-interop.mjs';

const SRC = fileURLToPath(new URL('../../OnaPlotter/wwwroot/js', import.meta.url));
// The service worker's route for hashed bundles (service-worker.js).
const JS_BUNDLE = /^js\/[\w-]+\.[A-Z0-9]{8}\.js$/;

function publishDir() {
    const dir = mkdtempSync(join(tmpdir(), 'bundle-interop-'));
    mkdirSync(join(dir, 'gl'));
    return dir;
}

test('each entry becomes a flat hashed bundle the service worker serves as immutable', async () => {
    const out = publishDir();
    try {
        const bundles = await bundleInterop(SRC, out);

        assert.deepEqual(Object.keys(bundles).sort(), [...ENTRIES].sort());
        for (const bundle of Object.values(bundles)) {
            assert.match(bundle, HASHED_BUNDLE);
            assert.match(`js/${bundle}`, JS_BUNDLE);
            assert.ok(readdirSync(out).includes(bundle));
        }
        assert.equal(readFileSync(join(out, 'leafletInterop.js'), 'utf8'), `export * from './${bundles['leafletInterop.js']}';\n`);
    } finally {
        rmSync(out, { recursive: true, force: true });
    }
});

test('the published GL entry has every export, and hands its fragment on to the bundle', async () => {
    const out = publishDir();
    try {
        const bundles = await bundleInterop(SRC, out);
        const bundle = join(out, bundles['gl/glInterop.js']);
        const names = Object.keys(await import(pathToFileURL(join(SRC, 'gl/glInterop.js')))).sort();
        const entry = pathToFileURL(join(out, 'gl/glInterop.js')).href;
        assert.deepEqual(Object.keys(await import(entry)).sort(), names);

        // Another bundle would only be seen by an import under a new URL.
        writeFileSync(bundle, names.map((n) => `export const ${n} = 'again';`).join('\n'));
        assert.equal((await import(`${entry}#1`)).draw, 'again');
    } finally {
        rmSync(out, { recursive: true, force: true });
    }
});

test('no bundle takes in bench.js: the GL renderer registers through benchProviders.js', async () => {
    const out = publishDir();
    try {
        const bundles = await bundleInterop(SRC, out);
        const gl = readFileSync(join(out, bundles['gl/glInterop.js']), 'utf8');

        assert.doesNotMatch(gl, /bench\.js/);
        // The registry is the globalThis one, not a copy of the runner's.
        assert.match(gl, /__onaBenchProviders/);
        assert.doesNotMatch(gl, /createFrameSampler|measureInputToPhoton/);
    } finally {
        rmSync(out, { recursive: true, force: true });
    }
});

test('the chart bundle leaves the bench scene to a file of its own, next to it', async () => {
    const out = publishDir();
    try {
        const bundles = await bundleInterop(SRC, out);
        const chart = readFileSync(join(out, bundles['leafletInterop.js']), 'utf8');

        assert.match(chart, /import\("\.\/leafletBench\.js"\)/);
        assert.doesNotMatch(chart, /onaBenchPane/);
    } finally {
        rmSync(out, { recursive: true, force: true });
    }
});

test('a rebuild removes the previous bundles of the entries and nothing else', async () => {
    const out = publishDir();
    try {
        writeFileSync(join(out, 'glInterop.AAAAAAAA.js'), 'old');
        writeFileSync(join(out, 'leafletInterop.BBBBBBBB.js'), 'old');
        writeFileSync(join(out, 'other.CCCCCCCC.js'), 'keep');

        await bundleInterop(SRC, out);

        const names = readdirSync(out);
        assert.ok(!names.includes('glInterop.AAAAAAAA.js'));
        assert.ok(!names.includes('leafletInterop.BBBBBBBB.js'));
        assert.ok(names.includes('other.CCCCCCCC.js'));
    } finally {
        rmSync(out, { recursive: true, force: true });
    }
});
