// The server half of the Signal K webapp. signalk-server serves public/
// at /<package-name>/ itself; this plugin, started after that mount, adds:
//
//   * index.html for a path without a '.', so a client route (/map)
//     survives a reload;
//   * POST /log, the sink of the client's errors: the helm's iPad has no
//     console, the server's log is where they can be read;
//   * the .br / .gz siblings of _framework/, js/ and css/, which
//     express.static does not send. index.html, service-worker.js and
//     appsettings.json change after their publish and are not negotiated.
//
// Express can't remove a route, so routes are registered once per app and
// fall through while the plugin is stopped.

const path = require('path');
const fs = require('fs');

/** Precompressed sibling suffix per Content-Encoding, in preference order. */
const ENCODING_SUFFIX = { br: '.br', gzip: '.gz' };
const ENCODING_PREFERENCE = ['br', 'gzip'];

const CONTENT_TYPES = {
    '.wasm': 'application/wasm',
    '.js': 'text/javascript; charset=utf-8',
    '.mjs': 'text/javascript; charset=utf-8',
    '.json': 'application/json; charset=utf-8',
    '.css': 'text/css; charset=utf-8',
    '.html': 'text/html; charset=utf-8',
};

/**
 * Encodings from ENCODING_PREFERENCE the client accepts, best first:
 * higher q wins, ties keep br before gzip. A wildcard covers any
 * encoding the header does not name.
 *   "gzip, deflate, br"        -> ['br', 'gzip']
 *   "gzip;q=1.0, br;q=0.5"     -> ['gzip', 'br']
 *   "br;q=0, *"                -> ['gzip']
 *   "" / undefined / "identity" -> []
 */
function acceptableEncodings(acceptEncoding) {
    const q = new Map();
    for (const part of String(acceptEncoding || '').split(',')) {
        const [rawName, ...params] = part.trim().split(';');
        const name = rawName.trim().toLowerCase();
        if (!name) continue;
        let weight = 1;
        for (const p of params) {
            const m = /^\s*q\s*=\s*([0-9.]+)\s*$/i.exec(p);
            if (m) weight = Number(m[1]);
        }
        if (Number.isFinite(weight)) q.set(name, weight);
    }
    const wildcard = q.has('*') ? q.get('*') : 0;
    return ENCODING_PREFERENCE
        .map((enc, order) => ({ enc, order, weight: q.has(enc) ? q.get(enc) : wildcard }))
        .filter((e) => e.weight > 0)
        .sort((a, b) => b.weight - a.weight || a.order - b.order)
        .map((e) => e.enc);
}

/** Content-Type for the uncompressed file the client asked for. */
function contentTypeFor(filePath) {
    return CONTENT_TYPES[path.extname(filePath).toLowerCase()] || 'application/octet-stream';
}

/**
 * Map a request path relative to the mount of one of PRECOMPRESSED_DIRS
 * onto a file inside rootDir, or null when it is malformed or escapes it.
 *   "/dotnet.native.8f1c.wasm" -> "<rootDir>/dotnet.native.8f1c.wasm"
 *   "/../index.html"           -> "<rootDir>/index.html" (clamped to the root)
 *   "/..%5C..%5Cindex.html"    -> null on Windows (backslash escape)
 */
function resolvePrecompressedFile(rootDir, relPath) {
    let decoded;
    try { decoded = decodeURIComponent(relPath || ''); }
    catch { return null; }
    if (!decoded || decoded.includes('\0') || decoded.endsWith('/')) return null;
    const root = path.resolve(rootDir);
    const full = path.resolve(root, '.' + path.posix.normalize('/' + decoded));
    return full.startsWith(root + path.sep) ? full : null;
}

/**
 * Express middleware for the mount of one of PRECOMPRESSED_DIRS: when the
 * client accepts br or gzip and a precompressed sibling exists, send it with the
 * original Content-Type plus Content-Encoding; otherwise fall through
 * to express.static. Vary is set either way so a shared cache never
 * hands br bytes to a client that did not ask for them.
 */
