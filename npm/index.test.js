// Tests for the SignalK plugin shim: precompressed static serving and
// the start / stop lifecycle.
// Run with: node --test npm/*.test.js

const { describe, it } = require('node:test');
const assert = require('node:assert/strict');
const path = require('path');
const fs = require('fs');
const os = require('os');
const {
    acceptableEncodings, contentTypeFor, resolvePrecompressedFile,
    createPrecompressedMiddleware, useBeforeStatic, createPlugin,
} = require('./index.js').internals;

describe('acceptableEncodings', () => {
    it('prefers br over gzip for a typical browser header', () => {
        assert.deepEqual(acceptableEncodings('gzip, deflate, br, zstd'), ['br', 'gzip']);
    });

    it('orders by q value', () => {
        assert.deepEqual(acceptableEncodings('gzip;q=1.0, br;q=0.5'), ['gzip', 'br']);
        assert.deepEqual(acceptableEncodings('gzip;q=0.125, br;q=0.05'), ['gzip', 'br']);
    });

    it('drops encodings refused with q=0', () => {
        assert.deepEqual(acceptableEncodings('br;q=0, gzip'), ['gzip']);
    });

    it('applies the wildcard to unnamed encodings only', () => {
        assert.deepEqual(acceptableEncodings('br;q=0, *'), ['gzip']);
        assert.deepEqual(acceptableEncodings('*;q=0'), []);
    });

    it('accepts nothing for missing, empty or identity-only headers', () => {
        assert.deepEqual(acceptableEncodings(undefined), []);
        assert.deepEqual(acceptableEncodings(''), []);
        assert.deepEqual(acceptableEncodings('identity'), []);
    });

    it('is case-insensitive and tolerates whitespace', () => {
        assert.deepEqual(acceptableEncodings(' GZIP ; q=0.8 ,BR'), ['br', 'gzip']);
    });

    it('ignores a malformed q value and other parameters instead of refusing the encoding', () => {
        for (const param of ['q=abc', 'q=0abc', 'q=1.2.3', 'xq=0']) {
            assert.deepEqual(acceptableEncodings(`br;${param}`), ['br'], param);
        }
    });

    it('takes a q value written more freely than the standard has it', () => {
        assert.deepEqual(acceptableEncodings('br;q = 0, gzip'), ['gzip']);
        assert.deepEqual(acceptableEncodings('br;q=.5, gzip;q=00.8'), ['gzip', 'br']);
    });
});

describe('contentTypeFor', () => {
    it('maps the Blazor asset types', () => {
        assert.equal(contentTypeFor('/x/dotnet.native.wasm'), 'application/wasm');
        assert.equal(contentTypeFor('/x/dotnet.js'), 'text/javascript; charset=utf-8');
        assert.equal(contentTypeFor('/x/module.mjs'), 'text/javascript; charset=utf-8');
        assert.equal(contentTypeFor('/x/app.css'), 'text/css; charset=utf-8');
        assert.equal(contentTypeFor('/x/page.html'), 'text/html; charset=utf-8');
        assert.equal(contentTypeFor('/x/blazor.boot.json'), 'application/json; charset=utf-8');
        assert.equal(contentTypeFor('/x/icudt.dat'), 'application/octet-stream');
        assert.equal(contentTypeFor('/x/NoExtension'), 'application/octet-stream');
        assert.equal(contentTypeFor('/x/UPPER.WASM'), 'application/wasm');
    });
});

describe('resolvePrecompressedFile', () => {
    const root = path.resolve('/srv/app/public/_framework');

    it('resolves a plain file name', () => {
        assert.equal(resolvePrecompressedFile(root, '/dotnet.native.8f1c.wasm'),
            path.join(root, 'dotnet.native.8f1c.wasm'));
    });

    it('decodes percent-escapes', () => {
        assert.equal(resolvePrecompressedFile(root, '/a%20b.js'), path.join(root, 'a b.js'));
    });

    it('clamps dot-dot segments to the root', () => {
        for (const p of ['/../../index.html', '../../index.html', '../../../index.html']) {
            assert.equal(resolvePrecompressedFile(root, p), path.join(root, 'index.html'));
        }
    });

    it('rejects empty, directory, NUL and malformed paths', () => {
        assert.equal(resolvePrecompressedFile(root, ''), null);
        assert.equal(resolvePrecompressedFile(root, '/'), null);
        assert.equal(resolvePrecompressedFile(root, '/sub/'), null);
        assert.equal(resolvePrecompressedFile(root, '/a%00.wasm'), null);
        assert.equal(resolvePrecompressedFile(root, '/%E0%A4%A'), null);
        assert.equal(resolvePrecompressedFile(root, '/.'), null, 'the root itself');
    });
});

