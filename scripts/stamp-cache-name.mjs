#!/usr/bin/env node
//
// Writes the published precache list into the service worker and stamps
// its CACHE_NAME with a CONTENT-based identifier derived from every
// precached file + the service worker source itself.
//
// The precache list (PUBLISHED_ASSETS) names every file the browser
// loads at runtime from _framework/ (the .NET runtime and assemblies,
// whose fingerprinted names change with each C# build) and js/ (every
// module, including the content-hashed bundles bundle-interop.mjs
// writes). The service worker's install precaches them next to its
// hand-written APP_SHELL entries, so the new cache is complete before
// activate deletes the previous one: an update installed online still
// boots offline into every page, the Map page included.
//
// The stamp changes exactly when a precached file or the service worker
// changes, and re-stamping the same output yields the same name. In
// practice every Release build changes it: the app assembly
// (_framework/OnaPlotter.<fingerprint>.wasm) and js/version.g.js carry
// the commit and build minute. That costs one install per deploy: it
// copies the fingerprinted files the previous cache already holds,
// fetches only the rest and fills the new cache before activate drops
// the old one, so no request meets an emptied cache.
//
// Invoked from the StampPublishedServiceWorker target
// (OnaPlotter/OnaPlotter.PublishAssets.targets) on Release publish,
// after the JS / CSS minify and the interop bundle:
//
//   node stamp-cache-name.mjs <path-to-service-worker.js>
//
// and by the Dockerfile on the image's published worker, which fails
// the image build unless the worker carries a stamp and a precache list
// whose files are all there:
//
//   node stamp-cache-name.mjs --verify <path-to-service-worker.js>
//
// Patches in place. Idempotent: re-running on the already-stamped
// file rewrites the same list and the same CACHE_NAME. Fails non-zero
// if the CACHE_NAME or PUBLISHED_ASSETS line is missing, wwwroot has
// no _framework/ or js/ directory, or an APP_SHELL entry is not in the
// publish - each would ship a worker that cannot boot offline after an
// update, or whose install 404s so no update ever activates. It fails
// without the runtime loader too: the app would not start. It also
// fails when the content hash cannot be computed (no APP_SHELL entries,
// an unreadable file): a name not derived from the contents, such as
// 'ona-plotter-unknown' on a machine without git, could repeat across
// builds and leave an old cache in place. It also
// fails when wwwroot holds an earlier publish's fingerprinted files, so
// the list names exactly this build's files.
//

import { readFileSync, writeFileSync, existsSync, readdirSync, statSync } from 'node:fs';
import { dirname, join, relative, resolve, sep } from 'node:path';
import { createHash } from 'node:crypto';
import { isEntryPoint } from './cliEntry.mjs';

// Anchor the regex on the CACHE_NAME assignment to avoid catching
// the TILE_CACHE_NAME (which has its own lifecycle) or any incidental
// "ona-plotter-..." substring elsewhere in the file.
const cachePattern = /(const CACHE_NAME = ')ona-plotter-[\w-]+(')/;

// The one-line list the service worker source declares empty and the
// publish fills in. Matches both shapes:
//   const PUBLISHED_ASSETS = [];
//   const PUBLISHED_ASSETS = ["_framework/dotnet.js","js/deadman.js"];
const assetsPattern = /^const PUBLISHED_ASSETS = \[.*\];$/m;

/**
 * wwwroot directories whose every file the browser may load at runtime.
 * A file any other build step adds under these (a second hashed bundle
 * such as js/glInterop.<HASH>.js, a new C#-imported module) is
 * precached without touching this script or the service worker.
 */
export const PRECACHED_DIRS = ['_framework', 'js'];

/** Publish siblings the browser never asks for: precompressed copies
 *  (the server negotiates them under the original URL) and source maps. */
const NOT_LOADED = /\.(br|gz|map)$/;

/** The runtime loader, which _framework/blazor.webassembly.js imports by
 *  this very name: index.html has no import map to lead it to a
 *  fingerprinted one (dotnet.q22suwrh1j.js). */
const RUNTIME_LOADER = '_framework/dotnet.js';

// A content-fingerprinted file name and the asset it is a version of:
// the SDK's 10-char base36 fingerprint or a bundle's 8-char esbuild hash.
//   "_framework/OnaPlotter.fs8ygj2sr2.wasm" -> "_framework/OnaPlotter.wasm"
//   "js/glInterop.7HD2KQ1M.js"              -> "js/glInterop.js"
//   "_framework/blazor.webassembly.js"      -> (not fingerprinted)
const FINGERPRINTED = /^(.+)\.(?:[a-z0-9]{10}|[A-Z0-9]{8})(\.[a-z]+)$/;

function* walk(dir) {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = join(dir, entry.name);
        if (entry.isDirectory()) yield* walk(full);
        else if (entry.isFile()) yield full;
    }
}

