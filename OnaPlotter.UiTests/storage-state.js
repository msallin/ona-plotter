// The browser storage a test starts from: the file global-setup.js writes and
// playwright.config.js reads, and its entries, for a test with a state of its
// own.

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

/** SignalK tokens in the dev stack live 1 d; stay well inside that. */
const TOKEN_LIFETIME_MS = 12 * 60 * 60 * 1000;

/** The localStorage entry TokenStore writes after a "Remember me" login at
 * `skUrl`. The app ignores it when its server is another one. */
export function sessionEntry(skUrl, token) {
    // The server as the app writes it: always with its port.
    const { protocol, hostname, port } = new URL(skUrl);
    const server = `${protocol}//${hostname}:${port || (protocol === 'https:' ? 443 : 80)}`;
    const expiresAt = new Date(Date.now() + TOKEN_LIFETIME_MS).toISOString();
    return { name: 'ona.auth.login.v2', value: `${server} ${expiresAt} ${token}` };
}

/** A storage state with these localStorage `entries` for the app at `baseURL`. */
export const storageStateOf = (baseURL, entries) =>
    ({ cookies: [], origins: [{ origin: new URL(baseURL).origin, localStorage: entries }] });
