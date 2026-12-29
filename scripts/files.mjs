// The build scripts' walk over a directory tree.

import { readdirSync } from 'node:fs';
import { join } from 'node:path';

/**
 * Every file under dir, recursively, as paths relative to dir with '/'.
 * A file or directory whose name `skip` accepts is left out.
 *   <dir>/gl/glInterop.js  -> "gl/glInterop.js"
 */
export function filesUnder(dir, skip = () => false) {
    return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
        if (skip(entry.name)) return [];
        if (entry.isDirectory()) return filesUnder(join(dir, entry.name), skip).map((rel) => `${entry.name}/${rel}`);
        return entry.isFile() ? [entry.name] : [];
    });
}
