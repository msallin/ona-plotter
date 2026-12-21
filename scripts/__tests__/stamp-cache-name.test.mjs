// Tests for stamp-cache-name.mjs. Run via:
//   node --test scripts/__tests__/stamp-cache-name.test.mjs
//
// .mjs so the file-extension picks ESM without a package.json. The
// script runs as a child process so we exercise the CLI surface the
// MSBuild target actually invokes; that's the integration boundary
// we care about pinning. Reaching into the script's internals would
// miss bugs like "the argv parsing reordered" or "the regex anchor
// drifted across edits".

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, rmSync, symlinkSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const SCRIPT = fileURLToPath(new URL('../stamp-cache-name.mjs', import.meta.url));

// --- helpers --------------------------------------------------------

/**
 * Build a temp dir laid out like a published wwwroot:
 *
 *   <tmp>/
 *     service-worker.js     (source matching the real shape)
 *     index.html
 *     css/app.css
 *     js/errorRelayBoot.js
 *     _framework/dotnet.js
 *
 * The SW source mirrors the APP_SHELL fragment from the real file -
 * the script's regex parses the same `new URL('...', SCOPE)` literal
 * pattern. Returns the tmp dir so the caller can mutate files +
 * cleanup.
 */
function setupTempWwwroot(shellFiles = {
    'index.html': '<html><body>seed</body></html>',
    'css/app.css': '/* seed */',
    'js/errorRelayBoot.js': 'console.log("seed");',
    '_framework/dotnet.js': '/* runtime */',
}) {
    const dir = mkdtempSync(join(tmpdir(), 'stamp-cache-test-'));
    for (const [rel, content] of Object.entries(shellFiles)) {
        const full = join(dir, rel);
        mkdirSync(join(full, '..'), { recursive: true });
        writeFileSync(full, content);
    }
    writeFileSync(join(dir, 'service-worker.js'), buildSwSource());
    return dir;
}

/** Minimal SW source: a CACHE_NAME line, the empty PUBLISHED_ASSETS
 *  list and an APP_SHELL fragment in the exact shape the parser
 *  expects. Anything else the real SW has (fetch handler etc.) is
 *  irrelevant to the stamp. */
function buildSwSource() {
    return [
        `const CACHE_NAME = 'ona-plotter-vSEED';`,
        `const TILE_CACHE_NAME = 'ona-plotter-tiles-v1';`,
        `const SCOPE = self.registration ? self.registration.scope : self.location.href;`,
        `const PUBLISHED_ASSETS = [];`,
        `const APP_SHELL = [...new Set([`,
        `    SCOPE,`,
        `    new URL('css/app.css', SCOPE).toString(),`,
        `    new URL('js/errorRelayBoot.js', SCOPE).toString(),`,
        `    ...PUBLISHED_ASSETS.map((rel) => new URL(rel, SCOPE).toString())`,
        `])];`,
        ``,
    ].join('\n');
}

/** The list the stamp wrote into the SW at swPath. */
function readPublishedAssets(swPath) {
    const m = readFileSync(swPath, 'utf8').match(/^const PUBLISHED_ASSETS = (\[.*\]);$/m);
    if (!m) throw new Error('PUBLISHED_ASSETS not found after stamp');
    return JSON.parse(m[1]);
}

/** Writes rel (relative to dir) with content, creating parent dirs. */
function put(dir, rel, content) {
    mkdirSync(join(dir, rel, '..'), { recursive: true });
    writeFileSync(join(dir, rel), content);
}

function readCacheName(swPath) {
    const src = readFileSync(swPath, 'utf8');
    const m = src.match(/const CACHE_NAME = '(ona-plotter-[\w-]+)'/);
    if (!m) throw new Error('CACHE_NAME not found after stamp');
    return m[1];
}

/** Run the script and return stdout. Throws on non-zero exit. */
function runStamp(swPath) {
    const args = [SCRIPT, swPath];
    return execFileSync('node', args, { encoding: 'utf8' });
}

