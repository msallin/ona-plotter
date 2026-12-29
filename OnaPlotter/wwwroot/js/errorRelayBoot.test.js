// Tests for errorRelayBoot.js: what each of its five sources posts to the
// server log. A classic script that installs itself on window, so every
// test runs it in a context of its own.
// Run with: node --test OnaPlotter/wwwroot/js/errorRelayBoot.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const SOURCE = readFileSync(new URL('./errorRelayBoot.js', import.meta.url), 'utf8');

/** `answers` are the statuses of the posts in turn, 'lost' for a post that
 *  gets no answer; 200 once they are used up. */
function boot({ answers = [] } = {}) {
    const posts = [];
    const listeners = {};
    const logged = [];
    const banner = { style: { display: '' }, innerText: 'An unhandled error has occurred.' };
    const clock = { now: 0 };
    let mutated = null;
    const context = vm.createContext({
        URL,
        performance: { now: () => clock.now },
        console: { error: (...args) => logged.push(args) },
        document: { baseURI: 'http://boat/signalk-onaplotter/', getElementById: () => banner },
        navigator: { userAgent: 'test browser' },
        MutationObserver: class { constructor(fn) { mutated = fn; } observe() {} },
        fetch: (url, init) => {
            posts.push({ url, body: JSON.parse(init.body) });
            const status = answers.shift() ?? 200;
            if (status === 'lost') return Promise.reject(new TypeError('Failed to fetch'));
            return Promise.resolve({ ok: status < 300, status });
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

function onlyPost(app) {
    assert.equal(app.posts.length, 1);
    const { url, body } = app.posts[0];
    assert.equal(url, 'http://boat/signalk-onaplotter/log');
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
