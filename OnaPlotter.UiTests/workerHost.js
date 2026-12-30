// A server of a spec's own for the repository's service worker, index.html's
// registration of it and the page helpers: no app, no Signal K. For what a
// real connection shows and Playwright's routing bypasses (a hung request, a
// server that is gone). The worker is installed like a published build's, so
// its page comes from the worker's cache.

import { expect } from './fixtures.js';
import { readFileSync } from 'node:fs';
import http from 'node:http';

const read = (name) => readFileSync(new URL(`../OnaPlotter/wwwroot/${name}`, import.meta.url), 'utf8');
const WORKER = read('service-worker.js').replace('const PUBLISHED_ASSETS = [];', "const PUBLISHED_ASSETS = ['app.js'];");
const PAGE_SCRIPT = read('index.html').match(/<script>(?:(?!<\/script>)[\s\S])*serviceWorker\.register[\s\S]*?<\/script>/)[0]
    + `<script>${read('js/pageHelpers.js')}</script>`;

/** Type and body of a file as a host of the app sends it. The worker installs
 *  nothing else (service-worker.js, fetchGood): the page boots the app, the
 *  config is JSON, and no other file is HTML. */
const fileOf = (url) => url === '/service-worker.js' ? ['text/javascript', WORKER]
    : url === '/' ? ['text/html', `<!doctype html><title>chart</title>${PAGE_SCRIPT}<!-- _framework/blazor.webassembly.js -->`]
    : ['application/octet-stream', url === '/appsettings.json' ? '{}' : ''];

/**
 * Starts the host on a free port. `answer(request, response)` sees every
 * request first and returns true when it answered it (or left it hanging);
 * the rest get the worker, the page and the files above. Returns the page's
 * URL and `close()`, which also breaks the connections still open.
 */
export async function startWorkerHost(answer = () => false) {
    const server = http.createServer((request, response) => {
        if (answer(request, response)) return;
        const [type, body] = fileOf(request.url);
        response.setHeader('content-type', type);
        response.end(body);
    });
    await new Promise((listening) => { server.listen(0, listening); });
    return {
        url: `http://localhost:${server.address().port}/`,
        close() {
            server.closeAllConnections();
            server.close();
        },
    };
}

/** Opens url and reloads it once the worker is installed, so the page is
 *  under the worker's control. */
export async function openUnderWorker(page, url) {
    // Playwright turns the HTTP cache off while it routes, and Chromium then
    // shows the worker 'reload' as the cache mode of every request.
    await page.context().unrouteAll();
    await page.goto(url);
    await page.evaluate(() => navigator.serviceWorker.ready);
    await page.reload();
    expect(await page.evaluate(() => navigator.serviceWorker.controller !== null)).toBe(true);
}
