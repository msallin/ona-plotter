// Tests for bundle-interop.mjs against the real source tree: the entry
// becomes one flat hashed bundle the service worker routes as immutable, the
// published entry re-exports its bundle by a path that resolves, a rebuild
// replaces the previous bundles, and no module with state of its own is in a
// bundle and loaded on its own too.
// Run with: node --test scripts/__tests__/bundle-interop.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, relative } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { build } from 'esbuild';
import { bundleInterop, ENTRIES, HASHED_BUNDLE } from '../bundle-interop.mjs';

const ROOT = fileURLToPath(new URL('../../', import.meta.url));
const SRC = join(ROOT, 'OnaPlotter', 'wwwroot', 'js');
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

test('a rebuild removes the previous bundles of the entries and nothing else', async () => {
    const out = publishDir();
    try {
        writeFileSync(join(out, 'glInterop.AAAAAAAA.js'), 'old');
        writeFileSync(join(out, 'other.CCCCCCCC.js'), 'keep');

        await bundleInterop(SRC, out);

        const names = readdirSync(out);
        assert.ok(!names.includes('glInterop.AAAAAAAA.js'));
        assert.ok(names.includes('other.CCCCCCCC.js'));
    } finally {
        rmSync(out, { recursive: true, force: true });
    }
});

// --- state in two copies --------------------------------------------------
// A module that a bundle and a separately loaded module both import runs as
// two copies in Release: one inlined in the bundle, one at its own js/ URL.
// State in it would drift apart, one side writing into one copy, the other
// reading the second. In a Debug build there is one copy, so no other test
// can see it.

/** Every .cs / .razor file under OnaPlotter, recursively, minus build output. */
function appSources(dir = join(ROOT, 'OnaPlotter')) {
    const out = [];
    for (const name of readdirSync(dir)) {
        if (name === 'bin' || name === 'obj' || name === 'wwwroot' || name === 'node_modules') continue;
        const path = join(dir, name);
        if (statSync(path).isDirectory()) out.push(...appSources(path));
        else if (name.endsWith('.cs') || name.endsWith('.razor')) out.push(path);
    }
    return out;
}

/**
 * The js/ modules C# imports, from their string literals.
 * Input:  ModulePath = "./js/hudLayout.js";   "import", "./js/platform/viewport.js"
 * Yields: "hudLayout.js", "platform/viewport.js"
 */
function moduleImportsInCSharp() {
    const found = new Set();
    for (const file of appSources()) {
        for (const m of readFileSync(file, 'utf8').matchAll(/"\.\/js\/([\w./-]+\.js)"/g)) found.add(m[1]);
    }
    return [...found].sort();
}

/** Source files (relative to js/) in the static import graph of `entries`. */
async function graphOf(entries) {
    const result = await build({
        entryPoints: entries.map(e => join(SRC, e)),
        bundle: true,
        format: 'esm',
        write: false,
        metafile: true,
        outdir: join(ROOT, 'unused-out'),
        logLevel: 'silent',
    });
    return new Set(Object.keys(result.metafile.inputs).map(p => relative(SRC, join(ROOT, p)).replaceAll('\\', '/')));
}

/**
 * Top-level declarations that hold state of the module's own: a `let` or
 * `var`, or a `const` bound to a fresh mutable value (an object, array or
 * `new` instance). Frozen values, primitives, functions and a binding to
 * a registry on globalThis hold none.
 *   "let map = null;"                                    -> stateful
 *   "const seen = new Map();"                            -> stateful
 *   "const providers = (globalThis.__onaX ??= { a: 1 })" -> not
 *   "const KINDS = Object.freeze({ a: 'a' });"           -> not
 *   "const LIMIT = 50;"                                  -> not
 */
function stateDeclarations(source) {
    const found = [];
    for (const line of source.split('\n')) {
        if (/^(let|var)\s/.test(line)) { found.push(line.trim()); continue; }
        const m = /^(?:export\s+)?const\s+[\w$]+\s*=\s*(.*)$/.exec(line);
        if (!m) continue;
        const init = m[1].trimStart();
        if (/^\(?\s*globalThis\./.test(init) || /^Object\.freeze\(/.test(init)) continue;
        if (/^(new\s|\{|\[)/.test(init)) found.push(line.trim());
    }
    return found;
}

test('stateDeclarations finds module state', () => {
    assert.deepEqual(stateDeclarations('let map = null;\nvar x;\nconst seen = new Map();\nconst list = [];\nconst o = {'),
        ['let map = null;', 'var x;', 'const seen = new Map();', 'const list = [];', 'const o = {']);
});

test('stateDeclarations ignores constants, frozen values, globalThis registries and nested scopes', () => {
    const src = [
        "const LIMIT = 50;",
        "export const MAP_ATTR = 'data-ona-map';",
        "export const FEATURE = Object.freeze({ a: 'a' });",
        "export const providers = (globalThis.__onaProviders ??= {",
        "function f() {",
        "    let local = 1;",
        "    const inner = new Map();",
        "}",
    ].join('\n');
    assert.deepEqual(stateDeclarations(src), []);
});

test('a bundle and the modules loaded on their own share none with state of its own', async () => {
    const separate = moduleImportsInCSharp().filter(m => !ENTRIES.includes(m));
    assert.ok(separate.includes('hudLayout.js') && separate.includes('gl/glPopup.js'),
        `C# module imports not found: ${separate.join(', ')}`);
    // Every Release bundle against them.
    const bundled = await graphOf(ENTRIES);
    const loose = await graphOf(separate);
    assert.ok(bundled.has('gl/glRenderer.js') && loose.has('hudLayout.js'), 'both graphs were read');
    const shared = [...bundled].filter(m => loose.has(m)).sort();
    for (const module of shared) {
        const state = stateDeclarations(readFileSync(join(SRC, module), 'utf8'));
        assert.deepEqual(state, [],
            `${module} is in the Release bundle and loaded on its own too, so it runs as two copies; `
            + 'it must keep no module state (move it onto globalThis, or keep the module out of one side)');
    }
});