/** Minimal Express-like response double. */
function fakeRes() {
    const headers = {};
    return {
        headers,
        sent: null,
        headersSent: false,
        append(k, v) { headers[k.toLowerCase()] = headers[k.toLowerCase()] ? headers[k.toLowerCase()] + ', ' + v : v; },
        setHeader(k, v) { headers[k.toLowerCase()] = v; },
        removeHeader(k) { delete headers[k.toLowerCase()]; },
        sendFile(file, cb) { this.sent = file; this.cb = cb; },
    };
}

describe('createPrecompressedMiddleware', () => {
    const root = path.resolve('/srv/app/public/_framework');
    const wasm = path.join(root, 'dotnet.native.wasm');
    const files = new Set([wasm, wasm + '.br', wasm + '.gz', path.join(root, 'only.js')]);
    const exists = (f) => files.has(f);
    const mw = createPrecompressedMiddleware(root, exists);

    function run(req) {
        const res = fakeRes();
        let nextCalls = 0;
        mw({ method: 'GET', headers: {}, ...req }, res, () => nextCalls++);
        return { res, nextCalls };
    }

    it('serves the br sibling with the original content type', () => {
        const { res, nextCalls } = run({ path: '/dotnet.native.wasm', headers: { 'accept-encoding': 'gzip, br' } });
        assert.equal(res.sent, wasm + '.br');
        assert.equal(res.headers['content-encoding'], 'br');
        assert.equal(res.headers['content-type'], 'application/wasm');
        assert.equal(res.headers.vary, 'Accept-Encoding');
        assert.equal(nextCalls, 0);
    });

    it('serves gzip when br is not accepted', () => {
        const { res } = run({ path: '/dotnet.native.wasm', headers: { 'accept-encoding': 'gzip' } });
        assert.equal(res.sent, wasm + '.gz');
        assert.equal(res.headers['content-encoding'], 'gzip');
    });

    it('falls through with Vary when the client accepts no compression', () => {
        const { res, nextCalls } = run({ path: '/dotnet.native.wasm' });
        assert.equal(res.sent, null);
        assert.equal(res.headers.vary, 'Accept-Encoding');
        assert.equal(res.headers['content-encoding'], undefined);
        assert.equal(nextCalls, 1);
    });

    it('falls through when no compressed sibling exists', () => {
        const { res, nextCalls } = run({ path: '/only.js', headers: { 'accept-encoding': 'br, gzip' } });
        assert.equal(res.sent, null);
        assert.equal(nextCalls, 1);
    });

    it('falls through for a missing original even if a sibling exists', () => {
        files.add(path.join(root, 'orphan.js.br'));
        const { res, nextCalls } = run({ path: '/orphan.js', headers: { 'accept-encoding': 'br' } });
        assert.equal(res.sent, null);
        assert.equal(nextCalls, 1);
    });

    it('ignores non-GET/HEAD methods', () => {
        const { res, nextCalls } = run({ method: 'POST', path: '/dotnet.native.wasm', headers: { 'accept-encoding': 'br' } });
        assert.equal(res.sent, null);
        assert.equal(nextCalls, 1);
    });

    it('serves HEAD like GET', () => {
        const { res } = run({ method: 'HEAD', path: '/dotnet.native.wasm', headers: { 'accept-encoding': 'br' } });
        assert.equal(res.sent, wasm + '.br');
    });

    it('undoes its headers and falls through when sending fails', () => {
        // The sibling vanished between the exists check and the send.
        const res = fakeRes();
        let nextCalls = 0;
        mw({ method: 'GET', path: '/dotnet.native.wasm', headers: { 'accept-encoding': 'br' } },
            res, () => nextCalls++);
        assert.equal(nextCalls, 0);
        res.cb(new Error('ENOENT'));
        assert.equal(res.headers['content-encoding'], undefined);
        assert.equal(res.headers['content-type'], undefined);
        assert.equal(nextCalls, 1);
    });

    it('leaves the response alone when the send went through or has begun', () => {
        for (const [err, headersSent] of [[undefined, false], [new Error('aborted'), true]]) {
            const res = fakeRes();
            let nextCalls = 0;
            mw({ method: 'GET', path: '/dotnet.native.wasm', headers: { 'accept-encoding': 'br' } },
                res, () => nextCalls++);
            res.headersSent = headersSent;
            res.cb(err);
            assert.equal(res.headers['content-encoding'], 'br');
            assert.equal(nextCalls, 0);
        }
    });
});

