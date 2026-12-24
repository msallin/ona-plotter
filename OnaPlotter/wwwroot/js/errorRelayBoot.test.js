// Tests for errorRelayBoot.js: what each of its five sources posts to the
// server log. A classic script that installs itself on window, so every
// test runs it in a context of its own.
// Run with: node --test OnaPlotter/wwwroot/js/errorRelayBoot.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const SOURCE = readFileSync(new URL('./errorRelayBoot.js', import.meta.url), 'utf8');

function boot({ ok = true } = {}) {
    const posts = [];
    const listeners = {};
    const logged = [];
    const banner = { style: { display: '' }, innerText: 'An unhandled error has occurred.' };
    const clock = { now: 1e6 };
    let mutated = null;
    const context = vm.createContext({
        URL,
        Date: class extends Date { static now() { return clock.now; } },
        console: { error: (...args) => logged.push(args) },
        document: { baseURI: 'http://boat/signalk-onaplotter/', getElementById: () => banner },
        navigator: { userAgent: 'test browser' },
        MutationObserver: class { constructor(fn) { mutated = fn; } observe() {} },
        fetch: (url, init) => {
            posts.push({ url, body: JSON.parse(init.body) });
            return Promise.resolve({ ok });
        },
    });
    context.window = context;
    context.location = { href: 'http://boat/signalk-onaplotter/map', origin: 'http://boat' };
    context.addEventListener = (type, fn) => { listeners[type] = fn; };
    vm.runInContext(SOURCE, context);
    return {
        posts, logged, context, listeners, clock,
        showBanner() { banner.style.display = 'block'; mutated(); },
    };
}

/** The one post, less its time. */
function onlyPost(app) {
    assert.equal(app.posts.length, 1);
    const { url, body: { ts, ...body } } = app.posts[0];
    assert.equal(url, 'http://boat/signalk-onaplotter/log');
    assert.ok(!Number.isNaN(Date.parse(ts)));
    return body;
}

const PAGE = { url: 'http://boat/signalk-onaplotter/map', userAgent: 'test browser' };

test('an uncaught exception is posted with its message and stack', () => {
    const app = boot();
    app.listeners.error({ error: { message: 'boom', stack: 'at x' } });
    assert.deepEqual(onlyPost(app), { message: 'boom', stack: 'at x', ...PAGE });
});

test('an unhandled rejection is posted, also one without an Error', () => {
    const app = boot();
    app.listeners.unhandledrejection({ reason: 'gone' });
    assert.deepEqual(onlyPost(app), { message: 'gone', stack: '', ...PAGE });
});

test('console.error is posted and still reaches the console', () => {
    const app = boot();
    app.context.console.error('render', { id: 1 });
    assert.deepEqual(onlyPost(app), { message: 'console.error: render {"id":1}', stack: 'render\n{"id":1}', ...PAGE });
    assert.equal(app.logged.length, 1);
});

test('the error banner is posted once it shows', () => {
    const app = boot();
    app.showBanner();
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

test('a server that refuses the post is not asked again', async () => {
    const app = boot({ ok: false });
    app.context.console.error('one');
    await new Promise((r) => setTimeout(r, 0));
    app.clock.now += 1000;
    app.context.console.error('two');
    assert.equal(app.posts.length, 1);
    assert.equal(app.logged.length, 2);
});
