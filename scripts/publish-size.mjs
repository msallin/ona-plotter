#!/usr/bin/env node
/**
 * Download size of a published bundle, for the bake-off's "publish size
 * delta vs master (brotli)" row: what a cold client fetches, counted as
 * the server sends it. Each file counts at the size of its `.br` sibling
 * when precompress wrote one (scripts/precompress.mjs; deploy/index.js
 * serves those), else at its own size (images and fonts are already
 * compressed). The `.br` and `.gz` siblings themselves are not counted
 * again. Test files never reach a bundle, so nothing else is excluded.
 *
 *   node scripts/publish-size.mjs deploy/publish/wwwroot [other/wwwroot]
 *
 * Prints the total and the split by area (_framework, js, css, other) in
 * KiB; with a second bundle, the delta of the first against it.
 * Example: _framework/dotnet.native.wasm (5.1 MB) with a 1.2 MB .br ->
 * counts 1.2 MB under _framework.
 */

import { readdirSync, statSync, existsSync } from 'node:fs';
import { join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

/** Every file under `dir`, as paths relative to it with '/' separators. */
export function listFiles(dir) {
    const out = [];
    const walk = (d) => {
        for (const name of readdirSync(d)) {
            const full = join(d, name);
            if (statSync(full).isDirectory()) walk(full);
            else out.push(relative(dir, full).split(sep).join('/'));
        }
    };
    walk(dir);
    return out.sort();
}

/** Area a bundle path counts under. "_framework/x.wasm" -> "_framework". */
export function areaOf(path) {
    const top = path.split('/')[0];
    return ['_framework', 'js', 'css'].includes(top) ? top : 'other';
}

/** Bytes sent per area and in total. `sizeOf(path)` is a file's size;
 *  `files` lists every path in the bundle. */
export function downloadSize(files, sizeOf) {
    const present = new Set(files);
    const areas = { _framework: 0, js: 0, css: 0, other: 0 };
    for (const f of files) {
        if (f.endsWith('.br') || f.endsWith('.gz')) continue;
        const br = `${f}.br`;
        areas[areaOf(f)] += present.has(br) ? sizeOf(br) : sizeOf(f);
    }
    const total = Object.values(areas).reduce((a, b) => a + b, 0);
    return { total, areas };
}

function measure(dir) {
    const root = resolve(dir);
    if (!existsSync(root)) throw new Error(`no bundle at ${root}`);
    return downloadSize(listFiles(root), (p) => statSync(join(root, p)).size);
}

const kib = (bytes) => `${(bytes / 1024).toFixed(0)} KiB`;

if (resolve(process.argv[1] ?? '') === fileURLToPath(import.meta.url)) {
    const [a, b] = process.argv.slice(2);
    if (!a) {
        process.stderr.write('usage: node scripts/publish-size.mjs <wwwroot> [<baseline wwwroot>]\n');
        process.exit(2);
    }
    const first = measure(a);
    const line = (name, s) => `${name}: ${kib(s.total)} (${Object.entries(s.areas).map(([k, v]) => `${k} ${kib(v)}`).join(', ')})`;
    process.stdout.write(`${line(a, first)}\n`);
    if (b) {
        const base = measure(b);
        process.stdout.write(`${line(b, base)}\ndelta: ${kib(first.total - base.total)}\n`);
    }
}
