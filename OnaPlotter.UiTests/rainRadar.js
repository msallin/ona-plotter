// RainViewer's index with one picture of ten minutes ago, for the specs that
// serve its tiles (tilecache.rainviewer.com) themselves.

import { CORS_HEADERS } from './helpers.js';

export const serveRainRadarIndex = (page) => page.route(/api\.rainviewer\.com\//, (route) => route.fulfill({
    status: 200,
    headers: CORS_HEADERS,
    json: {
        host: 'https://tilecache.rainviewer.com',
        radar: { past: [{ time: Math.floor(Date.now() / 1000) - 600, path: '/v2/radar/test' }] },
    },
}));
