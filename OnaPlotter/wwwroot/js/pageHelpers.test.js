// Tests for pageHelpers.js, the globals the page and C# call. A classic script
// that installs itself on window, so every test runs it in a context of its
// own.
// Run with: node --test OnaPlotter/wwwroot/js/pageHelpers.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const SCRIPT = new URL('./pageHelpers.js', import.meta.url);
const SOURCE = readFileSync(SCRIPT, 'utf8');

/** The helpers in a page of `globals`: context.listeners holds what they
 *  listen to on the document. */
function boot(globals = {}) {
    const listeners = {};
    const context = vm.createContext({ listeners, ...globals });
    context.window = context;
    context.document = {
        baseURI: 'http://boat/signalk-onaplotter/',
        addEventListener: (type, fn) => { listeners[type] = fn; },
        ...globals.document,
    };
    // The file name is what makes coverage see the script.
    vm.runInContext(SOURCE, context, { filename: SCRIPT.href });
    return context;
}

/** A Settings page of SettingField.razor's shape, from
 *  { name, hint?, details? } per setting. */
function settingsPage(...settings) {
    const marked = new Set();
    const scrolled = [];
    const clicks = [];
    const fields = settings.map(({ name, hint, details }) => {
        const field = { open: false };
        const element = (textContent) => ({
            textContent,
            closest: (selector) => (selector === '.setting-field' ? field : null),
            classList: {
                add(c) { if (c === 'settings-highlight') marked.add(name); },
                remove(c) { if (c === 'settings-highlight') marked.delete(name); },
            },
            scrollIntoView: (options) => scrolled.push([name, options]),
        });
        field.label = element(` ${name} `);
        field.row = element(name);
        field.hint = hint && element(hint);
        field.details = details && element(details);
        field.more = {
            isConnected: true,
            getAttribute: (name) => (name === 'aria-expanded' ? String(field.open) : null),
            click() { field.open = !field.open; clicks.push(name); },
        };
        field.querySelector = (selector) => ({ '.setting-name': field.row, '.setting-more': field.more })[selector];
        return field;
    });
    const page = {
        querySelectorAll: (selector) => ({
            '.settings-highlight': fields.filter((f) => marked.has(f.row.textContent)).flatMap((f) => [f.row]),
            '.form-label, .form-check-label': fields.map((f) => f.label),
            '.setting-hint': fields.map((f) => f.hint).filter(Boolean),
            '.setting-details': fields.map((f) => f.details).filter(Boolean),
        })[selector],
    };
    const { onaSettingsFilter } = boot({ document: { querySelector: (selector) => (selector === '.app-page' ? page : null) } });
    return {
        fields, scrolled, clicks,
        find(query) {
            onaSettingsFilter(query);
            return [...marked];
        },
        open: () => fields.filter((f) => f.open).map((f) => f.row.textContent),
    };
}

describe('onaSettingsFilter', () => {
    const page = () => settingsPage(
        { name: 'Night depth', hint: 'Shallow water.' },
        { name: 'Depth alarm', details: 'environment.depth from MaYaRa' },
        { name: 'Anchor', hint: 'Watches the radius.', details: 'headingTrue' },
        { name: 'Radar', details: 'mayara server' });

    it('takes a name that starts with the query before one that contains it', () => {
        const p = page();
        assert.deepEqual(p.find('  DEPTH '), ['Depth alarm']);
        // From the page's own realm: compared as JSON.
        assert.equal(JSON.stringify(p.scrolled), JSON.stringify([['Depth alarm', { behavior: 'smooth', block: 'center' }]]));
    });

    it('takes a name that contains the query when none starts with it', () => {
        assert.deepEqual(page().find('epth'), ['Night depth']);
    });

    it('searches hints and details from three letters on', () => {
        const p = page();
        assert.deepEqual(p.find('wa'), []);
        assert.deepEqual(p.find('wat'), ['Night depth']);
        assert.deepEqual(p.open(), []);
        assert.deepEqual(p.find('headingtrue'), ['Anchor']);
        assert.deepEqual(p.open(), ['Anchor']);
    });

    it('closes what it opened once the query is about another setting', () => {
        const p = page();
        p.find('headingtrue');
        p.find('headingtru');
        assert.deepEqual(p.clicks, ['Anchor'], 'the same match stays open');
        p.find('mayara server');
        assert.deepEqual(p.open(), ['Radar']);
        assert.deepEqual(p.find(''), []);
        assert.deepEqual(p.open(), []);
    });

    it('leaves alone what the helm closed, what is gone and what the helm opened', () => {
        const p = page();
        const anchor = p.fields[2];
        p.find('headingtrue');
        anchor.open = false;
        p.find('radar');
        assert.equal(anchor.open, false);

        p.find('headingtrue');
        anchor.more.isConnected = false;
        p.find('radar');
        assert.equal(anchor.open, true);

        p.find('headingtrue');
        p.find('radar');
        assert.equal(anchor.open, true);
    });

    it('marks nothing for an unknown word, and does nothing on another page', () => {
        const p = page();
        p.find('anchor');
        assert.deepEqual(p.find('zzz'), []);
        assert.doesNotThrow(() => boot({ document: { querySelector: () => null } }).onaSettingsFilter('a'));
    });
});

