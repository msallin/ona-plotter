// Tests for platform/themeApply.js: the OS colour-scheme listener that
// MainLayout gates the palette on, what setTheme writes for "system", and
// that index.html's boot script writes the same before the app runs.
// Run with: node --test OnaPlotter/wwwroot/js/themeApply.test.js

import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { THEMES } from './themeClasses.js';

// A prefers-color-scheme the test flips, like the OS at sunset.
class FakeScheme {
    constructor() { this.dark = false; this.lists = new Map(); }
    matchMedia(query) {
        const scheme = this;
        const wantDark = query.includes('dark');
        if (!this.lists.has(query)) {
            const listeners = new Set();
            this.lists.set(query, {
                listeners,
                get matches() { return wantDark === scheme.dark; },
                addEventListener(type, fn) { if (type === 'change') listeners.add(fn); },
                removeEventListener(type, fn) { if (type === 'change') listeners.delete(fn); },
            });
        }
        return this.lists.get(query);
    }
    flip(dark) {
        this.dark = dark;
        for (const mql of this.lists.values()) {
            for (const fn of [...mql.listeners]) fn({ matches: mql.matches });
        }
    }
    listenerCount() {
        let n = 0;
        for (const mql of this.lists.values()) n += mql.listeners.size;
        return n;
    }
}

function fakeHtml() {
    const classes = new Set();
    const attrs = new Map();
    return {
        classes,
        attrs,
        classList: {
            add: (c) => classes.add(c),
            remove: (c) => classes.delete(c),
            toggle: (c, on) => { if (on) classes.add(c); else classes.delete(c); },
        },
        setAttribute: (k, v) => attrs.set(k, v),
    };
}

let scheme;
let html;
let mod;

beforeEach(async () => {
    scheme = new FakeScheme();
    html = fakeHtml();
    globalThis.window = { matchMedia: (q) => scheme.matchMedia(q) };
    globalThis.document = { documentElement: html };
    mod ??= await import('./platform/themeApply.js');
});

afterEach(() => {
    mod.unobserveSystemScheme();
    delete globalThis.window;
    delete globalThis.document;
});

describe('observeSystemScheme', () => {
    it('reports every OS flip to C# and returns the scheme now', () => {
        const calls = [];
        const ref = { invokeMethodAsync: (m, dark) => { calls.push([m, dark]); return Promise.resolve(); } };
        scheme.dark = true;

        assert.equal(mod.observeSystemScheme(ref, 'OnSystemColorSchemeChanged'), true);
        scheme.flip(false);
        scheme.flip(true);

        assert.deepEqual(calls, [['OnSystemColorSchemeChanged', false], ['OnSystemColorSchemeChanged', true]]);
    });

    it('holds one listener however often it is called, none after unobserve', () => {
        const ref = { invokeMethodAsync: () => Promise.resolve() };
        mod.observeSystemScheme(ref, 'm');
        mod.observeSystemScheme(ref, 'm');
        assert.equal(scheme.listenerCount(), 1);
        mod.unobserveSystemScheme();
        assert.equal(scheme.listenerCount(), 0);
    });

    it('setTheme installs no listener of its own: an OS flip reaches only C#', () => {
        mod.setTheme('system');
        mod.setTheme('dark');
        mod.setTheme('system');
        assert.equal(scheme.listenerCount(), 0);
    });

    it('a rejected upcall is swallowed, not left unhandled', async () => {
        const unhandled = [];
        const onUnhandled = (reason) => unhandled.push(reason);
        process.on('unhandledRejection', onUnhandled);
        try {
            const ref = { invokeMethodAsync: () => Promise.reject(new Error('There is no tracked object')) };
            mod.observeSystemScheme(ref, 'OnSystemColorSchemeChanged');
            scheme.flip(true);
            await new Promise((r) => setImmediate(r));
            await new Promise((r) => setImmediate(r));
            assert.deepEqual(unhandled, []);
        } finally {
            process.off('unhandledRejection', onUnhandled);
        }
    });

    it('without matchMedia it reports light and listens to nothing', () => {
        globalThis.window = {};
        assert.equal(mod.observeSystemScheme({ invokeMethodAsync: () => Promise.resolve() }, 'm'), false);
    });
});

