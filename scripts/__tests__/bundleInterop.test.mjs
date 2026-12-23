// A module that both the Release interop bundle and a separately loaded
// module import runs as two copies in Release: one inlined in the bundle,
// one at its own js/ URL. Such a module must hold no state of its own, or
// the two copies drift apart (an engine registering into one copy, the
// bench runner reading the other). This test builds the bundle's module
// graph with esbuild, the way scripts/bundle-interop.mjs does, and the
// graph of every module C# imports on its own, and checks each module the
// two share.
// Run via: node --test scripts/__tests__/bundleInterop.test.mjs

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { build } from 'esbuild';
import { ENTRIES } from '../bundle-interop.mjs';

const ROOT = fileURLToPath(new URL('../../', import.meta.url));
const JS = join(ROOT, 'OnaPlotter', 'wwwroot', 'js');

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
 * Input:  ModulePath = "./js/bench.js";   "import", "./js/platform/viewport.js"
 * Yields: "bench.js", "platform/viewport.js"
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
        entryPoints: entries.map(e => join(JS, e)),
        bundle: true,
        format: 'esm',
        write: false,
        metafile: true,
        outdir: join(ROOT, 'unused-out'),
        logLevel: 'silent',
    });
    return new Set(Object.keys(result.metafile.inputs).map(p => relative(JS, join(ROOT, p)).replaceAll('\\', '/')));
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
export function stateDeclarations(source) {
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

describe('stateDeclarations', () => {
    it('finds module state', () => {
        assert.deepEqual(stateDeclarations('let map = null;\nvar x;\nconst seen = new Map();\nconst list = [];\nconst o = {'),
            ['let map = null;', 'var x;', 'const seen = new Map();', 'const list = [];', 'const o = {']);
    });

    it('ignores constants, frozen values, globalThis registries and nested scopes', () => {
        const src = [
            "const LIMIT = 50;",
            "export const MAP_ATTR = 'data-ona-map';",
            "export const FEATURE = Object.freeze({ a: 'a' });",
            "export const providers = (globalThis.__onaBenchProviders ??= {",
            "function f() {",
            "    let local = 1;",
            "    const inner = new Map();",
            "}",
        ].join('\n');
        assert.deepEqual(stateDeclarations(src), []);
    });

    it('catches bench.js, the runner state that must load as one copy', () => {
        assert.ok(stateDeclarations(readFileSync(join(JS, 'bench.js'), 'utf8')).length > 0);
    });
});

describe('Release bundle and separately loaded modules', () => {
    it('share only modules without state of their own', async () => {
        const separate = moduleImportsInCSharp().filter(m => !ENTRIES.includes(m));
        assert.ok(separate.includes('bench.js') && separate.includes('historyMapLayer.js'),
            `C# module imports not found: ${separate.join(', ')}`);
        // Every Release bundle (the chart's and Engine A's) against them.
        const bundled = await graphOf(ENTRIES);
        const loose = await graphOf(separate);
        const shared = [...bundled].filter(m => loose.has(m)).sort();
        assert.ok(shared.length > 0, 'the graphs share a module (mapTestHandle.js at least)');
        for (const module of shared) {
            const state = stateDeclarations(readFileSync(join(JS, module), 'utf8'));
            assert.deepEqual(state, [],
                `${module} is in the Release bundle and loaded on its own too, so it runs as two copies; `
                + 'it must keep no module state (move it onto globalThis, or keep the module out of one side)');
        }
    });
});