describe('useBeforeStatic', () => {
    function fakeApp(layers, key = '_router') {
        const stack = layers.map((l) => ({ ...l }));
        const app = {
            [key]: { stack },
            use(mount, fn) { stack.push({ name: fn.name, handle: fn, match: (p) => p.startsWith(mount) }); },
        };
        return { app, stack };
    }
    const staticLayer = { name: 'serveStatic', handle() { }, match: (p) => p.startsWith('/pkg') };
    const authLayer = { name: 'auth', handle() { }, match: () => true };

    it('moves the middleware directly in front of the matching static layer', () => {
        const { app, stack } = fakeApp([authLayer, staticLayer, { name: 'other', match: () => true }]);
        function mw() { }
        assert.equal(useBeforeStatic(app, '/pkg/_framework', mw), true);
        assert.deepEqual(stack.map((l) => l.name), ['auth', 'mw', 'serveStatic', 'other']);
    });

    it('supports the Express 5 router property', () => {
        const { app, stack } = fakeApp([staticLayer], 'router');
        function mw() { }
        assert.equal(useBeforeStatic(app, '/pkg/_framework', mw), true);
        assert.equal(stack[0].name, 'mw');
    });

    it('leaves the layer in place when no static layer matches, or none can say', () => {
        const { app, stack } = fakeApp([
            { name: 'serveStatic', handle() { }, match: (p) => p.startsWith('/other') }, { name: 'serveStatic', handle() { } },
        ]);
        function mw() { }
        assert.equal(useBeforeStatic(app, '/pkg/_framework', mw), false);
        assert.equal(stack[stack.length - 1].name, 'mw');
    });

    it('returns false when the router does not hold the handler as given', () => {
        const stack = [{ ...staticLayer }];
        const app = { _router: { stack }, use(mount, fn) { stack.push({ handle: (...args) => fn(...args) }); } };
        assert.equal(useBeforeStatic(app, '/pkg/_framework', function mw() { }), false);
        assert.equal(stack[0].name, 'serveStatic');
    });

    it('returns false when the router internals are unknown', () => {
        for (const app of [{ use() { } }, { use() { }, router: { stack: [] } }]) {
            assert.equal(useBeforeStatic(app, '/pkg/_framework', function mw() { }), false);
        }
    });
});

