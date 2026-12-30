// Tests for the inline scripts of index.html after the theme seed, which is in
// themeApply.test.js: the build stamp on the boot screen and the service
// worker's registration.
// Run with: node --test OnaPlotter/wwwroot/js/indexBootScripts.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const PAGE = readFileSync(new URL('../index.html', import.meta.url), 'utf8');
const SCRIPTS = [...PAGE.matchAll(/<script>([\s\S]*?)<\/script>/g)].map((m) => m[1]);
const script = (mark) => SCRIPTS.find((source) => source.includes(mark));

/** The boot screen's stamp after the script ran with `build` in version.g.js. */
function stamp(build) {
    const element = { textContent: '' };
    vm.runInNewContext(script('OnaPlotterBuild'), {
        window: { OnaPlotterBuild: build },
        document: { getElementById: (id) => (id === 'bootVersion' ? element : null) },
    });
    return element.textContent;
}

test('the boot screen names the build, and nothing where none was stamped', () => {
    assert.equal(stamp({ hash: 'abc123', utc: '2026-12-30 08:00' }), 'build abc123 · 2026-12-30 08:00 UTC');
    assert.equal(stamp(undefined), '');
});

test('what the scripts read of the page stands ahead of them', () => {
    for (const [element, reader] of [['id="bootVersion"', 'window.OnaPlotterBuild;'],
        ['id="blazor-error-ui"', 'src="js/errorRelayBoot.js"']]) {
        assert.ok(PAGE.indexOf(element) >= 0 && PAGE.indexOf(element) < PAGE.indexOf(reader), element);
    }
});

/** A page whose registration script has run. `controlled` gives it a worker. */
function registered({ controlled = true } = {}) {
    const registrations = [];
    const posted = [];
    const document = Object.assign(new EventTarget(), { hidden: false });
    const window = new EventTarget();
    const serviceWorker = {
        controller: controlled ? { postMessage: (message) => posted.push({ ...message }) } : null,
        register: (url) => registrations.push(url),
    };
    const clock = { now: 1000 };
    vm.runInNewContext(script('serviceWorker.register'),
        { navigator: { serviceWorker }, document, window, Date: { now: () => clock.now } });
    const fire = (target, type) => target.dispatchEvent(new Event(type));
    return { registrations, posted, document, window, clock, fire };
}

test('the worker is registered under the page\'s base', () => {
    assert.deepEqual(registered().registrations, ['service-worker.js']);
});

test('a page shown again, back online or leaving has the worker drop its tile requests', () => {
    const page = registered();
    page.fire(page.document, 'visibilitychange');
    page.clock.now = 2000;
    page.fire(page.window, 'online');
    page.fire(page.window, 'pagehide');

    assert.deepEqual(page.posted, [
        { type: 'DROP_TILES', before: 1000 },
        { type: 'DROP_TILES', before: 2000 },
        { type: 'DROP_TILES', before: 2000 },
    ]);
});

test('a hidden page drops nothing', () => {
    const page = registered();
    page.document.hidden = true;
    page.fire(page.document, 'visibilitychange');
    assert.deepEqual(page.posted, []);
});

test('a page no worker controls yet asks nothing of one', () => {
    const page = registered({ controlled: false });
    assert.doesNotThrow(() => page.fire(page.window, 'online'));
    assert.deepEqual(page.posted, []);
});

test('a page without service workers, on plain http, registers none', () => {
    const listened = [];
    vm.runInNewContext(script('serviceWorker.register'), {
        navigator: {},
        document: { addEventListener: (type) => listened.push(type) },
        window: { addEventListener: (type) => listened.push(type) },
    });
    assert.deepEqual(listened, []);
});