describe('the spinbutton keys', () => {
    const prevented = (key, { spinbutton = true, ...modifiers } = {}) => {
        let stopped = false;
        boot().listeners.keydown({
            key, ...modifiers,
            target: { matches: (selector) => spinbutton && selector === 'input[role="spinbutton"]' },
            preventDefault() { stopped = true; },
        });
        return stopped;
    };

    it('takes a key pressed on the page itself, which matches nothing', () => {
        assert.doesNotThrow(() => boot().listeners.keydown({ key: 'ArrowUp', target: {} }));
    });

    it('keeps Up and Down from moving the cursor of a spinbutton only', () => {
        assert.equal(prevented('ArrowUp'), true);
        assert.equal(prevented('ArrowDown'), true);
        assert.equal(prevented('ArrowLeft'), false);
        assert.equal(prevented('ArrowUp', { spinbutton: false }), false);
        for (const modifier of ['shiftKey', 'ctrlKey', 'altKey', 'metaKey']) {
            assert.equal(prevented('ArrowUp', { [modifier]: true }), false, modifier);
        }
    });
});

describe('revealInElement', () => {
    const list = () => ({ scrollTop: 100, clientHeight: 200, scrollHeight: 1000 });

    it('scrolls as little as shows the range', () => {
        const { revealInElement } = boot();
        for (const [top, expected] of [[40, 40], [400, 240], [150, 100], [960, 800]]) {
            const el = list();
            revealInElement(el, top, 40);
            assert.equal(el.scrollTop, expected, `range at ${top}`);
        }
        assert.doesNotThrow(() => revealInElement(null, 0, 40));
    });

    it('shows the start of a range taller than the list', () => {
        const el = list();
        boot().revealInElement(el, 150, 500);
        assert.equal(el.scrollTop, 150);
    });

    it('waits frames for a list that is not tall enough yet, but not forever', () => {
        const frames = [];
        const { revealInElement } = boot({ requestAnimationFrame: (fn) => frames.push(fn) });
        const el = { ...list(), scrollHeight: 0 };
        revealInElement(el, 400, 40);
        assert.equal(el.scrollTop, 100);
        el.scrollHeight = 439;
        frames.shift()();
        assert.equal(el.scrollTop, 100, 'its end is still missing');
        el.scrollHeight = 440;
        frames.shift()();
        assert.equal(el.scrollTop, 240);

        const short = { ...list(), scrollHeight: 0 };
        revealInElement(short, 400, 40, 2);
        frames.shift()();
        frames.shift()();
        assert.equal(frames.length, 0);
        assert.equal(short.scrollTop, 240);
    });
});

describe('scrollElementToBottom', () => {
    it('sets the position to the end and takes an element that is gone', () => {
        const { scrollElementToBottom } = boot();
        const el = { scrollHeight: 500, scrollTop: 0 };
        scrollElementToBottom(el);
        assert.equal(el.scrollTop, 500);
        assert.doesNotThrow(() => scrollElementToBottom(null));
        assert.doesNotThrow(() => scrollElementToBottom({ get scrollHeight() { throw new Error('detached'); } }));
    });
});

describe('what C# reads', () => {
    it('reads the navigator, with 0 and "" for what the browser hides', () => {
        const read = (navigator) => ({ ...boot({ navigator }).readNavigator() });
        assert.deepEqual(read({ hardwareConcurrency: 4, userAgent: 'pi' }), { hardwareConcurrency: 4, userAgent: 'pi' });
        assert.deepEqual(read({}), { hardwareConcurrency: 0, userAgent: '' });
    });

    it('reads the map tier of an element', () => {
        const { mapLayoutTier } = boot({
            getComputedStyle: (el) => ({ getPropertyValue: (name) => name === '--map-tier' ? el.tier : '' }),
        });
        assert.equal(mapLayoutTier({ tier: ' compact ' }), 'compact');
        assert.equal(mapLayoutTier(null), '');
        assert.equal(boot({ getComputedStyle: () => { throw new Error('detached'); } }).mapLayoutTier({}), '');
    });
});

describe('onaReloadWouldFail', () => {
    /** The answer for a fetch of `respond`, and what the fetch was given. */
    async function probe(respond) {
        const timers = [];
        const cleared = [];
        let request;
        const context = boot({
            AbortController,
            setTimeout: (fn, ms) => timers.push({ fn, ms }),
            clearTimeout: (id) => cleared.push(id),
            fetch: (url, init) => {
                request = { url, init };
                return respond(init, timers);
            },
        });
        const failed = await context.onaReloadWouldFail();
        assert.deepEqual(cleared, [1]);
        return { failed, request, timers };
    }
    const answers = (status) => () => Promise.resolve({ status });

    it('asks the server for the page, past every cache', async () => {
        const { failed, request } = await probe(answers(200));
        assert.equal(failed, false);
        assert.equal(request.url, 'http://boat/signalk-onaplotter/');
        assert.equal(request.init.cache, 'no-store');
        assert.equal(request.init.redirect, 'manual');
    });

    it('counts a 5xx as failing and a redirect as an answer', async () => {
        assert.equal((await probe(answers(500))).failed, true);
        // What fetch gives for a redirect it was told not to follow.
        assert.equal((await probe(answers(0))).failed, false);
    });

    it('counts no answer as failing', async () => {
        assert.equal((await probe(() => Promise.reject(new TypeError('Failed to fetch')))).failed, true);
    });

    it('gives up after 5 seconds', async () => {
        const { failed, timers } = await probe((init, pending) => new Promise((_, reject) => {
            init.signal.addEventListener('abort', () => reject(init.signal.reason));
            queueMicrotask(pending[0].fn);
        }));
        assert.equal(failed, true);
        assert.equal(timers[0].ms, 5000);
    });
});