describe('one colour-scheme query', () => {
    it('setTheme and the scheme listener read the same media query', () => {
        mod.setTheme('system');
        mod.observeSystemScheme({ invokeMethodAsync: () => Promise.resolve() }, 'm');
        assert.deepEqual([...scheme.lists.keys()], [mod.DARK_SCHEME_QUERY]);
        assert.equal(mod.DARK_SCHEME_QUERY, '(prefers-color-scheme: dark)');
    });

    it('a browser with no preference is light for data-bs-theme and the class alike', () => {
        // Neither "dark" nor "light" matches: both outputs follow the one query.
        globalThis.window = { matchMedia: () => ({ matches: false }) };
        mod.setTheme('system');
        assert.equal(html.attrs.get('data-bs-theme'), 'light');
        assert.equal(html.classes.has('theme-effective-light'), true);
    });
});

describe('setTheme("system")', () => {
    it('follows the OS scheme in data-bs-theme and the effective-light class', () => {
        scheme.dark = true;
        mod.setTheme('system');
        assert.equal(html.attrs.get('data-bs-theme'), 'dark');
        assert.equal(html.classes.has('theme-effective-light'), false);

        scheme.dark = false;
        mod.setTheme('system');
        assert.equal(html.attrs.get('data-bs-theme'), 'light');
        assert.equal(html.classes.has('theme-effective-light'), true);
        assert.equal(html.classes.has('theme-system'), true);
    });
});

describe('the palette classes', () => {
    it('setTheme leaves exactly the class of the theme, "system" for an unknown one', () => {
        for (const theme of ['light', 'dark', 'system', 'high-contrast', 'bogus']) {
            mod.setTheme(theme);
            const classes = [...html.classes].filter((c) => c.startsWith('theme-') && c !== 'theme-effective-light');
            assert.deepEqual(classes, [`theme-${theme === 'bogus' ? 'system' : theme}`]);
        }
    });

    it('setNightMode toggles the night class', () => {
        mod.setNightMode(true);
        assert.equal(html.classes.has('night-mode-global'), true);
        mod.setNightMode(false);
        assert.equal(html.classes.has('night-mode-global'), false);
    });
});

describe('the boot script of index.html', () => {
    const page = readFileSync(new URL('../index.html', import.meta.url), 'utf8');
    const script = [...page.matchAll(/<script>([\s\S]*?)<\/script>/g)]
        .map((m) => m[1]).find((source) => source.includes('data-bs-theme'));

    /** What the boot script writes on <html> for the stored values. */
    function boot(stored) {
        const booted = fakeHtml();
        vm.runInNewContext(script, {
            window: globalThis.window,
            document: { documentElement: booted },
            localStorage: { getItem: (key) => stored[key] ?? null },
        });
        return booted;
    }

    it('paints what the app will set, for every theme, scheme and night mode', () => {
        for (const theme of [...THEMES, 'sepia', null]) {
            for (const dark of [false, true]) {
                for (const night of [false, true]) {
                    scheme.dark = dark;
                    const booted = boot({ 'ona.theme.v1': theme, 'ona.nightMode.v1': String(night) });
                    html.classes.clear();
                    mod.setNightMode(night);
                    mod.setTheme(night ? 'dark' : theme);

                    const of = `${theme}, OS ${dark ? 'dark' : 'light'}, night ${night}`;
                    assert.deepEqual([...booted.classes].sort(), [...html.classes].sort(), of);
                    assert.equal(booted.attrs.get('data-bs-theme'), html.attrs.get('data-bs-theme'), of);
                }
            }
        }
    });

    it('paints dark where storage cannot be read', () => {
        const booted = fakeHtml();
        vm.runInNewContext(script, {
            document: { documentElement: booted },
            localStorage: { getItem: () => { throw new Error('SecurityError'); } },
        });
        assert.equal(booted.attrs.get('data-bs-theme'), 'dark');
    });
});