/**
 * Paths relative to wwwroot, '/'-separated and sorted, of every file
 * under PRECACHED_DIRS that the browser loads. Throws when a directory
 * is missing: a publish without it is not one the worker can boot.
 * Throws when RUNTIME_LOADER is missing: the app would not start.
 * Throws when two fingerprinted versions of one asset are present: the
 * folder holds an earlier publish's files, which must not be precached
 * (or deployed). Every Release build changes the app assembly's
 * fingerprint (BuildInfo carries the build minute), so the files of any
 * two builds collide at least on _framework/OnaPlotter.<fp>.wasm.
 *   wwwroot/_framework/dotnet.js             -> "_framework/dotnet.js"
 *   wwwroot/js/glInterop.7HD2KQ1M.js         -> "js/glInterop.7HD2KQ1M.js"
 *   wwwroot/js/platform/viewport.js          -> "js/platform/viewport.js"
 *   wwwroot/js/deadman.js.br                 -> (skipped)
 */
export function publishedAssets(wwwroot) {
    const assets = [];
    for (const name of PRECACHED_DIRS) {
        const dir = join(wwwroot, name);
        if (!existsSync(dir) || !statSync(dir).isDirectory()) {
            throw new Error(`no ${name}/ directory in ${wwwroot}`);
        }
        for (const file of walk(dir)) {
            if (!NOT_LOADED.test(file)) assets.push(relative(wwwroot, file).split(sep).join('/'));
        }
    }
    if (!assets.includes(RUNTIME_LOADER)) {
        throw new Error(`no ${RUNTIME_LOADER} in ${wwwroot}; the app could not start. ` +
                        'Does the build fingerprint it (OverrideHtmlAssetPlaceholders)?');
    }
    assets.sort();
    const versions = new Map();
    for (const rel of assets) {
        const m = FINGERPRINTED.exec(rel);
        if (m) versions.set(m[1] + m[2], [...(versions.get(m[1] + m[2]) ?? []), rel]);
    }
    const stale = [...versions.values()].filter((files) => files.length > 1);
    if (stale.length > 0) {
        throw new Error(`${wwwroot} holds files of more than one publish (${stale.map((f) => f.join(' + ')).join('; ')}); ` +
                        'publish into an empty folder');
    }
    return assets;
}

/**
 * Writes the precache list into the service worker source and stamps
 * CACHE_NAME from it. Returns the stamped CACHE_NAME.
 */
export function stampServiceWorker(swPath) {
    const src = readFileSync(swPath, 'utf8');
    if (!cachePattern.test(src)) {
        throw new Error(`no 'const CACHE_NAME = "ona-plotter-..."' line found in ${swPath}. ` +
                        'Did the assignment shape change?');
    }
    if (!assetsPattern.test(src)) {
        throw new Error(`no one-line 'const PUBLISHED_ASSETS = [...];' found in ${swPath}. ` +
                        'Did the declaration shape change?');
    }
    const wwwroot = dirname(swPath);
    const assets = publishedAssets(wwwroot);
    // A function replacement, so a '$' in a file name is not read as a
    // replacement pattern.
    const listed = src.replace(assetsPattern, () => `const PUBLISHED_ASSETS = ${JSON.stringify(assets)};`);
    const missing = appShellLiterals(listed).filter((rel) => !existsSync(resolve(wwwroot, rel)));
    if (missing.length > 0) {
        throw new Error(`APP_SHELL names files the publish lacks (${missing.join(', ')}); ` +
                        'the worker\'s install would fail on them and no update would activate');
    }

    const cacheName = `ona-plotter-${computeShellContentHash(listed, wwwroot, assets)}`;
    writeFileSync(swPath, listed.replace(cachePattern, `$1${cacheName}$2`));
    return cacheName;
}

/**
 * Compute a 12-hex-char fingerprint over the SW source + every
 * precached file's contents. Throws when it cannot.
 *
 * The hash deliberately includes:
 *   * The SW source itself, with the precache list written in (so a
 *     change to the SW logic - new fetch rule, changed cache strategy -
 *     bumps the cache even if no precached file changed).
 *   * Each precached file's RELATIVE PATH followed by its contents
 *     (so renaming an entry without changing the bytes still bumps;
 *     and the boundary between adjacent files can't be ambiguous in
 *     the resulting digest).
 *
 * The hash deliberately EXCLUDES:
 *   * The build timestamp / commit hash - including them would make
 *     the stamp churn on every build even when nothing loaded changed.
 *   * The CACHE_NAME value itself in the SW source. We replace
 *     it with a fixed sentinel before hashing so re-stamping an
 *     already-stamped file is idempotent (otherwise the SW
 *     source bytes differ between deploys solely because of the
 *     previous stamp's output, and the hash would never stabilise).
 */