// --- tests ----------------------------------------------------------

test('content-based stamp: same shell contents -> same CACHE_NAME', () => {
    // The whole point of the content-based stamp: a no-shell-change
    // deploy (a C#-only PR, a doc tweak) doesn't bump the cache, so
    // the helm's app-shell cache survives across deploys and the
    // network-first /js/* handler doesn't have to re-fetch the world
    // on the next page load.
    const dir = setupTempWwwroot();
    try {
        runStamp(join(dir, 'service-worker.js'));
        const first = readCacheName(join(dir, 'service-worker.js'));

        // Restore SW source to a fresh seed (the stamp wrote to it)
        // then re-stamp. Shell files are byte-identical -> hash
        // should be identical too.
        writeFileSync(join(dir, 'service-worker.js'), buildSwSource());
        runStamp(join(dir, 'service-worker.js'));
        const second = readCacheName(join(dir, 'service-worker.js'));

        assert.equal(first, second, 'stamp should be stable across identical inputs');
        assert.match(first, /^ona-plotter-[a-f0-9]{12}$/);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('content-based stamp: changing a shell file bumps the CACHE_NAME', () => {
    // The other half of the contract: when something DOES change in
    // the shell, the helm must pick it up. Without this, the helm
    // would keep serving the previous CSS / boot script forever
    // (until a manual cache clear), which is the bug the original
    // git-hash stamp existed to fix.
    const dir = setupTempWwwroot();
    try {
        runStamp(join(dir, 'service-worker.js'));
        const before = readCacheName(join(dir, 'service-worker.js'));

        // Mutate one shell file - reset SW source so we're stamping
        // a fresh seed (no stale stamp from the previous run).
        writeFileSync(join(dir, 'css/app.css'), '/* NEW VERSION */');
        writeFileSync(join(dir, 'service-worker.js'), buildSwSource());
        runStamp(join(dir, 'service-worker.js'));
        const after = readCacheName(join(dir, 'service-worker.js'));

        assert.notEqual(before, after, 'shell change should bump the stamp');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('content-based stamp: SW source change bumps the CACHE_NAME', () => {
    // A SW logic change (new fetch rule, new cache strategy) is a
    // helm-visible behaviour change that warrants a cache bump even
    // when no shell file changed. Hashing the SW source itself into
    // the digest captures that.
    const dir = setupTempWwwroot();
    try {
        runStamp(join(dir, 'service-worker.js'));
        const before = readCacheName(join(dir, 'service-worker.js'));

        // Add a comment to the SW source (no shell change) then
        // re-stamp from the modified-but-not-yet-stamped baseline.
        const swPath = join(dir, 'service-worker.js');
        writeFileSync(swPath, buildSwSource() + '// behaviour tweak\n');
        runStamp(swPath);
        const after = readCacheName(swPath);

        assert.notEqual(before, after, 'SW source change should bump the stamp');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('no APP_SHELL entries -> non-zero exit, nothing written', () => {
    // If the SW file ever loses its `new URL(..., SCOPE)` pattern (e.g.
    // someone refactors the shell list into a fetch call), the build
    // fails: a name not derived from the contents (a git hash, or
    // 'ona-plotter-unknown' without git) could repeat across builds.
    const dir = mkdtempSync(join(tmpdir(), 'stamp-cache-noshell-'));
    try {
        const swPath = join(dir, 'service-worker.js');
        put(dir, '_framework/dotnet.js', '/* runtime */');
        put(dir, 'js/deadman.js', 'export {};');
        writeFileSync(swPath, `const CACHE_NAME = 'ona-plotter-vSEED';\nconst PUBLISHED_ASSETS = [];\n`);
        assert.throws(() => runStamp(swPath), /no APP_SHELL/);
        assert.equal(readCacheName(swPath), 'ona-plotter-vSEED');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('an extra argument -> usage error, nothing written', () => {
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        assert.throws(() => execFileSync('node', [SCRIPT, swPath, 'unknown'], { stdio: 'pipe' }), /usage/);
        assert.equal(readCacheName(swPath), 'ona-plotter-vSEED');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('--verify rejects a CACHE_NAME that is not a content stamp', () => {
    // A name not derived from the contents, e.g. a git-hash stand-in.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        runStamp(swPath);
        writeFileSync(swPath, readFileSync(swPath, 'utf8').replace(/ona-plotter-[0-9a-f]{12}/, 'ona-plotter-unknown'));
        assert.throws(() => execFileSync('node', [SCRIPT, '--verify', swPath], { stdio: 'pipe' }),
            /ona-plotter-unknown is not a content stamp/);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('missing shell file -> non-zero exit, nothing written', () => {
    // A shell file declared in APP_SHELL but absent from the publish
    // makes the worker's cache.addAll reject on a 404: the install
    // fails at every helm, silently, and no update ever activates.
    // The build is the one place that failure is visible.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        rmSync(join(dir, 'css/app.css'));
        assert.throws(() => runStamp(swPath), /APP_SHELL names files the publish lacks \(css\/app\.css\)/);
        assert.equal(readCacheName(swPath), 'ona-plotter-vSEED');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('runs when invoked through a symlinked path', () => {
    // The CLI entry check compares real paths: a symlinked checkout
    // or script path must stamp, not exit 0 having written nothing.
    const dir = setupTempWwwroot();
    try {
        const link = join(dir, 'stamp-link.mjs');
        symlinkSync(SCRIPT, link);
        const swPath = join(dir, 'service-worker.js');
        execFileSync('node', [link, swPath], { encoding: 'utf8' });
        assert.match(readCacheName(swPath), /^ona-plotter-[a-f0-9]{12}$/);
        assert.deepEqual(readPublishedAssets(swPath), ['_framework/dotnet.js', 'js/errorRelayBoot.js']);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('CACHE_NAME assignment missing -> non-zero exit', () => {
    // The script's hard contract: if it can't find the line to
    // patch, it fails LOUDLY. Silent skip would mean the SW ships
    // with whatever the source CACHE_NAME literal is, which is
    // exactly the stale-cache class of bug the stamp exists to
    // prevent.
    const dir = mkdtempSync(join(tmpdir(), 'stamp-cache-noname-'));
    try {
        const swPath = join(dir, 'service-worker.js');
        writeFileSync(swPath, '// no CACHE_NAME here\n');
        assert.throws(() => runStamp(swPath),
                      /stamp-cache-name|exited with/);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('TILE_CACHE_NAME is left untouched', () => {
    // Regression guard: TILE_CACHE_NAME shares the 'ona-plotter-...'
    // prefix but has its own (rare) bump policy. The CACHE_NAME
    // regex must be anchored to the const-assignment to avoid
    // catching the tiles one. Pin via observation: after stamp, the
    // TILE_CACHE_NAME line should be unchanged.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        runStamp(swPath);
        const src = readFileSync(swPath, 'utf8');
        assert.match(src, /TILE_CACHE_NAME = 'ona-plotter-tiles-v1'/);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('idempotent: re-stamping the already-stamped file produces the same value', () => {
    // Hot dev loop case: someone runs `dotnet publish` twice with no
    // intervening source change. The second run's stamp should match
    // the first (no-op write to the SW file). The previous git-hash
    // stamp already had this property (same hash -> same stamp);
    // the content-hash variant inherits it.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        runStamp(swPath);
        const first = readFileSync(swPath, 'utf8');
        runStamp(swPath);
        const second = readFileSync(swPath, 'utf8');
        // Same CACHE_NAME and same precache list: the whole file.
        assert.equal(second, first);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

// --- precache list (PUBLISHED_ASSETS) --------------------------------

test('lists every published _framework file and js module, sorted', () => {
    // The offline-boot contract: the install precaches everything the
    // browser loads from _framework/ and js/, nested modules and
    // hashed bundles included, and nothing it never asks for
    // (precompressed siblings are negotiated under the original URL,
    // source maps load only in devtools, lib/ holds unused vendor
    // copies).
    const dir = setupTempWwwroot();
    try {
        for (const rel of [
            '_framework/blazor.webassembly.js',
            '_framework/blazor.webassembly.js.map',
            '_framework/dotnet.native.l9w6gmu0b1.wasm',
            '_framework/dotnet.native.l9w6gmu0b1.wasm.br',
            '_framework/OnaPlotter.fs8ygj2sr2.wasm',
            '_framework/OnaPlotter.fs8ygj2sr2.wasm.gz',
            'js/leafletInterop.js',
            'js/leafletInterop.5QWJ3KXR.js',
            'js/leafletInterop.5QWJ3KXR.js.br',
            'js/platform/viewport.js',
            'js/version.g.js',
            'css/bootstrap/bootstrap.min.css',
            'lib/bootstrap/dist/js/bootstrap.js',
        ]) put(dir, rel, `/* ${rel} */`);
        const swPath = join(dir, 'service-worker.js');
        runStamp(swPath);
        assert.deepEqual(readPublishedAssets(swPath), [
            '_framework/OnaPlotter.fs8ygj2sr2.wasm',
            '_framework/blazor.webassembly.js',
            '_framework/dotnet.js',
            '_framework/dotnet.native.l9w6gmu0b1.wasm',
            'js/errorRelayBoot.js',
            'js/leafletInterop.5QWJ3KXR.js',
            'js/leafletInterop.js',
            'js/platform/viewport.js',
            'js/version.g.js',
        ]);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('a second hashed bundle is precached and bumps the CACHE_NAME', () => {
    // A build step that writes another hashed bundle
    // (js/glInterop.<HASH>.js) needs no edit here or in the service
    // worker: it is listed because it is under js/, and the list and
    // CACHE_NAME change in the same write, so no worker ships a list
    // its cache name does not cover.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        put(dir, 'js/leafletInterop.5QWJ3KXR.js', 'export const a = 1;');
        runStamp(swPath);
        const before = readCacheName(swPath);

        put(dir, 'js/glInterop.ABCDEFGH.js', 'export const gl = 1;');
        runStamp(swPath);
        assert.ok(readPublishedAssets(swPath).includes('js/glInterop.ABCDEFGH.js'));
        assert.notEqual(readCacheName(swPath), before);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('changing a precached module\'s bytes bumps the CACHE_NAME', () => {
    // A stable-named module (leafletInterop.js re-exporting a new
    // bundle, a changed C#-imported module) must not stay pinned in
    // the old cache: its contents feed the stamp like a shell file's.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        put(dir, 'js/deadman.js', 'export const v = 1;');
        runStamp(swPath);
        const before = readCacheName(swPath);

        put(dir, 'js/deadman.js', 'export const v = 2;');
        runStamp(swPath);
        assert.notEqual(readCacheName(swPath), before);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('PUBLISHED_ASSETS declaration missing -> non-zero exit, nothing written', () => {
    // Same hard contract as the CACHE_NAME line: a worker shipped
    // without its precache list installs a cache that cannot boot
    // offline after an update.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        writeFileSync(swPath, buildSwSource().replace('const PUBLISHED_ASSETS = [];\n', ''));
        assert.throws(() => runStamp(swPath), /PUBLISHED_ASSETS/);
        assert.equal(readCacheName(swPath), 'ona-plotter-vSEED');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('a published wwwroot without _framework/ -> non-zero exit, nothing written', () => {
    // Without the runtime in the list the worker cannot boot offline;
    // a wwwroot without it is not a Blazor publish output.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        rmSync(join(dir, '_framework'), { recursive: true });
        assert.throws(() => runStamp(swPath), /no _framework\/ directory/);
        assert.equal(readCacheName(swPath), 'ona-plotter-vSEED');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

// --- files of an earlier publish ---------------------------------------

test('an earlier publish\'s fingerprinted files -> non-zero exit, nothing written', () => {
    // `dotnet publish -o X` into a folder that was not emptied keeps the
    // previous build's app assembly next to this one's; precaching (and
    // deploying) it would ship dead megabytes in every install.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        put(dir, '_framework/OnaPlotter.8oe7srq7c0.wasm', 'old build');
        put(dir, '_framework/OnaPlotter.bgvtsuu5x2.wasm', 'new build');
        assert.throws(() => runStamp(swPath),
            /holds files of more than one publish \(_framework\/OnaPlotter\.8oe7srq7c0\.wasm \+ _framework\/OnaPlotter\.bgvtsuu5x2\.wasm\); publish into an empty folder/);
        assert.equal(readCacheName(swPath), 'ona-plotter-vSEED');
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('two hashed versions of one bundle -> non-zero exit', () => {
    // A bundle step that does not clear its earlier output leaves both.
    const dir = setupTempWwwroot();
    try {
        put(dir, 'js/glInterop.AAAAAAAA.js', 'export {};');
        put(dir, 'js/glInterop.BBBBBBBB.js', 'export {};');
        assert.throws(() => runStamp(join(dir, 'service-worker.js')),
            /js\/glInterop\.AAAAAAAA\.js \+ js\/glInterop\.BBBBBBBB\.js/);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('one version per asset is a single publish', () => {
    // A fingerprinted file next to its unfingerprinted re-export, and two
    // fingerprinted files that differ only in extension, are not stale.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        for (const rel of ['js/leafletInterop.js', 'js/leafletInterop.5QWJ3KXR.js',
                           '_framework/dotnet.native.gyn70opcq7.js', '_framework/dotnet.native.mjledzavap.wasm',
                           '_framework/Microsoft.Extensions.Logging.xjram1wz68.wasm',
                           '_framework/Microsoft.Extensions.Logging.Abstractions.9ej5t6lkh9.wasm']) {
            put(dir, rel, `/* ${rel} */`);
        }
        runStamp(swPath);
        assert.equal(readPublishedAssets(swPath).length, 8);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

// --- --verify (the Docker image's guard) ------------------------------

/** Runs `--verify` on swPath; returns { code, out } instead of throwing. */
function runVerify(swPath) {
    try {
        return { code: 0, out: execFileSync('node', [SCRIPT, '--verify', swPath], { encoding: 'utf8', stdio: 'pipe' }) };
    } catch (err) {
        return { code: err.status, out: `${err.stdout}${err.stderr}` };
    }
}

test('--verify accepts a stamped worker whose listed files are published', () => {
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        runStamp(swPath);
        assert.deepEqual(runVerify(swPath), { code: 0, out: `stamp-cache-name: ${swPath} is stamped\n` });
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('--verify rejects the unstamped source worker', () => {
    // What a publish that skips the client's pipeline ships: the
    // hand-bumped CACHE_NAME and an empty list.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        writeFileSync(swPath, buildSwSource().replace('ona-plotter-vSEED', 'ona-plotter-v153'));
        const { code, out } = runVerify(swPath);
        assert.equal(code, 1);
        assert.match(out, /unstamped source placeholder ona-plotter-v153/);
        assert.match(out, /lists nothing under _framework\//);
        assert.match(out, /lists nothing under js\//);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('--verify rejects a list naming files the publish lacks', () => {
    // A worker shipped without its files would fail every install.
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        runStamp(swPath);
        rmSync(join(dir, '_framework/dotnet.js'));
        const { code, out } = runVerify(swPath);
        assert.equal(code, 1);
        assert.match(out, /names files that are not published: _framework\/dotnet\.js/);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});

test('--verify rejects a worker without the list declaration', () => {
    const dir = setupTempWwwroot();
    try {
        const swPath = join(dir, 'service-worker.js');
        runStamp(swPath);
        writeFileSync(swPath, readFileSync(swPath, 'utf8').replace(/^const PUBLISHED_ASSETS = .*$/m, ''));
        const { code, out } = runVerify(swPath);
        assert.equal(code, 1);
        assert.match(out, /no PUBLISHED_ASSETS declaration/);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});
