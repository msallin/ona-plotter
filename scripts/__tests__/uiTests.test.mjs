// Guards for OnaPlotter.UiTests that need no browser: where the specs
// take `test` from, and the README's DOM hook contract against
// domHookKinds.js. Run via:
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

describe('UiTests sources', () => {
    // fixtures.js clears the MOBs a spec raised and makes WebKit's
    // screenshots of the chart current.
    it('every spec takes test from fixtures.js', () => {
        for (const name of specs) {
            const src = read(name);
            assert.ok(!src.includes("from '@playwright/test'"), `${name} imports @playwright/test directly`);
            assert.ok(src.includes("from './fixtures.js'"), `${name} does not import ./fixtures.js`);
        }
    });
});

describe('README DOM hook contract', () => {
    // The kind table under "Popup kinds:".
    // Input:  "| `ais` | an AIS target |"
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