function computeShellContentHash(swSource, wwwroot, assets) {
    const paths = new Set([...extractAppShellPaths(swSource), ...assets]);
    const h = createHash('sha256');

    // Iterate in sorted order so the digest is stable across
    // OS / filesystem listing differences.
    for (const rel of [...paths].sort()) {
        h.update(`PATH:${rel}\n`);
        h.update(readFileSync(resolve(wwwroot, rel)));
        h.update('\n');
    }
    // SW source: a behaviour change here should always bump
    // the cache even if all precached file bytes are identical.
    // Normalise the CACHE_NAME literal to a fixed sentinel
    // before hashing so the input is the same whether we're
    // hashing pristine source or a previously-stamped output.
    const normalised = swSource.replace(
        cachePattern, '$1ona-plotter-NORMALISED$2');
    h.update('PATH:service-worker.js\n');
    h.update(normalised);
    return h.digest('hex').slice(0, 12);
}

/**
 * The relative paths of the hand-written APP_SHELL entries, in the
 * `new URL('relative/path', SCOPE)` shape:
 *   new URL('css/app.css', SCOPE).toString()  -> "css/app.css"
 * `new URL(rel, SCOPE)` over PUBLISHED_ASSETS has no quoted literal
 * and is covered by the asset list instead.
 */
function appShellLiterals(swSource) {
    return [...swSource.matchAll(/new URL\(\s*['"]([^'"]+)['"]\s*,\s*SCOPE\s*\)/g)].map((m) => m[1]);
}

/**
 * Every path APP_SHELL declares: the literal entries plus
 * 'index.html' for the bare `SCOPE` first entry (the page document).
 *
 * Returns a Set so duplicates collapse. Throws on no matches rather
 * than silently hashing an empty shell.
 */
function extractAppShellPaths(swSource) {
    const paths = new Set(appShellLiterals(swSource));
    if (paths.size === 0) {
        throw new Error('no APP_SHELL `new URL(\'...\', SCOPE)` entries found');
    }
    // SCOPE itself is the first APP_SHELL entry and represents
    // the page document. Mirror that explicitly so a change to
    // index.html bumps the cache even though it isn't a `new URL`
    // entry.
    paths.add('index.html');
    return paths;
}

/**
 * Why the worker at swPath is not a stamped Release worker, or an empty
 * list when it is: a CACHE_NAME other than the source's placeholder
 * 'ona-plotter-dev', and a precache list naming the runtime and the
 * js/ modules, every one present next to the worker.
 */
export function verifyServiceWorker(swPath) {
    const src = readFileSync(swPath, 'utf8');
    const problems = [];
    const cacheName = src.match(/const CACHE_NAME = '(ona-plotter-[\w-]+)'/)?.[1];
    if (!cacheName) problems.push('no CACHE_NAME assignment');
    else if (cacheName === 'ona-plotter-dev') problems.push(`CACHE_NAME is the unstamped source placeholder ${cacheName}`);
    else if (!/^ona-plotter-[0-9a-f]{12}$/.test(cacheName)) problems.push(`CACHE_NAME ${cacheName} is not a content stamp`);
    const listed = src.match(assetsPattern)?.[0];
    if (!listed) {
        problems.push('no PUBLISHED_ASSETS declaration');
        return problems;
    }
    const assets = JSON.parse(listed.slice(listed.indexOf('['), -1));
    for (const name of PRECACHED_DIRS) {
        if (!assets.some((rel) => rel.startsWith(`${name}/`))) problems.push(`PUBLISHED_ASSETS lists nothing under ${name}/`);
    }
    if (!assets.includes(RUNTIME_LOADER)) problems.push(`PUBLISHED_ASSETS lacks the runtime loader ${RUNTIME_LOADER}`);
    const wwwroot = dirname(swPath);
    const absent = assets.filter((rel) => !existsSync(join(wwwroot, rel)));
    if (absent.length > 0) problems.push(`PUBLISHED_ASSETS names files that are not published: ${absent.join(', ')}`);
    return problems;
}

const isMain = isEntryPoint(import.meta.url);
if (isMain && process.argv[2] === '--verify') {
    const swPath = process.argv[3];
    if (!swPath) {
        console.error('usage: stamp-cache-name.mjs --verify <path-to-service-worker.js>');
        process.exit(2);
    }
    const problems = verifyServiceWorker(swPath);
    if (problems.length > 0) {
        console.error(`stamp-cache-name: ${swPath} is not a stamped Release worker:\n  ${problems.join('\n  ')}`);
        process.exit(1);
    }
    console.log(`stamp-cache-name: ${swPath} is stamped`);
} else if (isMain) {
    const [, , swPath, ...extra] = process.argv;
    if (!swPath || extra.length > 0) {
        console.error('usage: stamp-cache-name.mjs <path-to-service-worker.js>');
        console.error('       stamp-cache-name.mjs --verify <path-to-service-worker.js>');
        process.exit(2);
    }
    try {
        const cacheName = stampServiceWorker(swPath);
        console.log(`stamp-cache-name: CACHE_NAME = ${cacheName} in ${swPath}`);
    } catch (err) {
        console.error(`stamp-cache-name: ${err.message}`);
        process.exit(1);
    }
}
