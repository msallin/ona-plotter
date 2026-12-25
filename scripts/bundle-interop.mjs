#!/usr/bin/env node
//
// Bundles the interop entry module and every module it statically imports
// into one minified, content-hashed ES module for the Release publish, and
// replaces the published entry with a re-export of its bundle. A cold boot
// then loads two scripts instead of dozens, each of which would otherwise
// be a fetch of its own through the service worker.
//
//   node bundle-interop.mjs <source-js-dir> <published-js-dir>
//
// Example output in <published-js-dir>:
//   glInterop.7HD2KQ1M.js        the renderer's bundle (immutable: the hash names it)
//   gl/glInterop.js              const bundle = await import('../glInterop.7HD2KQ1M.js' + <hash of its own URL>);
//                                export const { connect, draw, ... } = bundle;
//
// After a failed import the next map imports the entry again as
// glInterop.js#1 (ModuleImport.cs). A browser keeps a failed import failed
// for its URL, so the entry hands its fragment on to the bundle: a plain
// re-export would get the bundle's failure again.
//
// Bundles are emitted flat in js/ ("<name>.<HASH>.js") so the service
// worker's JS_BUNDLE route serves every one of them as immutable. C#
// keeps importing the entry path in Debug (unbundled sources) and
// Release (the re-export), so both get one module instance.
// The bundle is built from the SOURCE tree: a published copy may
// already be a re-export from a previous publish into the same folder.
//
// The published copies of the modules a bundle inlines are deleted, so
// they are neither precompressed nor precached nor shipped. A module
// stays when anything that is still loaded on its own needs it: C#
// imports it (csharpModuleImports), index.html loads it
// (htmlModuleRefs), or a published module outside the bundles imports
// it, directly or through others. The publish fails when a published
// module or index.html still names a deleted one. Such a module, imported
// by both sides, runs as two copies: one inlined in the bundle, one at its
// js/ URL. It must keep no state of its own, and a module with
// state stays on one side. scripts/__tests__/bundle-interop.test.mjs
// fails when a shared module holds state.

import { build } from 'esbuild';
import { existsSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { basename, join, posix, relative, resolve, sep } from 'node:path';
import { isEntryPoint } from './cliEntry.mjs';

// Entry paths relative to the js/ directory.
export const ENTRIES = ['gl/glInterop.js'];

// Earlier bundles in the publish folder: "<name>.<HASH>.js", flat.
export const HASHED_BUNDLE = /^[\w-]+\.[A-Z0-9]{8}\.js$/;

/** Every file under dir, recursively, as paths relative to dir with '/'. */
function filesUnder(dir, skip = () => false, base = dir) {
    const out = [];
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
        if (skip(entry.name)) continue;
        const path = join(dir, entry.name);
        if (entry.isDirectory()) out.push(...filesUnder(path, skip, base));
        else if (entry.isFile()) out.push(relative(base, path).split(sep).join('/'));
    }
    return out;
}

/**
 * The js/ modules the app's C# (.cs, .razor under appDir) imports, from
 * their string literals, relative to js/ and sorted.
 *   ModulePath = "./js/hudLayout.js";  -> "hudLayout.js"
 *   "js/gl/glInterop.js"               -> "gl/glInterop.js"
 */
export function csharpModuleImports(appDir) {
    const found = new Set();
    const skip = (name) => ['bin', 'obj', 'wwwroot', 'node_modules'].includes(name);
    for (const file of filesUnder(appDir, skip)) {
        if (!/\.(cs|razor)$/.test(file)) continue;
        for (const m of readFileSync(join(appDir, file), 'utf8').matchAll(/"(?:\.\/)?js\/([\w./-]+\.js)"/g)) found.add(m[1]);
    }
    return [...found].sort();
}

/**
 * The js/ files an HTML page loads by path (script src, modulepreload,
 * any src or href), relative to js/ and sorted.
 *   <script src="js/errorRelayBoot.js">               -> "errorRelayBoot.js"
 *   <link rel="modulepreload" href="js/keyValueStore.js" /> -> "keyValueStore.js"
 */
