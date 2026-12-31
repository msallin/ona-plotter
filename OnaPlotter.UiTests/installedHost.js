// The two hosts of the specs about the npm package (installed.spec.js,
// boot.spec.js): a folder served as the webapp, and a link to a Signal K
// server that a test can cut.

import { createReadStream } from 'node:fs';
import { stat } from 'node:fs/promises';
import http from 'node:http';
import net from 'node:net';
import { extname, join } from 'node:path';

/** The path the package is served under, by its name. */
const WEBAPP_PATH = '/signalk-onaplotter/';

/** What the browser insists on: modules and the runtime start with no other type. */
const CONTENT_TYPES = {
    '.css': 'text/css', '.html': 'text/html', '.js': 'text/javascript', '.json': 'application/json', '.wasm': 'application/wasm',
};

/** Serves `folder` under WEBAPP_PATH on a free port, each file under its own
 *  name alone. Resolves to the app's `url` and `close()`. */
export async function startWebappHost(folder) {
    const server = http.createServer(async (request, response) => {
        // A URL has no "..": the parser took them away.
        const { pathname } = new URL(request.url, 'http://localhost');
        const file = join(folder, pathname.slice(WEBAPP_PATH.length) || 'index.html');
        const isThere = pathname.startsWith(WEBAPP_PATH) && await stat(file).then((s) => s.isFile(), () => false);
        if (!isThere) return response.writeHead(404).end();
        response.writeHead(200, { 'content-type': CONTENT_TYPES[extname(file)] ?? 'application/octet-stream' });
        createReadStream(file).pipe(response);
    });
    const port = await listen(server);
    return {
        url: `http://localhost:${port}${WEBAPP_PATH}`,
        close() {
            server.closeAllConnections();
            server.close();
        },
    };
}

/**
 * Starts a TCP proxy to the server of `target`, a URL. Its own `url`, the same
 * path on a free port of localhost, is one a browser allows a service worker.
 * `cut()` breaks every connection and each new one, until `mend()`.
 */
export async function startLink(target) {
    const { hostname, port: targetPort, pathname } = new URL(target);
    const sockets = new Set();
    let isCut = false;
    const breakAll = () => { for (const socket of sockets) socket.destroy(); };
    const server = net.createServer((browser) => {
        if (isCut) return browser.destroy();
        const upstream = net.connect(Number(targetPort || 80), hostname);
        for (const [socket, other] of [[browser, upstream], [upstream, browser]]) {
            sockets.add(socket);
            socket.pipe(other);
            socket.on('error', () => { /* 'close' follows */ });
            socket.on('close', () => {
                sockets.delete(socket);
                other.destroy();
            });
        }
    });
    const port = await listen(server);
    return {
        url: `http://localhost:${port}${pathname}`,
        cut() {
            isCut = true;
            breakAll();
        },
        mend() { isCut = false; },
        close() {
            server.close();
            breakAll();
        },
    };
}

/** Resolves to the free port `server` listens on. */
async function listen(server) {
    await new Promise((listening) => { server.listen(0, listening); });
    return server.address().port;
}
