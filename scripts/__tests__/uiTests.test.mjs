// Guards for OnaPlotter.UiTests that need no browser: the MAP_ENGINE
// override, the specs' engine-neutral selectors and the README's DOM
// hook contract against domHookKinds.js. Run via:
//   node --test scripts/__tests__/uiTests.test.mjs

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { resolveMapEngine, expectedEngine, withMapEngine } from '../../OnaPlotter.UiTests/mapEngine.js';
import { ATTR, FEATURE, POPUP } from '../../OnaPlotter/wwwroot/js/domHookKinds.js';

const UI_TESTS = fileURLToPath(new URL('../../OnaPlotter.UiTests/', import.meta.url));
const read = (name) => readFileSync(join(UI_TESTS, name), 'utf8');
const sources = readdirSync(UI_TESTS).filter(n => n.endsWith('.js') || n.endsWith('.mjs'));
const specs = sources.filter(n => n.endsWith('.spec.js'));

describe('resolveMapEngine', () => {
    it('unset or empty boots the persisted engine', () => {
        assert.equal(resolveMapEngine(undefined), '');
        assert.equal(resolveMapEngine(''), '');
    });

    it('passes every engine the app knows', () => {
        for (const engine of ['leaflet', 'gl', 'maplibre']) assert.equal(resolveMapEngine(engine), engine);
    });

    it('throws on a misspelt engine the app would ignore', () => {
        assert.throws(() => resolveMapEngine('webgl'), /MAP_ENGINE=webgl/);
        assert.throws(() => resolveMapEngine('GL'), /MAP_ENGINE=GL/);
    });

    it('expects Leaflet on the map when no engine is picked', () => {
        assert.equal(expectedEngine(''), 'leaflet');
        assert.equal(expectedEngine('gl'), 'gl');
    });
});

describe('withMapEngine', () => {
    const base = 'http://localhost:5282/';

    it('leaves the URL alone when no engine is picked', () => {
        assert.equal(withMapEngine('map', base, ''), 'map');
    });

    it('resolves a relative path against the base URL', () => {
        assert.equal(withMapEngine('map', base, 'leaflet'), 'http://localhost:5282/map?mapEngine=leaflet');
        assert.equal(withMapEngine('', base, 'maplibre'), 'http://localhost:5282/?mapEngine=maplibre');
    });

    it('lets Engine A run on CI\'s software rasteriser', () => {
        assert.equal(withMapEngine('map', base, 'gl'), 'http://localhost:5282/map?mapEngine=gl&glSoftware=1');
    });

    it('keeps the subpath of a SignalK webapp base', () => {
        // The deployed shape: the app under /signalk-onaplotter/.
        assert.equal(withMapEngine('map', 'https://boat.local/signalk-onaplotter/', 'gl'),
            'https://boat.local/signalk-onaplotter/map?mapEngine=gl&glSoftware=1');
    });

    it('keeps an existing query and the hash, and replaces an earlier engine', () => {
        assert.equal(withMapEngine('/map?focus=route:1#x', base, 'gl'),
            'http://localhost:5282/map?focus=route%3A1&mapEngine=gl&glSoftware=1#x');
        assert.equal(withMapEngine('map?mapEngine=leaflet', base, 'gl'),
            'http://localhost:5282/map?mapEngine=gl&glSoftware=1');
    });

    it('leaves an absolute URL on its own origin', () => {
        assert.equal(withMapEngine('http://other:1/x', base, 'maplibre'), 'http://other:1/x?mapEngine=maplibre');
    });
});

describe('UiTests sources', () => {
    it('select no Leaflet class', () => {
        for (const name of sources) {
            assert.ok(!read(name).includes('leaflet-'), `${name} names a leaflet-* class; use the DOM hooks`);
        }
    });

    it('every spec takes test from fixtures.js, so MAP_ENGINE reaches it', () => {
        for (const name of specs) {
            const src = read(name);
            assert.ok(!src.includes("from '@playwright/test'"), `${name} imports @playwright/test directly`);
            assert.ok(src.includes("from './fixtures.js'"), `${name} does not import ./fixtures.js`);
        }
    });
});

describe('README DOM hook contract', () => {
    // Kind tables under "Feature kinds:" and "Popup kinds:".
    // Input:  "| `ais-target` | an AIS target's marker |"
    // Yields: "ais-target"
    function kindsUnder(readme, heading) {
        const after = readme.slice(readme.indexOf(heading) + heading.length);
        const table = after.slice(0, after.search(/\n\s*\n(?!\|)/) + 1 || undefined);
        return [...table.matchAll(/^\| `([a-z-]+)` \|/gm)].map(m => m[1]).sort();
    }

    const readme = read('README.md');

    it('lists exactly the feature kinds domHookKinds.js spells', () => {
        assert.deepEqual(kindsUnder(readme, 'Feature kinds:'), Object.values(FEATURE).sort());
    });

    it('lists exactly the popup kinds domHookKinds.js spells', () => {
        assert.deepEqual(kindsUnder(readme, 'Popup kinds:'), Object.values(POPUP).sort());
    });

    // The attribute table's first column: "| `data-ona-map="<engine>"` |",
    // "| `data-ona-zoom-in`, `data-ona-zoom-out` |".
    it('lists exactly the data-ona-* attributes domHookKinds.js spells', () => {
        const table = readme.slice(readme.indexOf('| Attribute |'), readme.indexOf('\n\n', readme.indexOf('| Attribute |')));
        const names = [...table.matchAll(/^\|([^|]*)\|/gm)].flatMap(row => [...row[1].matchAll(/`(data-ona-[a-z-]+)/g)].map(m => m[1]));
        assert.deepEqual(names.sort(), Object.values(ATTR).sort());
    });
});