export function htmlModuleRefs(html) {
    const found = new Set();
    for (const m of html.matchAll(/\b(?:src|href)\s*=\s*["'](?:\.\/|\/)?js\/([\w./-]+\.js)["']/g)) found.add(m[1]);
    return [...found].sort();
}

/** The js/ modules loaded on their own, not through a bundle: those the
 *  app's C# imports and those its wwwroot/index.html loads. */
export function separateModules(appDir) {
    const html = readFileSync(join(appDir, 'wwwroot', 'index.html'), 'utf8');
    return [...new Set([...csharpModuleImports(appDir), ...htmlModuleRefs(html)])].sort();
}

/** The .js files (relative to jsDir) in the static import graph of
 *  `roots`, the roots included. */
export async function importGraph(jsDir, roots) {
    if (roots.length === 0) return new Set();
    const { metafile } = await build({
        entryPoints: roots.map((r) => join(jsDir, r)),
        bundle: true,
        format: 'esm',
        write: false,
        metafile: true,
        outdir: join(jsDir, 'unused-out'),
        logLevel: 'silent',
    });
    return new Set(Object.keys(metafile.inputs).map((p) => relative(jsDir, resolve(p)).split(sep).join('/')));
}

/**
 * Builds the bundles of `entries` (paths relative to the js/ folders)
 * into outJsDir, rewrites each published entry as the re-export of its
 * bundle and deletes the published copies of the modules the bundles
 * inline, except those `keep` (the modules loaded on their own, relative
 * to js/) or a remaining published module needs. Throws when a remaining
 * published module, or the published index.html beside js/, still names a
 * deleted module. Returns { entry: bundleFileName }.
 */
export async function bundleInterop(srcJsDir, outJsDir, entries = ENTRIES,
                                    keep = separateModules(join(srcJsDir, '..', '..'))) {
    const names = new Set(entries.map((e) => basename(e, '.js')));
    for (const name of readdirSync(outJsDir)) {
        if (HASHED_BUNDLE.test(name) && names.has(name.split('.')[0])) rmSync(join(outJsDir, name));
    }
    const result = await build({
        entryPoints: entries.map((e) => join(srcJsDir, e)),
        bundle: true,
        format: 'esm',
        minify: true,
        entryNames: '[name].[hash]',
        outdir: outJsDir,
        metafile: true,
        legalComments: 'none',
        logLevel: 'warning',
    });
    const bundles = {};
    for (const [file, output] of Object.entries(result.metafile.outputs)) {
        if (!output.entryPoint) continue;
        const entry = entries.find((e) => output.entryPoint.endsWith(e));
        if (entry) bundles[entry] = { file: basename(file), exports: output.exports };
    }
    for (const entry of entries) {
        const { file: bundle, exports } = bundles[entry] ?? {};
        if (!bundle || !HASHED_BUNDLE.test(bundle)) throw new Error(`bundle-interop: esbuild produced no hashed bundle for ${entry}`);
        const up = posix.relative(posix.dirname(entry), '.') || '.';
        writeFileSync(join(outJsDir, entry),
            `const bundle = await import('${up}/${bundle}' + new URL(import.meta.url).hash);\n`
            + `export const { ${exports.join(', ')} } = bundle;\n`);
    }

    // What the bundles inline, and what is still loaded on its own.
    const inlined = new Set(Object.keys(result.metafile.inputs)
        .map((p) => relative(srcJsDir, resolve(p)).split(sep).join('/'))
        .filter((m) => !entries.includes(m)));
    const loose = filesUnder(outJsDir).filter((f) => f.endsWith('.js') && !HASHED_BUNDLE.test(f)
        && !entries.includes(f) && (!inlined.has(f) || keep.includes(f)));
    const needed = await importGraph(outJsDir, loose);
    const deleted = [...inlined].filter((m) => !needed.has(m));
    for (const module of deleted) {
        for (const suffix of ['', '.br', '.gz']) rmSync(join(outJsDir, module + suffix), { force: true });
    }
    checkNothingNamesDeleted(outJsDir, [...loose, ...entries], deleted);
    return Object.fromEntries(entries.map((e) => [e, bundles[e].file]));
}

// The safety net under `keep`: a published file that names a deleted
// module would fail on the helm's device, not here. Static and literal
// dynamic imports already keep their target (importGraph); this catches
// the rest: a path index.html loads, or a relative path a published
// module spells as a string ('./x.js' built into a URL, say). The
// bundles are not read: their inlined code's paths are relative to
// modules that no longer exist on their own.
//   index.html: <script src="js/gl/a.js">        (gl/a.js deleted) -> throws
//   loose.js:   new URL('./gl/a.js', import.meta.url)               -> throws
function checkNothingNamesDeleted(outJsDir, published, deleted) {
    const gone = new Set(deleted);
    const named = [];
    const index = join(outJsDir, '..', 'index.html');
    if (existsSync(index)) {
        for (const m of htmlModuleRefs(readFileSync(index, 'utf8'))) if (gone.has(m)) named.push(`index.html -> ${m}`);
    }
    for (const file of published) {
        const text = readFileSync(join(outJsDir, file), 'utf8');
        for (const [, spec] of text.matchAll(/["'`](\.\.?\/[\w./-]+\.js)["'`]/g)) {
            const target = posix.normalize(posix.join(posix.dirname(file), spec));
            if (gone.has(target)) named.push(`${file} -> ${target}`);
        }
    }
    if (named.length > 0) throw new Error(`bundle-interop: published files name deleted modules: ${named.join(', ')}`);
}

if (isEntryPoint(import.meta.url)) {
    const [, , srcJsDir, outJsDir] = process.argv;
    if (!srcJsDir || !outJsDir) {
        console.error('usage: bundle-interop.mjs <source-js-dir> <published-js-dir>');
        process.exit(2);
    }
    const bundles = await bundleInterop(srcJsDir, outJsDir);
    for (const [entry, bundle] of Object.entries(bundles)) console.log(`bundle-interop: ${entry} -> ${bundle}`);
}