describe('error log', () => {
    /** A running plugin's log route on a clock the test sets. */
    function errorLog(t) {
        const clock = { now: 0 };
        t.mock.method(performance, 'now', () => clock.now);
        const lines = [];
        let post;
        const app = {
            get() {},
            post(_, handler) { post = handler; },
            use() {},
            setPluginStatus() {},
            setPluginError() {},
            debug() {},
            error: (line) => lines.push(line),
        };
        const base = fs.mkdtempSync(path.join(os.tmpdir(), 'ona-'));
        fs.mkdirSync(path.join(base, 'public'));
        fs.writeFileSync(path.join(base, 'public', 'index.html'), '<html></html>');
        createPlugin(app, base).start();
        const send = (body) => {
            const res = { code: 200, status(c) { this.code = c; return this; }, json({ ok }) { this.ok = ok; } };
            post({ body }, res, () => assert.fail('passed on'));
            assert.equal(res.ok, res.code === 200);
            return res.code;
        };
        return { clock, lines, send };
    }

    it('stamps the server\'s time, not the client\'s', (t) => {
        const log = errorLog(t);
        log.send({ message: 'boom', ts: 'x'.repeat(100_000) });
        assert.match(log.lines[0], /^\[onaplotter\] client-error \d{4}-\d\d-\d\dT[\d:.]+Z {2}\| boom$/);
    });

    it('cuts every field', (t) => {
        const log = errorLog(t);
        log.send({ message: 'm'.repeat(1000), stack: 's'.repeat(10_000), url: 'u'.repeat(500), userAgent: 'a'.repeat(300) });
        const length = (c) => log.lines[0].match(new RegExp(c + '{100,}'))[0].length;
        assert.deepEqual(['m', 's', 'u', 'a'].map(length), [800, 8192, 400, 200]);
        log.send({ message: 'm', stack: 's\n'.repeat(5000) });
        assert.equal(log.lines[1].match(/s/g).length, 4096);
    });

    it('lets no field start a line of its own', (t) => {
        const log = errorLog(t);
        log.send({
            message: 'a\nforged', url: 'b\r\nforged', userAgent: 'c\u001b\u009bforged',
            stack: 'first\r\nforged\rforged\nat\u0000x',
        });
        const [head, ...rest] = log.lines[0].split('\n');
        assert.match(head, / c forged \| a forged \| first$/);
        assert.deepEqual(rest, ['  forged', '  forged', '  at x | at b forged']);
    });

    it('takes 60 entries a minute and refuses the rest', (t) => {
        const log = errorLog(t);
        for (let i = 0; i < 60; i++) assert.equal(log.send({ message: 'm' }), 200);
        log.clock.now = 59_999;
        assert.equal(log.send({ message: 'm' }), 429);
        assert.equal(log.lines.length, 60);
        log.clock.now = 60_000;
        assert.equal(log.send({ message: 'm' }), 200);
        assert.equal(log.lines.length, 61);
    });

    it('logs a report without a body as one without a message', (t) => {
        const log = errorLog(t);
        assert.equal(log.send(undefined), 200);
        assert.match(log.lines[0], / {2}\| no message$/);
    });

    it('answers 400 to a body it cannot read', (t) => {
        const log = errorLog(t);
        assert.equal(log.send({ message: { toString: null } }), 400);
    });
});

