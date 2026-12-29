// The storage state global-setup.js writes: its path, which
// playwright.config.js reads, and the entries a spec with a state of its own
// needs too.

import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const __dirname = dirname(fileURLToPath(import.meta.url));

export const STORAGE_STATE_PATH = join(__dirname, '.auth', 'storage-state.json');

/** localStorage entries: the first-run hints, dismissed as FirstRunCards
 * stores them. */
export const DISMISSED_HINTS = [
    { name: 'ona.hints.welcome.v1.dismissed', value: '1' },
    { name: 'ona.hints.mapLongPress.v1.dismissed', value: '1' },
];
