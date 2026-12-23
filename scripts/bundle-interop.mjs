#!/usr/bin/env node
//
// Bundles each interop entry module and every module it statically
// imports into one minified, content-hashed ES module for the Release
// publish, and replaces the published entry with a re-export of its
// bundle. A cold boot then loads two scripts per entry instead of
// dozens, each of which would otherwise go through the service worker's
// network-first race.
//
//   node bundle-interop.mjs <source-js-dir> <published-js-dir>
//
// Example output in <published-js-dir>:
//   leafletInterop.5QWJ3KXR.js   the chart's bundle (immutable: the hash names it)
//   leafletInterop.js            export * from './leafletInterop.5QWJ3KXR.js';
//   glInterop.7HD2KQ1M.js        Engine A's bundle, flat in js/ like the other
//   gl/glInterop.js              const bundle = await import('../glInterop.7HD2KQ1M.js' + <hash of its own URL>);
//                                export const { connect, draw, ... } = bundle;
//
// The app falls back to Leaflet when gl/glInterop.js fails to load, and the
// next GL map imports it as glInterop.js#1 (ModuleImport.cs). A browser
// keeps a failed import failed for its URL, so the fragment is handed on to
// the bundle: a plain re-export would get the bundle's failure again.
//
// Bundles are emitted flat in js/ ("<name>.<HASH>.js") so the service
// worker's JS_BUNDLE route serves every one of them as immutable. C#
// keeps importing the entry paths in Debug (unbundled sources) and
// Release (the re-exports), so both get one module instance per entry.
// The bundles are built from the SOURCE tree: a published copy may
// already be a re-export from a previous publish into the same folder.
// The bench scene (leafletBench.js) loads on demand, as its own file
// (LAZY). Modules C# imports on their own (historyMapLayer.js, bench.js,
// platform/*, visibility.js, deadman.js, searchBoxJs.js,
// alarmBannerLayout.js, hudLayout.js, keyValueStore.js, Engine A's
// gl/glKeyboard.js, gl/glPageOverlay.js, gl/glPopup.js,
// gl/glRangeScale.js, gl/glVisibility.js and gl/glEditCursor.js) stay
// separate files, so a module both sides import runs as two copies: one
// inlined here, one at its js/ URL. Such a module must keep no state of
// its own (mapTestHandle.js: the handle lives on window;
// domHooks.leaflet.js: its install guard on L; benchProviders.js: its
// registry on globalThis), and a module with state stays on one side: the
// engines register with the bench through benchProviders.js, so bench.js
// (the runner's state) is never bundled.
// scripts/__tests__/bundleInterop.test.mjs fails when a shared module
// holds state.

import { build } from 'esbuild';
import { readdirSync, rmSync, writeFileSync } from 'node:fs';
import { basename, join, posix } from 'node:path';
import { isEntryPoint } from './cliEntry.mjs';

// Entry paths relative to the js/ directory.
export const ENTRIES = ['leafletInterop.js', 'gl/glInterop.js'];

// The entries that C# asks for again after a failure, under another fragment.
const RETRIED = new Set(['gl/glInterop.js']);

// Modules an entry imports with import() that stay files of their own, so a
// page that never needs them never loads them. Written './<name>.js' in a
// module of js/, which names the same file from the flat bundle.
const LAZY = ['./leafletBench.js'];

// Earlier bundles in the publish folder: "<name>.<HASH>.js", flat.
export const HASHED_BUNDLE = /^[\w-]+\.[A-Z0-9]{8}\.js$/;

/**
 * Builds the bundles of `entries` (paths relative to the js/ folders)
 * into outJsDir and rewrites each published entry as the re-export of
 * its bundle. Returns { entry: bundleFileName }.
 */
export async function bundleInterop(srcJsDir, outJsDir, entries = ENTRIES) {
    const names = new Set(entries.map((e) => basename(e, '.js')));
    for (const name of readdirSync(outJsDir)) {
        if (HASHED_BUNDLE.test(name) && names.has(name.split('.')[0])) rmSync(join(outJsDir, name));
    }
    const result = await build({
        entryPoints: entries.map((e) => join(srcJsDir, e)),
        bundle: true,
        external: LAZY,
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
        writeFileSync(join(outJsDir, entry), RETRIED.has(entry)
            ? `const bundle = await import('${up}/${bundle}' + new URL(import.meta.url).hash);\n`
                + `export const { ${exports.join(', ')} } = bundle;\n`
            : `export * from '${up}/${bundle}';\n`);
    }
    return Object.fromEntries(entries.map((e) => [e, bundles[e].file]));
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