function createPrecompressedMiddleware(rootDir, exists = fs.existsSync) {
    return function onaPrecompressed(req, res, next) {
        if (req.method !== 'GET' && req.method !== 'HEAD') return next();
        const file = resolvePrecompressedFile(rootDir, req.path);
        if (!file || !exists(file)) return next();
        res.append('Vary', 'Accept-Encoding');
        for (const enc of acceptableEncodings(req.headers['accept-encoding'])) {
            const compressed = file + ENCODING_SUFFIX[enc];
            if (!exists(compressed)) continue;
            res.setHeader('Content-Encoding', enc);
            res.setHeader('Content-Type', contentTypeFor(file));
            return res.sendFile(compressed, (err) => {
                if (!err || res.headersSent) return;
                res.removeHeader('Content-Encoding');
                res.removeHeader('Content-Type');
                next();
            });
        }
        return next();
    };
}

/**
 * Register middleware on mountPath so it runs BEFORE the webapp's
 * express.static layer for the same path. signalk-server mounts webapp
 * statics before it starts plugins, so a plain app.use would only ever
 * see requests static had already answered. Moves our layer directly in
 * front of the matching serveStatic layer (keeping any earlier auth
 * middleware ahead of both). Returns false and leaves the layer where
 * app.use put it when the router internals are not recognised; identity
 * serving then continues unchanged.
 */
function useBeforeStatic(app, mountPath, middleware, probePath) {
    app.use(mountPath, middleware);
    const router = app._router || app.router;
    const stack = router && router.stack;
    if (!Array.isArray(stack)) return false;
    const oursIdx = stack.findIndex((l) => l && l.handle === middleware);
    if (oursIdx < 0) return false;
    const staticIdx = stack.findIndex((l, i) => i !== oursIdx && l && l.name === 'serveStatic'
        && typeof l.match === 'function' && l.match(probePath));
    if (staticIdx < 0 || staticIdx > oursIdx) return staticIdx > oursIdx;
    const [ours] = stack.splice(oursIdx, 1);
    stack.splice(staticIdx, 0, ours);
    return true;
}

/** Static directories under public/ served with precompressed siblings. */
const PRECOMPRESSED_DIRS = ['_framework', 'js', 'css'];

/** What the error log takes a minute; more is answered with 429. */
const LOG_ENTRIES_PER_MINUTE = 60;

/** A client's text as part of one line of the server's log: cut, and without
 *  control characters, which could forge or overwrite lines.
 *    "a\r\nb\u001b[2J" -> "a b [2J"
 */
function logLine(text, maxChars) {
    return String(text || '').slice(0, maxChars).replace(/\p{Cc}+/gu, ' ');
}

/** A stack keeps its lines, the following ones indented so that none passes
 *  for a line of the server's own. */
function logStack(stack) {
    const MAX_STACK_CHARS = 8 * 1024;
    return String(stack || '').slice(0, MAX_STACK_CHARS)
        .split(/\r\n|\r|\n/)
        .map((line) => logLine(line, MAX_STACK_CHARS))
        .join('\n  ');
}

/** Per-app registration state, shared by every plugin instance on it. */
const appStates = new WeakMap();

function stateFor(app) {
    let state = appStates.get(app);
    if (!state) {
        state = { running: false, registered: false, logWindowStart: -Infinity, logCount: 0 };
        appStates.set(app, state);
    }
    return state;
}

/** Wraps an Express handler so it only acts while the plugin runs. */
function whileRunning(state, handler) {
    return function onaWhileRunning(req, res, next) {
        if (!state.running) return next();
        return handler(req, res, next);
    };
}

module.exports = function (app) {
    return createPlugin(app, __dirname);
};