describe('plugin lifecycle', () => {
    // Deployed layout: <tmp>/signalk-onaplotter/public/index.html
    function deployDir() {
        const base = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'ona-')), 'signalk-onaplotter');
        fs.mkdirSync(path.join(base, 'public'), { recursive: true });
        fs.writeFileSync(path.join(base, 'public', 'index.html'), '<html></html>');
        return base;
    }

    // Express-like app double recording every registration.
    function fakeApp() {
        const routes = { get: [], post: [], use: [] };
        return {
            routes,
            _router: { stack: [] },
            get(p, h) { routes.get.push({ p, h }); },
            post(p, h) { routes.post.push({ p, h }); },
            use(p, h) { routes.use.push({ p, h }); this._router.stack.push({ name: h.name, handle: h }); },
            setPluginStatus() {},
            setPluginError() {},
            debug() {},
            error() {},
        };
    }

    function call(handler) {
        let nextCalls = 0;
        const res = { sent: null, sendFile(f) { this.sent = f; }, json(b) { this.sent = b; } };
        handler({ method: 'GET', path: '/x.js', headers: {}, body: { message: 'm' } }, res, () => nextCalls++);
        return { res, nextCalls };
    }

    it('registers each route once across repeated starts', () => {
        const app = fakeApp();
        const plugin = createPlugin(app, deployDir());
        plugin.start();
        plugin.stop();
        plugin.start();
        // Another plugin object on the same server.
        createPlugin(app, deployDir()).start();
        assert.equal(app.routes.post.length, 1);
        assert.equal(app.routes.get.length, 1);
        assert.equal(app.routes.use.length, 3, '_framework, js, css');
    });

    it('serves the SPA fallback while running, for the paths of the app that name no file', () => {
        const app = fakeApp();
        const base = deployDir();
        createPlugin(app, base).start();
        const { p } = app.routes.get[0];
        for (const route of ['/signalk-onaplotter/map', '/signalk-onaplotter/settings/chart']) assert.match(route, p);
        for (const other of ['/signalk-onaplotter/js/a.js', '/signalk-onaplotter/', '/x/signalk-onaplotter/map']) assert.doesNotMatch(other, p);
        const { res, nextCalls } = call(app.routes.get[0].h);
        assert.equal(res.sent, path.join(base, 'public', 'index.html'));
        assert.equal(nextCalls, 0);
    });

    it('takes an error report while running', () => {
        const app = fakeApp();
        createPlugin(app, deployDir()).start();
        assert.equal(app.routes.post[0].p, '/signalk-onaplotter/log');
        assert.deepEqual(call(app.routes.post[0].h).res.sent, { ok: true });
    });

    it('falls through on every route once stopped', () => {
        const app = fakeApp();
        const plugin = createPlugin(app, deployDir());
        plugin.start();
        plugin.stop();
        for (const h of [app.routes.get[0].h, app.routes.post[0].h, app.routes.use[0].h]) {
            const { res, nextCalls } = call(h);
            assert.equal(nextCalls, 1);
            assert.equal(res.sent, null);
        }
    });

    it('a restart re-enables the existing routes', () => {
        const app = fakeApp();
        const plugin = createPlugin(app, deployDir());
        plugin.start();
        plugin.stop();
        plugin.start();
        assert.equal(call(app.routes.get[0].h).nextCalls, 0);
    });

    it('stays stopped when the bundle is missing', () => {
        const app = fakeApp();
        let error = null;
        app.setPluginError = (e) => { error = e; };
        const base = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'ona-')), 'signalk-onaplotter');
        createPlugin(app, base).start();
        assert.match(error, /index\.html missing/);
        assert.equal(app.routes.get.length, 0);
    });

    it('stops when a restart finds the bundle gone', () => {
        const app = fakeApp();
        const base = deployDir();
        const plugin = createPlugin(app, base);
        plugin.start();
        fs.rmSync(path.join(base, 'public', 'index.html'));
        plugin.start();
        assert.equal(call(app.routes.get[0].h).nextCalls, 1);
    });

    it('is made for the folder it is installed in, with no settings to fill in', () => {
        const plugin = require('./index.js')(fakeApp());
        assert.equal(plugin.id, path.basename(__dirname));
        assert.match(plugin.name, /OnaPlotter/);
        assert.deepEqual(plugin.schema(), { type: 'object', properties: {} });
    });

    it('says so when its files cannot be served compressed ahead of express.static', () => {
        const app = fakeApp();
        app._router = undefined;
        app.use = () => {};
        const debugged = [];
        app.debug = (m) => debugged.push(m);
        createPlugin(app, deployDir()).start();
        assert.deepEqual(debugged.map((m) => /precompressed (\S+)\//.exec(m)[1]), ['_framework', 'js', 'css']);
    });

    it('serves the precompressed dirs under the package prefix, ahead of express.static', () => {
        const app = fakeApp();
        app._router.stack.push({ name: 'serveStatic', match: (p) => p.startsWith('/signalk-onaplotter') });
        app.debug = assert.fail;
        const base = deployDir();
        const file = path.join(base, 'public', 'js', 'x.js');
        fs.mkdirSync(path.dirname(file));
        for (const suffix of ['', '.br']) fs.writeFileSync(file + suffix, 'x');
        createPlugin(app, base).start();
        const res = fakeRes();
        app.routes.use[1].h({ method: 'GET', path: '/x.js', headers: { 'accept-encoding': 'br' } }, res, assert.fail);
        assert.equal(res.sent, file + '.br');
        assert.equal(app._router.stack.at(-1).name, 'serveStatic');
        assert.deepEqual(app.routes.use.map((r) => r.p), [
            '/signalk-onaplotter/_framework', '/signalk-onaplotter/js',
            '/signalk-onaplotter/css',
        ]);
    });
});
