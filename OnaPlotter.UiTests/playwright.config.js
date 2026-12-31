// Playwright config for OnaPlotter UI tests.
// Defaults to the deployed openplotter.local instance. Override the base URL
// with the BASE_URL env var, e.g.:
//   BASE_URL=http://localhost:5282 npm test
//
// The tests accept a self-signed cert on the default https://openplotter.local
// deployment (ignoreHTTPSErrors below).

import { defineConfig, devices } from '@playwright/test';
import { fileURLToPath } from 'node:url';
import { dirname } from 'node:path';
import { STORAGE_STATE_PATH } from './storage-state.js';

const __dirname = dirname(fileURLToPath(import.meta.url));

// OnaPlotter is served as a SignalK webapp under /signalk-onaplotter/ by
// default. Override with BASE_URL=http://localhost:5282 for a local dev
// build, or with the full webapp URL if the webapp name differs.
// Trailing slash matters: relative paths in tests resolve against this.
const BASE_URL = process.env.BASE_URL ?? 'https://openplotter.local/signalk-onaplotter/';

// Recording costs a test half of its CPU time, which CI's WebGL needs.
const RECORD = process.env.CI ? 'off' : 'retain-on-failure';

// A desktop preset without its `screen`, which then follows the viewport. A
// spec that emulates a phone sets the viewport alone, and a touch device with
// a desktop's screen gets the app's large-screen defaults.
export function desktop(name) {
    const { screen: _screen, ...device } = devices[name];
    return device;
}

export default defineConfig({
    testDir: __dirname,
    testMatch: '**/*.spec.js',
    // screenshots.spec.js rewrites the committed App Store images; it
    // runs only through playwright.screenshots.config.js. boot.spec.js
    // has a config of its own as well, playwright.boot.config.js.
    testIgnore: ['**/node_modules/**', '**/screenshots.spec.js', '**/boot.spec.js'],
    timeout: 60_000,
    expect: { timeout: 10_000 },
    // So `--shard` splits the tests and not the files, whose lengths differ by
    // minutes. Tests that need their order say `mode: 'serial'`.
    fullyParallel: true,
    // The `write` specs put one server back as they found it, each under the
    // other's feet if they ran side by side; and pages drawn on the CPU time out.
    workers: 1,
    forbidOnly: !!process.env.CI,
    retries: 0,
    reporter: [['list']],
    // Seeds dismissed first-run hints and, with SK_USER / SK_PASSWORD,
    // a SignalK session; see global-setup.js.
    globalSetup: './global-setup.js',
    use: {
        baseURL: BASE_URL,
        // A page's service worker asks past `page.route` on WebKit, and answers
        // from its cache. The specs about it allow it.
        serviceWorkers: 'block',
        storageState: STORAGE_STATE_PATH,
        trace: RECORD,
        screenshot: 'only-on-failure',
        video: RECORD,
        ignoreHTTPSErrors: true,
    },
    projects: [
        {
            name: 'chromium',
            use: desktop('Desktop Chrome'),
        },
        // WebKit ~= Safari engine. Catches most iOS Safari / macOS Safari
        // rendering differences (backdrop-filter, dvh handling, container
        // query timing) without needing a real iPad. iOS-specific quirks
        // still need a device pass.
        {
            name: 'webkit',
            use: desktop('Desktop Safari'),
        },
    ],
});
