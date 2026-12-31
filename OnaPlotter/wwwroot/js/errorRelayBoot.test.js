// Tests for errorRelayBoot.js: what each of its five sources posts to the
// server log. A classic script that installs itself on window, so every
// test runs it in a context of its own.
// Run with: node --test OnaPlotter/wwwroot/js/errorRelayBoot.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const SCRIPT = new URL('./errorRelayBoot.js', import.meta.url);
const SOURCE = readFileSync(SCRIPT, 'utf8');

/** `answers` are the statuses of the posts in turn, 'lost' for a post that
 *  gets no answer; 200 once they are used up. */
function boot({ answers = [], display = '' } = {}) {
    const posts = [];
    const listeners = {};
    const logged = [];
    const banner = { style: { display }, innerText: 'An unhandled error has occurred.' };
    const clock = { now: 0 };
    let mutated = null;
    const context = vm.createContext({
        URL,
        performance: { now: () => clock.now },
        console: { error: (...args) => logged.push(args) },
        document: { baseURI: 'http://boat/signalk-onaplotter/', getElementById: (id) => (id === 'blazor-error-ui' ? banner : null) },
        navigator: { userAgent: 'test browser' },
        MutationObserver: class {
            constructor(fn) { mutated = () => { if (this.style) fn(); }; }
            observe(el, { attributeFilter }) { this.style = attributeFilter.includes('style'); }
        },
        fetch: (url, init) => {
            posts.push({ url, body: JSON.parse(init.body), init });
            const status = answers.shift() ?? 200;
            if (status === 'lost') return Promise.reject(new TypeError('Failed to fetch'));
            return Promise.resolve({ ok: status < 300, status });
        },
    });
    context.window = context;
    context.location = { href: 'http://boat/signalk-onaplotter/map', origin: 'http://boat' };
    context.addEventListener = (type, fn) => { listeners[type] = fn; };
    // The file name is what makes coverage see the script.
    vm.runInContext(SOURCE, context, { filename: SCRIPT.href });
    return {
        posts, logged, context, listeners, clock,
        banner,
        showBanner(display = 'block') { banner.style.display = display; mutated(); },
    };
}

function onlyPost(app) {
    assert.equal(app.posts.length, 1);
    const { url, body } = app.posts[0];
    assert.equal(url, 'http://boat/signalk-onaplotter/log');
    // As the server's own route takes it, signed in, and also while the page unloads.
    const { method, headers, credentials, keepalive } = app.posts[0].init;
    assert.deepEqual({ method, headers: { ...headers }, credentials, keepalive },
        { method: 'POST', headers: { 'Content-Type': 'application/json' }, credentials: 'same-origin', keepalive: true });
    return body;
}

const PAGE = { url: 'http://boat/signalk-onaplotter/map', userAgent: 'test browser' };

test('an uncaught exception is posted with its message and stack', () => {
    const app = boot();
    app.listeners.error({ error: { message: 'boom', stack: 'at x' } });
    assert.deepEqual(onlyPost(app), { message: 'boom', stack: 'at x', ...PAGE });
});

test('an unhandled rejection is posted, also one without an Error', () => {
    for (const [reason, stack] of [[{ message: 'gone', stack: 'at y' }, 'at y'], ['gone', '']]) {
        const app = boot();
        app.listeners.unhandledrejection({ reason });
        assert.deepEqual(onlyPost(app), { message: 'gone', stack, ...PAGE });
    }
});

test('an error without an Error object is posted with its text', () => {
    // A script of another origin, and an event that names nothing.
    for (const [message, expected] of [['Script error.', 'Script error.'], ['', 'unknown']]) {
        const app = boot();
        app.listeners.error({ error: null, message });
        assert.deepEqual(onlyPost(app), { message: expected, stack: '', ...PAGE });
    }
});

test('a rejection without a reason is posted as such', () => {
    const app = boot();
    app.listeners.unhandledrejection({ reason: undefined });
    assert.deepEqual(onlyPost(app), { message: 'unhandledrejection', stack: '', ...PAGE });
});

test('console.error with an Error is posted as that error', () => {
    // Made in the page's realm, which instanceof asks for.
    for (const [made, message, stack] of [
        ["Object.assign(new Error('boom'), { stack: 'at z' })", 'boom', 'at z'],
        ['Object.assign(new TypeError(), { stack: undefined })', 'TypeError', ''],
    ]) {
        const app = boot();
        app.context.console.error('Unhandled', vm.runInContext(made, app.context));
        assert.deepEqual(onlyPost(app), { message: `console.error: ${message}`, stack, ...PAGE });
    }
});

