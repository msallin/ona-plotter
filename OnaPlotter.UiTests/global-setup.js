// Writes the browser storage state every test starts from:
//   - the first-run hints (welcome card, long-press coachmark) marked
//     dismissed, as FirstRunCards stores them, so no overlay appears
//     late and swallows clicks on a slow runner;
//   - when SK_USER and SK_PASSWORD are set, a SignalK session in the
//     localStorage key TokenStore writes after a "Remember me" login. It
//     counts for the server at SK_URL only: the address the app itself uses.
//     Without it a server with security on answers every write the
//     tests trigger (MOB, waypoint moves, notifications) with 401.
//     SK_URL defaults to http://localhost:3000 (scripts/dev-sk.sh).

import { mkdir, writeFile } from 'node:fs/promises';
import { dirname } from 'node:path';
import { DISMISSED_HINTS, STORAGE_STATE_PATH } from './storage-state.js';

/** SignalK tokens in the dev stack live 1 d; stay well inside that. */
const TOKEN_LIFETIME_MS = 12 * 60 * 60 * 1000;

async function loginEntries() {
    const user = process.env.SK_USER;
    const password = process.env.SK_PASSWORD;
    if (!user || !password) return [];

    const skUrl = process.env.SK_URL ?? 'http://localhost:3000';
    const response = await fetch(new URL('/signalk/v1/auth/login', skUrl), {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ username: user, password }),
    });
    if (!response.ok) {
        throw new Error(`SignalK login at ${skUrl} failed: HTTP ${response.status}`);
    }
    const { token } = await response.json();
    if (!token) throw new Error(`SignalK login at ${skUrl} returned no token`);
    const expiresAt = new Date(Date.now() + TOKEN_LIFETIME_MS).toISOString();
    // The server as the app writes it: always with its port.
    const { protocol, hostname, port } = new URL(skUrl);
    const server = `${protocol}//${hostname}:${port || (protocol === 'https:' ? 443 : 80)}`;
    // The app ignores it when its server is another one: a run without a login.
    console.log(`Tests are logged in as ${user} at ${server}`);
    return [{ name: 'ona.auth.login.v2', value: `${server} ${expiresAt} ${token}` }];
}

export default async function globalSetup(config) {
    const baseURL = config.projects[0]?.use?.baseURL;
    if (!baseURL) throw new Error('globalSetup needs use.baseURL to know the app origin');

    await mkdir(dirname(STORAGE_STATE_PATH), { recursive: true });
    await writeFile(STORAGE_STATE_PATH, JSON.stringify({
        cookies: [],
        origins: [{
            origin: new URL(baseURL).origin,
            localStorage: [...DISMISSED_HINTS, ...await loginEntries()],
        }],
    }, null, 2));
}
