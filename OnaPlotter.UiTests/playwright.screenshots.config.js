// Playwright config for `npm run screenshots`: renders the App Store
// screenshots (screenshots.spec.js) at the store's 1280x800 in
// Chromium. Kept apart from playwright.config.js so `npm test` and CI
// never rewrite the committed images.
//   BASE_URL=http://localhost:5282/ npm run screenshots

import { defineConfig } from '@playwright/test';
import base, { desktop } from './playwright.config.js';

export default defineConfig({
    ...base,
    testMatch: 'screenshots.spec.js',
    testIgnore: ['**/node_modules/**'],
    use: { ...base.use, trace: 'off', video: 'off', screenshot: 'off' },
    projects: [
        {
            name: 'chromium',
            use: { ...desktop('Desktop Chrome'), viewport: { width: 1280, height: 800 }, deviceScaleFactor: 1 },
        },
    ],
});