test('console.error takes what is nothing or has no JSON', () => {
    const app = boot();
    const loop = {};
    loop.self = loop;
    app.context.console.error(null, loop);
    assert.equal(onlyPost(app).message, 'console.error:  [object Object]');
});

test('an argument that logs while it is written is posted once', () => {
    const app = boot();
    const chatty = { toJSON() { app.clock.now += 1000; app.context.console.error(chatty); return 'chatty'; } };
    app.context.console.error(chatty);
    assert.equal(onlyPost(app).message, 'console.error: "chatty"');
});

test('a long text is cut', () => {
    const app = boot();
    app.context.console.error('x'.repeat(10_000));
    assert.equal(onlyPost(app).message, `console.error: ${'x'.repeat(800)}`);
    assert.equal(onlyPost(app).stack, 'x'.repeat(8000));

    const shown = boot();
    shown.banner.innerText = 'y'.repeat(3000);
    shown.showBanner();
    assert.equal(onlyPost(shown).stack, 'y'.repeat(2000));
});

test('an argument that cannot be written is left out of the log, not out of the console', () => {
    const app = boot();
    const bare = Object.create(null);
    bare.self = bare;
    assert.doesNotThrow(() => app.context.console.error(bare));
    assert.equal(app.posts.length, 0);
    assert.equal(app.logged.length, 1);
});

test('an error that cannot be posted does not throw from its listener', () => {
    const app = boot();
    assert.doesNotThrow(() => app.listeners.error({ error: { message: 1n } }));
    assert.equal(app.posts.length, 0);
});

test('every source waits its turn behind a report just sent', () => {
    const app = boot();
    app.context.__onaErrorRelay.report({ message: 'first', stack: '' });
    app.listeners.error({ error: { message: 'second' } });
    app.listeners.unhandledrejection({ reason: 'third' });
    app.context.__onaErrorRelay.report({ message: 'fourth', stack: '' });
    app.showBanner();
    assert.deepEqual(app.posts.map((p) => p.body.message), ['first']);
});

test('console.error is posted and still reaches the console', () => {
    const app = boot();
    app.context.console.error('render', { id: 1 });
    assert.deepEqual(onlyPost(app), { message: 'console.error: render {"id":1}', stack: 'render\n{"id":1}', ...PAGE });
    assert.equal(app.logged.length, 1);
    assert.equal(app.context.console.error.name, 'console.error', 'what the devtools show in a stack');
});

test('the error banner is posted again when it was closed and shows again', () => {
    const app = boot();
    app.showBanner();
    app.clock.now += 1000;
    app.showBanner();
    app.showBanner('none');
    assert.equal(app.posts.length, 1);
    app.showBanner();
    assert.equal(app.posts.length, 2);
});

for (const early of [false, true]) test(`the error banner is posted once it shows${early ? ', also before this script ran' : ''}`, () => {
    const app = boot({ display: early ? 'block' : '' });
    if (!early) app.showBanner();
    assert.deepEqual(onlyPost(app), {
        message: 'blazor-error-ui banner shown (see console.error entries for stack)',
        stack: 'An unhandled error has occurred.', ...PAGE,
    });
});

test('a report of the app\'s own is posted', () => {
    const app = boot();
    app.context.__onaErrorRelay.report({ message: 'chart', stack: 'at y' });
    assert.deepEqual(onlyPost(app), { message: 'chart', stack: 'at y', ...PAGE });
});

/** Logs an error `afterMs` later and lets its post settle. */
async function logAfter(app, afterMs) {
    app.clock.now += afterMs;
    app.context.console.error('again');
    await new Promise((r) => setTimeout(r, 0));
}

test('at most five errors a second are posted', async () => {
    const app = boot();
    await logAfter(app, 0);
    await logAfter(app, 199);
    assert.equal(app.posts.length, 1);
    await logAfter(app, 1);
    assert.equal(app.posts.length, 2);
    assert.equal(app.logged.length, 3);
});

for (const status of [400, 401, 403, 404, 405]) {
    test(`a server that refuses the post with ${status} is not asked again`, async () => {
        const app = boot({ answers: [status] });
        await logAfter(app, 0);
        await logAfter(app, 3_600_000);
        assert.equal(app.posts.length, 1);
        assert.equal(app.logged.length, 2);
    });
}

for (const failure of ['lost', 429, 503]) {
    test(`after a post that failed with ${failure} nothing is sent for a minute`, async () => {
        const app = boot({ answers: [failure] });
        await logAfter(app, 0);
        await logAfter(app, 59_800);
        assert.equal(app.posts.length, 1);
        await logAfter(app, 200);
        await logAfter(app, 1000);
        assert.equal(app.posts.length, 3);
    });
}
