// Tests for stamp-cache-name.mjs. Run via:
//   node --test scripts/__tests__/stamp-cache-name.test.mjs
//
// The stamp, the precache list and --verify are tested in-process through
// the exported functions. The last tests start the script as the MSBuild
// target and the Dockerfile do, and pin what only the command line owns:
// argv parsing, the messages and the exit codes the build fails on.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { stampServiceWorker, verifyServiceWorker } from '../stamp-cache-name.mjs';

const SCRIPT = fileURLToPath(new URL('../stamp-cache-name.mjs', import.meta.url));

// --- helpers --------------------------------------------------------

/** The files of a minimal published wwwroot: APP_SHELL's entries and
 *  one file under each precached directory. */
const SHELL_FILES = {
    'index.html': '<html><body>seed</body></html>',
    'appsettings.json': '{}',
    'css/app.css': '/* seed */',
    'css/print.css': '/* seed */',
    'js/errorRelayBoot.js': 'console.log("seed");',
    '_framework/dotnet.js': '/* runtime */',
};

/** Minimal SW source: a CACHE_NAME line, the empty PUBLISHED_ASSETS
 *  list and an APP_SHELL fragment in the exact shape the parser
 *  expects. Anything else the real SW has (fetch handler etc.) is
 *  irrelevant to the stamp. */
const SW_SOURCE = [
    `// The publish fills the line \`const PUBLISHED_ASSETS = [];\` below in.`,
    `const CACHE_NAME = 'ona-plotter-dev';`,
    `const TILE_CACHE_NAME = 'ona-plotter-tiles-v1';`,
    `const SCOPE = self.registration ? self.registration.scope : self.location.href;`,
    `const PUBLISHED_ASSETS = [];`,
    `const APP_SHELL = [`,
    `    SCOPE,`,
    `    new URL('css/app.css', SCOPE).toString(),`,
    `    new URL( "css/print.css" ,SCOPE ).toString(),`,
    `    ...PUBLISHED_ASSETS.map((rel) => new URL(rel, SCOPE).toString())`,
    `];`,
    ``,
].join('\n');

const shellFilesWithout = (rel) => Object.fromEntries(Object.entries(SHELL_FILES).filter(([name]) => name !== rel));

/** Writes rel (relative to dir) with content, creating parent dirs. */
function put(dir, rel, content) {
    mkdirSync(join(dir, rel, '..'), { recursive: true });
    writeFileSync(join(dir, rel), content);
}

/**
 * A temp dir laid out like a published wwwroot, removed after the test:
 *   service-worker.js, index.html, appsettings.json, css/app.css,
 *   js/errorRelayBoot.js, _framework/dotnet.js
 * Returns the path of its service worker.
 */
