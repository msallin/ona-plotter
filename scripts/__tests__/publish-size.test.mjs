// Tests for scripts/publish-size.mjs (bundle download size, brotli).
// Run with: node --test scripts/__tests__/publish-size.test.mjs

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, writeFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { areaOf, downloadSize, listFiles } from '../publish-size.mjs';

describe('downloadSize', () => {
    it('counts a file at its .br sibling when there is one, else at its own size', () => {
        const sizes = {
            '_framework/dotnet.native.wasm': 5000, '_framework/dotnet.native.wasm.br': 1200,
            '_framework/dotnet.native.wasm.gz': 1500,
            'js/hudLayout.js': 30, 'js/hudLayout.js.br': 8,
            'css/app.css': 150, 'css/app.css.br': 20,
            'icon-512.png': 40,
        };
        const { total, areas } = downloadSize(Object.keys(sizes), (p) => sizes[p]);
        assert.deepEqual(areas, { _framework: 1200, js: 8, css: 20, other: 40 });
        assert.equal(total, 1268);
    });

    it('an empty bundle is zero', () => {
        assert.deepEqual(downloadSize([], () => 1), { total: 0, areas: { _framework: 0, js: 0, css: 0, other: 0 } });
    });
});

describe('areaOf', () => {
    it('is the top folder for the framework, js and css, else other', () => {
        assert.equal(areaOf('_framework/a.wasm'), '_framework');
        assert.equal(areaOf('js/gl/glInterop.js'), 'js');
        assert.equal(areaOf('css/bootstrap/bootstrap.min.css'), 'css');
        assert.equal(areaOf('index.html'), 'other');
        assert.equal(areaOf('lib/leaflet/dist/leaflet.js'), 'other');
    });
});

describe('listFiles', () => {
    it('walks the bundle with / separators', () => {
        const dir = mkdtempSync(join(tmpdir(), 'publish-size-'));
        try {
            mkdirSync(join(dir, 'js', 'gl'), { recursive: true });
            writeFileSync(join(dir, 'index.html'), 'x');
            writeFileSync(join(dir, 'js', 'gl', 'glInterop.js'), 'x');
            assert.deepEqual(listFiles(dir), ['index.html', 'js/gl/glInterop.js']);
        } finally {
            rmSync(dir, { recursive: true, force: true });
        }
    });
});
