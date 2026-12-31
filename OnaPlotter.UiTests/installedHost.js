// The link of installed.spec.js to the Signal K server, which a test can cut.

import net from 'node:net';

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
