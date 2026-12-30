// Writes the browser storage state every test starts from:
//   - the first-run hints (welcome card, long-press coachmark) marked
//     dismissed, so no overlay appears late and swallows clicks on a slow
//     runner;
//   - when SK_USER and SK_PASSWORD are set, a session at SK_URL, for the tests
//     that reach the server (README "The server of a test"). Without it a
//     server with security on answers their writes with 401. A `quiet` test
//     gets a session of its own (fixtures.js) and needs no server.

import { mkdir, writeFile } from 'node:fs/promises';
import { dirname } from 'node:path';
import { SK_URL, login } from './serverModes.js';
import { DISMISSED_HINTS, STORAGE_STATE_PATH, sessionEntry, storageStateOf } from './storage-state.js';

export default async function globalSetup(config) {
    const baseURL = config.projects[0]?.use?.baseURL;
    if (!baseURL) throw new Error('globalSetup needs use.baseURL to know the app origin');

    const token = await login();
    if (token) console.log(`Tests are logged in as ${process.env.SK_USER} at ${SK_URL}`);
    const entries = token ? [...DISMISSED_HINTS, sessionEntry(SK_URL, token)] : DISMISSED_HINTS;
    await mkdir(dirname(STORAGE_STATE_PATH), { recursive: true });
    await writeFile(STORAGE_STATE_PATH, JSON.stringify(storageStateOf(baseURL, entries), null, 2));
}
