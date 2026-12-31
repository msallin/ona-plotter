// Guards for OnaPlotter.UiTests that need no browser: where the specs
// take `test` from, which of them write to the server, that CI runs each of
// them, on a leg with a server where it needs one, that the page walk knows
// every page, and the README's DOM hook contract against domHookKinds.js.
// Run via:
//   node --test scripts/__tests__/uiTests.test.mjs

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { ATTR, POPUP } from '../../OnaPlotter/wwwroot/js/domHookKinds.js';

const UI_TESTS = fileURLToPath(new URL('../../OnaPlotter.UiTests/', import.meta.url));
const read = (name) => readFileSync(join(UI_TESTS, name), 'utf8');
const specs = readdirSync(UI_TESTS).filter(n => n.endsWith('.spec.js'));
/** Whether a test of the spec takes the server `mode` (fixtures.js). */
const says = (name, mode) => new RegExp(`\\bserver: *['"\`]${mode}['"\`]`).test(read(name));

describe('UiTests sources', () => {
    // fixtures.js keeps the server from a spec and makes WebKit's screenshots
    // of the chart current.
    it('every spec takes test from fixtures.js', () => {
        for (const name of specs) {
            const src = read(name);
            assert.ok(!src.includes("from '@playwright/test'"), `${name} imports @playwright/test directly`);
            assert.ok(src.includes("from './fixtures.js'"), `${name} does not import ./fixtures.js`);
        }
    });

    // A test in `write` changes the server for whatever else uses it (README
    // "The server of a test").
    it("only isolation and live-server say server: 'write'", () => {
        assert.deepEqual(specs.filter(name => says(name, 'write')).sort(), ['isolation.spec.js', 'live-server.spec.js']);
    });
});

describe('CI spec lists', () => {
    // screenshots.spec.js renders the App Store images; it tests nothing.
    // boot.spec.js runs through a config of its own (below).
    const NOT_LISTED = ['screenshots', 'boot'];
    const ci = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');

    // The words of a folded block, which ends at the first line indented no
    // deeper than its key. Input: "  SPECS: >-\n    smoke ais\n  CHROMIUM: >-"
    // Yields: ["smoke", "ais"]
    function wordsOf(key) {
        const block = new RegExp(`^( *)${key}: >-\n((?:\\1 +.*\n)+)`, 'm').exec(ci);
        assert.ok(block, `ci.yml has no ${key}: >- block`);
        return block[2].trim().split(/\s+/);
    }

    it('name every spec once', () => {
        const listed = ['SPECS', 'CHROMIUM', 'LIVE', 'INSTALLED'].flatMap(wordsOf);
        const wanted = specs.map(n => n.replace(/\.spec\.js$/, '')).filter(n => !NOT_LISTED.includes(n));
        assert.deepEqual(listed.sort(), wanted.sort());
    });

    // The other legs of `e2e` have no server.
    it('name in LIVE exactly the specs that look at a real server', () => {
        const elsewhere = [...NOT_LISTED, ...wordsOf('INSTALLED')];
        const live = specs.filter(name => says(name, 'live') || says(name, 'write'))
            .map(n => n.replace(/\.spec\.js$/, '')).filter(n => !elsewhere.includes(n));
        assert.deepEqual(wordsOf('LIVE').sort(), live.sort());
    });

    it('start the package before it is handed on', () => {
        const START = 'uses: ./.github/actions/boot-package';
        for (const [workflow, handOver] of [['ci', 'name: Upload webapp bundle'], ['publish', 'npm publish "']]) {
            const yaml = readFileSync(new URL(`../../.github/workflows/${workflow}.yml`, import.meta.url), 'utf8');
            const [start, handedOn] = [yaml.indexOf(START), yaml.indexOf(handOver)];
            assert.ok(start >= 0 && start < handedOn, `${workflow}.yml: '${START}' stands before '${handOver}'`);
        }
    });
});

describe('the page walk of smoke.spec.js', () => {
    // The routes: a page's `@page "/wind"` is the walk's 'wind', `@page "/"`
    // its ''.
    const pages = fileURLToPath(new URL('../../OnaPlotter/Components/Pages/', import.meta.url));
    const declared = readdirSync(pages).filter(n => n.endsWith('.razor'))
        .flatMap(n => [...readFileSync(join(pages, n), 'utf8').matchAll(/^@page "\/([^"]*)"/gm)].map(m => m[1]));

    it('lists every page', () => {
        const list = /^const ROUTES = \[([^\]]*)\]/m.exec(read('smoke.spec.js'));
        assert.ok(list, 'smoke.spec.js has no `const ROUTES = [...]`');
        const listed = [...list[1].matchAll(/'([^']*)'/g)].map(m => m[1]);
        assert.deepEqual(listed.sort(), declared.sort());
    });
});

describe('README DOM hook contract', () => {
    // The kind table under "Popup kinds:". Input: "| `ais` | an AIS target |"
    // Yields: "ais"
    function kindsUnder(readme, heading) {
        const after = readme.slice(readme.indexOf(heading) + heading.length);
        const table = after.slice(0, after.search(/\n\s*\n(?!\|)/) + 1 || undefined);
        return [...table.matchAll(/^\| `([a-z-]+)` \|/gm)].map(m => m[1]).sort();
    }

    const readme = read('README.md');

    it('lists exactly the popup kinds domHookKinds.js spells', () => {
        assert.deepEqual(kindsUnder(readme, 'Popup kinds:'), Object.values(POPUP).sort());
    });

    // The attribute table's first column: "| `data-ona-map` |",
    // "| `data-ona-zoom-in`, `data-ona-zoom-out` |".
    it('lists exactly the data-ona-* attributes domHookKinds.js spells', () => {
        const table = readme.slice(readme.indexOf('| Attribute |'), readme.indexOf('\n\n', readme.indexOf('| Attribute |')));
        const names = [...table.matchAll(/^\|([^|]*)\|/gm)].flatMap(row => [...row[1].matchAll(/`(data-ona-[a-z-]+)/g)].map(m => m[1]));
        assert.deepEqual(names.sort(), Object.values(ATTR).sort());
    });
});
