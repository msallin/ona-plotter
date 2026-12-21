// Shared CLI entry check for the Release build helpers in scripts/: they
// export their functions for tests and run their command line only when
// node was started with the script itself.
//
// The check compares real paths. Node resolves symlinks in the module's
// own URL but leaves process.argv[1] as typed, so a symlinked checkout or
// script path (or another spelling of the same path) would otherwise fail
// the comparison and the helper would exit 0 having done nothing:
//   argv[1]   /work/link/scripts/stamp-cache-name.mjs   (link -> /repo)
//   module    file:///repo/scripts/stamp-cache-name.mjs
//   -> both real paths are /repo/scripts/stamp-cache-name.mjs: entry point

import { realpathSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

/** True when node was started with the module at moduleUrl (pass
 *  `import.meta.url`); argv1 defaults to the script node was given. */
export function isEntryPoint(moduleUrl, argv1 = process.argv[1]) {
    if (!argv1) return false;
    return realpathSync(argv1) === realpathSync(fileURLToPath(moduleUrl));
}
