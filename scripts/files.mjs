// The build scripts' walk over a directory tree.

import { readdirSync } from 'node:fs';
import { join } from 'node:path';

/**
 * Every file under dir, recursively, as paths relative to dir with '/'.
 * A file or directory whose name `skip` accepts is left out.
 *   <dir>/gl/glInterop.js  -> "gl/glInterop.js"
 * Throws on a link or a special file: left out, it would be missing from
 * the bundle, the precache list or the compressed files without a word.
 */
export function filesUnder(dir, skip = () => false) {
    return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
        if (skip(entry.name)) return [];
        if (entry.isDirectory()) return filesUnder(join(dir, entry.name), skip).map((rel) => `${entry.name}/${rel}`);
        if (!entry.isFile()) throw new Error(`${join(dir, entry.name)} is neither a file nor a directory`);
        return [entry.name];
    });
}
