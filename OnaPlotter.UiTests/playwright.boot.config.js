// Playwright config of `npm run test:boot`: starts a staged npm package
// (boot.spec.js) in the browsers of the three engines.

import { defineConfig } from '@playwright/test';
import base, { desktop } from './playwright.config.js';

if (!process.env.WEBAPP) throw new Error("WEBAPP names the package's public folder");

export default defineConfig({
    ...base,
    testMatch: 'boot.spec.js',
    testIgnore: ['**/node_modules/**'],
    projects: [
        ...base.projects,
        { name: 'firefox', use: desktop('Desktop Firefox') },
    ],
});