function wwwroot(t, { files = SHELL_FILES, sw = SW_SOURCE } = {}) {
    const dir = mkdtempSync(join(tmpdir(), 'stamp-cache-test-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    for (const [rel, content] of Object.entries(files)) put(dir, rel, content);
    writeFileSync(join(dir, 'service-worker.js'), sw);
    return join(dir, 'service-worker.js');
}

/** The repository's service worker and a stub for every file it names by
 *  literal, the worker itself included. */
function repositoryWorker(t) {
    const sw = readFileSync(new URL('../../OnaPlotter/wwwroot/service-worker.js', import.meta.url), 'utf8');
    const named = [...sw.matchAll(/new URL\(\s*'([^']+)'\s*,\s*SCOPE\s*\)/g)].map((m) => m[1]);
    const stubs = [...named, ...Object.keys(SHELL_FILES)].map((rel) => [rel, `/* ${rel} */`]);
    return wwwroot(t, { files: Object.fromEntries(stubs), sw });
}

/** The list the stamp wrote into the SW at swPath. */
function readPublishedAssets(swPath) {
    const m = readFileSync(swPath, 'utf8').match(/^const PUBLISHED_ASSETS = (\[.*\]);$/m);
    if (!m) throw new Error('PUBLISHED_ASSETS not found after stamp');
    return JSON.parse(m[1]);
}

function readCacheName(swPath) {
    const m = readFileSync(swPath, 'utf8').match(/const CACHE_NAME = '(ona-plotter-[\w-]+)'/);
    if (!m) throw new Error('CACHE_NAME not found after stamp');
    return m[1];
}

/** Stamps a fresh copy of the source worker (no stale stamp from an earlier run). */
function restamp(swPath, sw = SW_SOURCE) {
    writeFileSync(swPath, sw);
    return stampServiceWorker(swPath);
}

// --- CACHE_NAME -----------------------------------------------------

test('same contents -> same CACHE_NAME, written into the worker', (t) => {
    // A deploy that changes nothing the worker caches doesn't bump the
    // cache, so the next page load installs nothing.
    const swPath = wwwroot(t);
    const first = stampServiceWorker(swPath);
    assert.match(first, /^ona-plotter-[a-f0-9]{12}$/);
    assert.equal(readCacheName(swPath), first);
    assert.equal(restamp(swPath), first);
});

test('changing a shell file bumps the CACHE_NAME', (t) => {
    // Otherwise the helm keeps serving the previous CSS / boot script
    // until a manual cache clear.
    const swPath = wwwroot(t);
    const before = stampServiceWorker(swPath);
    put(join(swPath, '..'), 'css/app.css', '/* NEW VERSION */');
    assert.notEqual(restamp(swPath), before);
});

test('moving bytes from one shell file to the next bumps the CACHE_NAME', (t) => {
    const swPath = wwwroot(t, { files: { ...SHELL_FILES, 'css/app.css': 'a{}', 'css/print.css': 'b{}' } });
    const before = stampServiceWorker(swPath);
    put(join(swPath, '..'), 'css/app.css', 'a{}b');
    put(join(swPath, '..'), 'css/print.css', '{}');
    assert.notEqual(restamp(swPath), before);
});

test('changing the worker source bumps the CACHE_NAME', (t) => {
    // A new fetch rule or cache strategy is a behaviour change even when
    // no cached file changed.
    const swPath = wwwroot(t);
    const before = stampServiceWorker(swPath);
    assert.notEqual(restamp(swPath, SW_SOURCE + '// behaviour tweak\n'), before);
});

test('changing a precached module\'s bytes bumps the CACHE_NAME', (t) => {
    // A stable-named module (gl/glInterop.js re-exporting a new bundle, a
    // changed C#-imported module) must not stay pinned in the old cache.
    const swPath = wwwroot(t);
    put(join(swPath, '..'), 'js/deadman.js', 'export const v = 1;');
    const before = stampServiceWorker(swPath);
    put(join(swPath, '..'), 'js/deadman.js', 'export const v = 2;');
    assert.notEqual(stampServiceWorker(swPath), before);
});

test('re-stamping the repository\'s worker rewrites the same file', (t) => {
    // `dotnet publish` twice with no source change in between. The worker
    // names its own file too; its earlier stamp must not go into the next.
    const swPath = repositoryWorker(t);
    stampServiceWorker(swPath);
    const first = readFileSync(swPath, 'utf8');
    stampServiceWorker(swPath);
    assert.equal(readFileSync(swPath, 'utf8'), first);
});

test('TILE_CACHE_NAME is left untouched', (t) => {
    // It shares the 'ona-plotter-' prefix but has its own bump policy.
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    assert.match(readFileSync(swPath, 'utf8'), /TILE_CACHE_NAME = 'ona-plotter-tiles-v1'/);
});

// --- precache list (PUBLISHED_ASSETS) --------------------------------

test('lists every published _framework file and js module, sorted', (t) => {
    // The offline-boot contract: the install precaches everything the
    // browser loads from _framework/ and js/, nested modules and
    // hashed bundles included, and nothing it never asks for
    // (precompressed siblings are negotiated under the original URL,
    // source maps load only in devtools, APP_SHELL lists what is
    // used of css/ and fonts/).
    const swPath = wwwroot(t);
    for (const rel of [
        '_framework/blazor.webassembly.js',
        '_framework/blazor.webassembly.js.map',
        '_framework/dotnet.native.l9w6gmu0b1.wasm',
        '_framework/dotnet.native.l9w6gmu0b1.wasm.br',
        '_framework/OnaPlotter.fs8ygj2sr2.wasm',
        '_framework/OnaPlotter.fs8ygj2sr2.wasm.gz',
        'js/gl/glInterop.js',
        'js/gl.js',
        'js/tile.map.js',
        'js/glInterop.7HD2KQ1M.js',
        'js/glInterop.7HD2KQ1M.js.br',
        'js/platform/viewport.js',
        'js/version.g.js',
        'css/bootstrap/bootstrap.min.css',
        'fonts/InterVariable.woff2',
    ]) put(join(swPath, '..'), rel, `/* ${rel} */`);
    stampServiceWorker(swPath);
    assert.deepEqual(readPublishedAssets(swPath), [
        '_framework/OnaPlotter.fs8ygj2sr2.wasm',
        '_framework/blazor.webassembly.js',
        '_framework/dotnet.js',
        '_framework/dotnet.native.l9w6gmu0b1.wasm',
        'js/errorRelayBoot.js',
        'js/gl.js',
        'js/gl/glInterop.js',
        'js/glInterop.7HD2KQ1M.js',
        'js/platform/viewport.js',
        'js/tile.map.js',
        'js/version.g.js',
    ]);
});

test('a second hashed bundle is precached and bumps the CACHE_NAME', (t) => {
    // A build step that writes another hashed bundle needs no edit here
    // or in the service worker, and the list and CACHE_NAME change in the
    // same write, so no worker ships a list its cache name does not cover.
    const swPath = wwwroot(t);
    put(join(swPath, '..'), 'js/other.5QWJ3KXR.js', 'export const a = 1;');
    const before = stampServiceWorker(swPath);
    put(join(swPath, '..'), 'js/glInterop.ABCDEFGH.js', 'export const gl = 1;');
    assert.notEqual(stampServiceWorker(swPath), before);
    assert.ok(readPublishedAssets(swPath).includes('js/glInterop.ABCDEFGH.js'));
});

// --- refusals: the build fails and the worker stays as it was ---------

/** Asserts that stamping swPath throws `message` and writes nothing. */
function assertRefused(swPath, message) {
    const before = readFileSync(swPath, 'utf8');
    assert.throws(() => stampServiceWorker(swPath), message);
    assert.equal(readFileSync(swPath, 'utf8'), before);
}

test('no CACHE_NAME assignment -> refused', (t) => {
    // A silent skip would ship the source's placeholder name: the stale
    // cache the stamp exists to prevent.
    assertRefused(wwwroot(t, { sw: '// no CACHE_NAME here\n' }), /no 'const CACHE_NAME = "ona-plotter-\.\.\."' line/);
});

test('no PUBLISHED_ASSETS declaration -> refused', (t) => {
    // A worker without its precache list installs a cache that cannot
    // boot offline after an update.
    assertRefused(wwwroot(t, { sw: SW_SOURCE.replace('const PUBLISHED_ASSETS = [];\n', '') }),
        /no one-line 'const PUBLISHED_ASSETS = \[\.\.\.\];'/);
});

test('no APP_SHELL entries -> refused', (t) => {
    // A name not derived from the contents (a git hash, or
    // 'ona-plotter-unknown' without git) could repeat across builds.
    const files = { '_framework/dotnet.js': '/* runtime */', 'js/deadman.js': 'export {};' };
    assertRefused(wwwroot(t, { files, sw: `const CACHE_NAME = 'ona-plotter-dev';\nconst PUBLISHED_ASSETS = [];\n` }),
        /no APP_SHELL/);
});

test('an APP_SHELL file missing from the publish -> refused', (t) => {
    // The worker's cache.addAll would reject on the 404: the install
    // fails at every helm, silently, and no update ever activates.
    assertRefused(wwwroot(t, { files: shellFilesWithout('css/app.css') }), /the publish lacks files the worker's install needs \(css\/app\.css\)/);
    // Also one named in another layout.
    assertRefused(wwwroot(t, { files: shellFilesWithout('css/print.css') }), /install needs \(css\/print\.css\)/);
});

test('a publish without appsettings.json -> refused', (t) => {
    // The install fetches it too, outside APP_SHELL.
    assertRefused(wwwroot(t, { files: shellFilesWithout('appsettings.json') }), /install needs \(appsettings\.json\)/);
});

test('a publish without _framework/ -> refused', (t) => {
    // Without the runtime in the list the worker cannot boot offline.
    assertRefused(wwwroot(t, { files: shellFilesWithout('_framework/dotnet.js') }), /no _framework\/ directory/);
});

test('a publish whose runtime loader is only there under a fingerprinted name -> refused', (t) => {
    // blazor.webassembly.js imports ./dotnet.js: the app would not start.
    const files = { ...shellFilesWithout('_framework/dotnet.js'), '_framework/dotnet.q22suwrh1j.js': '/* runtime */' };
    assertRefused(wwwroot(t, { files }), /no _framework\/dotnet\.js in /);
});

test('an earlier publish\'s fingerprinted files -> refused', (t) => {
    // `dotnet publish -o X` into a folder that was not emptied keeps the
    // previous build's app assembly next to this one's; precaching (and
    // deploying) it would ship dead megabytes in every install.
    const swPath = wwwroot(t);
    put(join(swPath, '..'), '_framework/OnaPlotter.8oe7srq7c0.wasm', 'old build');
    put(join(swPath, '..'), '_framework/OnaPlotter.bgvtsuu5x2.wasm', 'new build');
    assertRefused(swPath,
        /holds files of more than one publish \(_framework\/OnaPlotter\.8oe7srq7c0\.wasm \+ _framework\/OnaPlotter\.bgvtsuu5x2\.wasm\); publish into an empty folder/);
});

test('two hashed versions of one bundle -> refused', (t) => {
    // A bundle step that does not clear its earlier output leaves both.
    const swPath = wwwroot(t);
    put(join(swPath, '..'), 'js/glInterop.AAAAAAAA.js', 'export {};');
    put(join(swPath, '..'), 'js/glInterop.BBBBBBBB.js', 'export {};');
    assertRefused(swPath, /js\/glInterop\.AAAAAAAA\.js \+ js\/glInterop\.BBBBBBBB\.js/);
});

test('one version per asset is a single publish', (t) => {
    // A fingerprinted file next to its unfingerprinted re-export, and two
    // fingerprinted files that differ only in extension, are not stale; nor
    // are names with a word as long as a fingerprint in the middle.
    const swPath = wwwroot(t);
    for (const rel of ['js/gl/glInterop.js', 'js/glInterop.7HD2KQ1M.js',
                       '_framework/dotnet.native.gyn70opcq7.js', '_framework/dotnet.native.mjledzavap.wasm',
                       '_framework/Microsoft.Extensions.Logging.xjram1wz68.wasm',
                       '_framework/Microsoft.Extensions.Logging.Abstractions.9ej5t6lkh9.wasm',
                       '_framework/System.Runtime.InteropServices.2g1h3k4l5m.wasm',
                       'js/map.components.min.js', 'js/map.components.min.json']) {
        put(join(swPath, '..'), rel, `/* ${rel} */`);
    }
    stampServiceWorker(swPath);
    assert.equal(readPublishedAssets(swPath).length, 11);
});

// --- verify (the Docker image's guard) ---------------------------------

test('verify accepts a stamped worker whose listed files are published', (t) => {
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    assert.deepEqual(verifyServiceWorker(swPath), []);
});

test('verify rejects the unstamped source worker', (t) => {
    // What a publish that skips the client's pipeline ships: the
    // placeholder CACHE_NAME and an empty list.
    assert.deepEqual(verifyServiceWorker(wwwroot(t)), [
        'CACHE_NAME is the unstamped source placeholder ona-plotter-dev',
        'PUBLISHED_ASSETS lists nothing under _framework/',
        'PUBLISHED_ASSETS lists nothing under js/',
        'PUBLISHED_ASSETS lacks the runtime loader _framework/dotnet.js',
    ]);
});

test('verify rejects a CACHE_NAME that is not a content stamp', (t) => {
    // A name not derived from the contents, e.g. a git-hash stand-in.
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    const stamped = readFileSync(swPath, 'utf8');
    for (const name of ['ona-plotter-unknown', 'ona-plotter-0123456789abcdef']) {
        writeFileSync(swPath, stamped.replace(/ona-plotter-[0-9a-f]{12}/, name));
        assert.deepEqual(verifyServiceWorker(swPath), [`CACHE_NAME ${name} is not a content stamp`]);
    }
});

test('verify rejects a list without a module', (t) => {
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    writeFileSync(swPath, readFileSync(swPath, 'utf8').replace(',"js/errorRelayBoot.js"', ''));
    assert.deepEqual(verifyServiceWorker(swPath), ['PUBLISHED_ASSETS lists nothing under js/']);
});

test('verify rejects a list naming files the publish lacks', (t) => {
    // A worker shipped without its files would fail every install.
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    rmSync(join(swPath, '..', '_framework/dotnet.js'));
    assert.deepEqual(verifyServiceWorker(swPath),
        ['PUBLISHED_ASSETS names files that are not published: _framework/dotnet.js']);
});

test('verify rejects a worker without a cache name', (t) => {
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    writeFileSync(swPath, readFileSync(swPath, 'utf8').replace(/^const CACHE_NAME = .*$/m, ''));
    assert.deepEqual(verifyServiceWorker(swPath), ['no CACHE_NAME assignment']);
});

test('verify rejects a list with the runtime loader only under a fingerprinted name', (t) => {
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    const fingerprinted = '_framework/dotnet.q22suwrh1j.js';
    put(join(swPath, '..'), fingerprinted, '/* runtime */');
    writeFileSync(swPath, readFileSync(swPath, 'utf8').replace('_framework/dotnet.js', fingerprinted));
    assert.deepEqual(verifyServiceWorker(swPath), ['PUBLISHED_ASSETS lacks the runtime loader _framework/dotnet.js']);
});

test('verify rejects a worker without the list declaration', (t) => {
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    writeFileSync(swPath, readFileSync(swPath, 'utf8').replace(/^const PUBLISHED_ASSETS = .*$/m, ''));
    assert.deepEqual(verifyServiceWorker(swPath), ['no PUBLISHED_ASSETS declaration']);
});

test('verify rejects a list it cannot read', (t) => {
    const swPath = wwwroot(t);
    stampServiceWorker(swPath);
    writeFileSync(swPath, readFileSync(swPath, 'utf8').replace(/^const PUBLISHED_ASSETS = .*$/m, "const PUBLISHED_ASSETS = ['js/a.js'];"));
    assert.deepEqual(verifyServiceWorker(swPath), ['PUBLISHED_ASSETS is not a JSON list']);
});

// --- the command line ---------------------------------------------------

/** Runs the script with args; returns its exit code and output. */
function cli(...args) {
    const { status, stdout, stderr } = spawnSync('node', [SCRIPT, ...args], { encoding: 'utf8' });
    return { status, stdout, stderr };
}

test('CLI: stamps in place, and --verify accepts the result', (t) => {
    const swPath = wwwroot(t);
    const stamped = cli(swPath);
    assert.equal(stamped.status, 0, stamped.stderr);
    assert.equal(stamped.stdout, `stamp-cache-name: CACHE_NAME = ${readCacheName(swPath)} in ${swPath}\n`);
    assert.match(readCacheName(swPath), /^ona-plotter-[a-f0-9]{12}$/);
    assert.deepEqual(cli('--verify', swPath), { status: 0, stdout: `stamp-cache-name: ${swPath} is stamped\n`, stderr: '' });
});

test('CLI: a refused stamp or a rejected worker exits 1 with the reason', (t) => {
    const swPath = wwwroot(t, { files: shellFilesWithout('css/app.css') });
    const stamp = cli(swPath);
    assert.equal(stamp.status, 1);
    assert.match(stamp.stderr, /^stamp-cache-name: the publish lacks files the worker's install needs/);
    assert.equal(readCacheName(swPath), 'ona-plotter-dev');

    const verify = cli('--verify', swPath);
    assert.equal(verify.status, 1);
    assert.match(verify.stderr, /is not a stamped Release worker:\n {2}CACHE_NAME is the unstamped source placeholder/);
});

test('CLI: an extra argument, or --verify without a path, exits 2 with the usage, nothing written', (t) => {
    const swPath = wwwroot(t);
    for (const args of [[swPath, 'unknown'], ['--verify']]) {
        const { status, stderr } = cli(...args);
        assert.equal(status, 2, args.join(' '));
        assert.match(stderr, /^usage: stamp-cache-name\.mjs /);
    }
    assert.equal(readCacheName(swPath), 'ona-plotter-dev');
});