/**
 * Builds the plugin object. baseDir holds public/ (the deployed webapp
 * bundle); its folder name is the package name, so the shim stays
 * portable across scoped / renamed installs. uptimeMs is a clock that is
 * never set back, so a corrected system time cannot close the error log.
 */
function createPlugin(app, baseDir, uptimeMs = () => performance.now()) {
    const PACKAGE_NAME = path.basename(baseDir);
    const INDEX_HTML = path.join(baseDir, 'public', 'index.html');
    const ROUTE_PREFIX = '/' + PACKAGE_NAME;
    const state = stateFor(app);

    const plugin = {
        id: PACKAGE_NAME,
        name: 'OnaPlotter (SPA fallback)',
        description:
            'Serves public/index.html for any Blazor client-routed path under ' +
            ROUTE_PREFIX + ' so reload / direct link / back button return the ' +
            'app instead of a bare 404.',

        schema: () => ({ type: 'object', properties: {} }),

        start: () => {
            if (!fs.existsSync(INDEX_HTML)) {
                state.running = false;
                app.setPluginError(
                    'public/index.html missing; SPA fallback disabled'
                );
                return;
            }
            state.running = true;
            if (!state.registered) {
                registerRoutes();
                state.registered = true;
            }
            app.setPluginStatus(
                'SPA fallback, error relay and br/gzip static serving registered at ' +
                ROUTE_PREFIX + '/*'
            );
        },

        stop: () => {
            state.running = false;
            app.setPluginStatus('Stopped');
        },
    };

    function registerRoutes() {
        // Error relay: POST /<pkg>/log with { message, stack?, url?,
        // userAgent? }, forwarded to the SignalK server log. Open to any
        // device on the network on purpose, as errors before the login
        // matter too; hence the limits. No CORS: the client is same-origin.
        app.post(ROUTE_PREFIX + '/log', whileRunning(state, (req, res) => {
            const uptime = uptimeMs();
            if (uptime - state.logWindowStart >= 60_000) {
                state.logWindowStart = uptime;
                state.logCount = 0;
            }
            if (state.logCount >= LOG_ENTRIES_PER_MINUTE) return res.status(429).json({ ok: false });
            state.logCount++;
            try {
                const body = req.body || {};
                const message = logLine(body.message || 'no message', 800);
                const stack = logStack(body.stack);
                const url = logLine(body.url, 400);
                const ua = logLine(body.userAgent, 200);
                app.error(
                    '[onaplotter] client-error ' + new Date().toISOString() + ' ' + ua + ' | ' +
                    message + (stack ? ' | ' + stack : '') +
                    (url ? ' | at ' + url : '')
                );
                res.json({ ok: true });
            } catch (e) {
                res.status(400).json({ ok: false, error: String(e) });
            }
        }));

        for (const dir of PRECOMPRESSED_DIRS) {
            const mount = ROUTE_PREFIX + '/' + dir;
            const ahead = useBeforeStatic(app, mount,
                whileRunning(state, createPrecompressedMiddleware(
                    path.join(baseDir, 'public', dir))),
                mount + '/probe.js');
            if (!ahead) {
                app.debug('precompressed ' + dir + '/ serving registered behind ' +
                    'express.static; clients receive identity-encoded files');
            }
        }

        // Match any GET under the webapp prefix that doesn't
        // contain a '.' (i.e. not a file extension). Real assets
        // like /<pkg>/_framework/foo.wasm keep flowing through
        // express.static; only client routes (/<pkg>/map etc.)
        // land here.
        const fallback = new RegExp('^' + ROUTE_PREFIX + '/[^.]+$');
        app.get(fallback, whileRunning(state, (req, res) => {
            res.sendFile(INDEX_HTML);
        }));
    }

    return plugin;
}

// Exposed for npm/index.test.js; signalk-server only calls the factory.
module.exports.internals = {
    createPlugin,
    acceptableEncodings,
    contentTypeFor,
    resolvePrecompressedFile,
    createPrecompressedMiddleware,
    useBeforeStatic,
};
