// Tests for bundle-interop.mjs against the real source tree: the entry
// becomes one flat hashed bundle the service worker routes as immutable, the
// published entry re-exports its bundle by a path that resolves, a rebuild
// replaces the previous bundles, the published copies of inlined modules go
// unless something loaded on its own (C#, index.html) needs them, a publish
// that still names a deleted module fails, and no module with state of
// its own is in a bundle and loaded on its own too.
// Run with: node --test scripts/__tests__/bundle-interop.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { cpSync, existsSync, mkdtempSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, sep } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { bundleInterop, ENTRIES, HASHED_BUNDLE, htmlModuleRefs, importGraph, separateModules } from '../bundle-interop.mjs';
import { spawnSync } from 'node:child_process';
import { loadWorker } from '../../OnaPlotter/wwwroot/js/__tests__/serviceWorkerHarness.mjs';

const ROOT = fileURLToPath(new URL('../../', import.meta.url));
const SRC = join(ROOT, 'OnaPlotter', 'wwwroot', 'js');
// The service worker's route for hashed bundles.
const JS_BUNDLE = loadWorker('http://boat.local/').constant('JS_BUNDLE');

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
            assert.doesNotMatch(`${bundle}.br`, HASHED_BUNDLE);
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
        // The previous publish's entry, a re-export: the bundle is built
        // from the source tree, not from it.
        writeFileSync(join(out, 'gl', 'glInterop.js'), "export * from '../glInterop.AAAAAAAA.js';\n");

        const bundle = (await bundleInterop(SRC, out))['gl/glInterop.js'];

        const names = readdirSync(out);
        assert.ok(!names.includes('glInterop.AAAAAAAA.js'));
        assert.ok(names.includes('other.CCCCCCCC.js'));
        assert.ok(readFileSync(join(out, 'gl', 'glInterop.js'), 'utf8').includes(`'../${bundle}'`));
    } finally {
        rmSync(out, { recursive: true, force: true });
    }
});

// --- inlined modules ------------------------------------------------------

/** Writes `files` ({ relativePath: source }) under a new temp dir. */
function tree(t, files) {
    const dir = mkdtempSync(join(tmpdir(), 'bundle-interop-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    for (const [rel, source] of Object.entries(files)) {
        mkdirSync(join(dir, rel, '..'), { recursive: true });
        writeFileSync(join(dir, rel), source);
    }
    return dir;
}

test('the published copies of inlined modules go, unless something loaded on its own needs them', async (t) => {
    const src = tree(t, {
        'gl/glInterop.js': "import { a } from './a.js';\nimport { s } from '../shared.js';\nimport { c } from '../csharp.js';\nexport const draw = () => a + s + c;\n",
        'gl/a.js': "export const a = 1;\n",
        'shared.js': "import { d } from './deep.js';\nexport const s = d;\n",
        'deep.js': "export const d = 2;\n",
        'csharp.js': "export const c = 3;\n",
        'loose.js': "import { s } from './shared.js';\nexport const l = await s;\n",
        'boot.js': "console.log('classic script');\n",
    });
    const out = tree(t, {});
    cpSync(src, out, { recursive: true });
    writeFileSync(join(out, 'gl', 'a.js.br'), 'stale');
    writeFileSync(join(out, 'gl', 'a.js.gz'), 'stale');

    await bundleInterop(src, out, ['gl/glInterop.js'], ['csharp.js', 'gl/glInterop.js']);

    for (const gone of ['gl/a.js', 'gl/a.js.br', 'gl/a.js.gz']) assert.ok(!existsSync(join(out, gone)), gone);
    // C# imports csharp.js; loose.js needs shared.js, and shared.js deep.js.
    for (const kept of ['gl/glInterop.js', 'csharp.js', 'shared.js', 'deep.js', 'loose.js', 'boot.js']) {
        assert.ok(existsSync(join(out, kept)), kept);
    }
    assert.ok(existsSync(join(src, 'gl', 'a.js')), 'the source tree is left alone');
});

test('htmlModuleRefs reads the scripts and module preloads of a page', () => {
    const html = '<link rel="modulepreload" href="js/kv.js" />\n<script src="./js/gl/boot.js"></script>\n'
        + "<script src = '/js/late.js'></script>\n"
        + '<script src="_framework/blazor.webassembly.js"></script>\n<link rel="manifest" href="manifest.json" />';
    assert.deepEqual(htmlModuleRefs(html), ['kv.js', 'gl/boot.js', 'late.js']);
});

test('separateModules reads the app\'s own C# and its page', (t) => {
    const app = tree(t, {
        'Services/A.cs': 'const string Path = "./js/a.js";',
        'Components/B.razor': 'Import("js/gl/b.js"); Import("./js/a.js");',
        'wwwroot/index.html': '<script src="js/page.js"></script>',
        'Services/A.cs.orig': '"./js/no.js"',
        'bin/B.cs': '"./js/no.js"',
        'obj/Release/C.cs': '"./js/no.js"',
        'node_modules/D.cs': '"./js/no.js"',
        'wwwroot/E.cs': '"./js/no.js"',
    });
    assert.deepEqual(separateModules(app).sort(), ['a.js', 'gl/b.js', 'page.js']);
});

test('a bundle is minified, licence texts left out', async (t) => {
    const src = tree(t, { 'top.js': '/*! licence */\nexport const twice = (distance) => distance * 2;\n' });
    const bundles = await bundleInterop(src, src, ['top.js'], []);
    assert.doesNotMatch(readFileSync(join(src, bundles['top.js']), 'utf8'), /licence|distance/);
});

test('index.html preloads every module the layout needs at each start', async () => {
    const appDir = join(ROOT, 'OnaPlotter');
    const imported = ['Components/Layout/MainLayout.razor', 'Components/Layout/AlarmBanner.razor',
        'Services/Alarms/AlarmSounder.cs', 'Services/AppUpdateService.cs'].flatMap((file) =>
        [...readFileSync(join(appDir, file), 'utf8').matchAll(/"\.\/js\/([\w./-]+\.js)"/g)].map((m) => m[1]));
    assert.ok(imported.includes('deadman.js') && imported.includes('platform/swUpdate.js'), `parsed ${imported}`);
    // With what those import: each would be another round trip.
    const needed = await importGraph(SRC, imported);
    const preloaded = htmlModuleRefs(readFileSync(join(appDir, 'wwwroot', 'index.html'), 'utf8'));
    assert.deepEqual([...needed].filter((m) => !preloaded.includes(m)), []);
});

test('a module index.html loads stays, and a publish that loses one fails', async (t) => {
    const app = {
        'wwwroot/js/gl/glInterop.js': "import { k } from '../kv.js';\nimport { a } from './a.js';\nexport const draw = () => k + a;\n",
        'wwwroot/js/gl/a.js': "export const a = 1;\n",
        'wwwroot/js/kv.js': "export const k = 2;\n",
        'wwwroot/index.html': '<link rel="modulepreload" href="js/kv.js" />\n',
    };
    const src = tree(t, app);
    const publish = () => {
        const out = tree(t, {});
        cpSync(join(src, 'wwwroot'), out, { recursive: true });
        return out;
    };

    const out = publish();
    await bundleInterop(join(src, 'wwwroot', 'js'), join(out, 'js'), ['gl/glInterop.js']);
    assert.ok(existsSync(join(out, 'js', 'kv.js')), 'index.html preloads kv.js');
    assert.ok(!existsSync(join(out, 'js', 'gl', 'a.js')));

    // Nothing kept: index.html names a deleted module.
    await assert.rejects(bundleInterop(join(src, 'wwwroot', 'js'), join(publish(), 'js'), ['gl/glInterop.js'], []),
        /index\.html -> kv\.js/);

    // A module loaded on its own names one by a path esbuild does not follow.
    const named = publish();
    writeFileSync(join(named, 'js', 'loose.js'), "export const u = new URL('./gl/a.js', import.meta.url);\n");
    await assert.rejects(bundleInterop(join(src, 'wwwroot', 'js'), join(named, 'js'), ['gl/glInterop.js'], ['kv.js']),
        /loose\.js -> gl\/a\.js/);
});

test('the real publish keeps only the modules loaded on their own', async (t) => {
    const out = tree(t, {});
    const isTest = (p) => /\.test\.m?js$/.test(p) || p.split(sep).includes('__tests__');
    cpSync(SRC, out, { recursive: true, filter: (p) => !isTest(p) });

    await bundleInterop(SRC, out);

    const inlined = [...await importGraph(SRC, ENTRIES)].filter((m) => !ENTRIES.includes(m));
    assert.ok(inlined.includes('gl/glRenderer.js'), 'the graph was read');
    // version.g.js is a classic script the build generates, absent before the first build.
    const separate = separateModules(join(ROOT, 'OnaPlotter'))
        .filter((m) => !ENTRIES.includes(m) && m !== 'version.g.js');
    const needed = await importGraph(SRC, separate);
    for (const module of inlined) assert.equal(existsSync(join(out, module)), needed.has(module), module);
    for (const module of separate) assert.ok(existsSync(join(out, module)), `C# or index.html loads ${module}`);
});

test('an entry at the top of js/ imports its bundle by a relative path', async (t) => {
    const src = tree(t, { 'top.js': 'export const a = 1;\n' });
    const out = tree(t, {});
    cpSync(src, out, { recursive: true });
    const bundles = await bundleInterop(src, out, ['top.js'], []);
    assert.ok(readFileSync(join(out, 'top.js'), 'utf8').includes(`'./${bundles['top.js']}'`));
});

test('an entry whose bundle the service worker would not serve as immutable fails the publish', async (t) => {
    const src = tree(t, { 'gl/gl.interop.js': 'export const a = 1;\n' });
    const out = tree(t, {});
    cpSync(src, out, { recursive: true });
    await assert.rejects(bundleInterop(src, out, ['gl/gl.interop.js'], []), /gl\/gl\.interop\.js is not named/);
});

/** Runs the script as the publish target does. */
const cli = (...args) => spawnSync(process.execPath, [join(ROOT, 'scripts', 'bundle-interop.mjs'), ...args], { encoding: 'utf8' });

test('CLI: bundles the app\'s entry and names the bundle', (t) => {
    const app = tree(t, {
        'wwwroot/js/gl/glInterop.js': 'export const draw = () => 1;\n',
        'wwwroot/index.html': '',
    });
    const out = tree(t, { 'gl/glInterop.js': '' });
    const { status, stdout, stderr } = cli(join(app, 'wwwroot', 'js'), out);
    assert.equal(status, 0, stderr);
    assert.match(stdout, /^bundle-interop: gl\/glInterop\.js -> glInterop\.[A-Z0-9]{8}\.js\n$/);
});

test('CLI: a missing argument exits 2 with the usage; a missing source fails naming it', (t) => {
    const usage = cli(SRC);
    assert.equal(usage.status, 2);
    assert.match(usage.stderr, /^usage: bundle-interop\.mjs /);

    const app = tree(t, { 'wwwroot/index.html': '' });
    const missing = cli(join(app, 'wwwroot', 'js'), tree(t, {}));
    assert.notEqual(missing.status, 0);
    assert.match(missing.stderr, /wwwroot[\\/]js/);
});

// --- state in two copies --------------------------------------------------
// A module that a bundle and a separately loaded module both import runs as
// two copies in Release: one inlined in the bundle, one at its own js/ URL.
// State in it would drift apart, one side writing into one copy, the other
// reading the second. In a Debug build there is one copy, so no other test
// can see it.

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
    const separate = separateModules(join(ROOT, 'OnaPlotter'))
        .filter(m => !ENTRIES.includes(m) && m !== 'version.g.js');
    assert.ok(separate.includes('hudLayout.js') && separate.includes('gl/glPopup.js')
        && separate.includes('keyValueStore.js'), `separate modules not found: ${separate.join(', ')}`);
    // Every Release bundle against them.
    const bundled = await importGraph(SRC, ENTRIES);
    const loose = await importGraph(SRC, separate);
    assert.ok(bundled.has('gl/glRenderer.js') && loose.has('hudLayout.js'), 'both graphs were read');
    const shared = [...bundled].filter(m => loose.has(m)).sort();
    for (const module of shared) {
        const state = stateDeclarations(readFileSync(join(SRC, module), 'utf8'));
        assert.deepEqual(state, [],
            `${module} is in the Release bundle and loaded on its own too, so it runs as two copies; `
            + 'it must keep no module state (move it onto globalThis, or keep the module out of one side)');
    }
});
