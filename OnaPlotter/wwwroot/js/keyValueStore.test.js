// Tests for keyValueStore.js. Run with: node --test OnaPlotter/wwwroot/js/keyValueStore.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { removeIfEquals } from './keyValueStore.js';

function stubStorage(initial) {
    const map = new Map(Object.entries(initial));
    globalThis.localStorage = {
        getItem: k => (map.has(k) ? map.get(k) : null),
        removeItem: k => { map.delete(k); },
    };
    return map;
}

describe('removeIfEquals', () => {
    it('removes a matching value', () => {
        const m = stubStorage({ k: 'a' });
        assert.equal(removeIfEquals('k', 'a'), true);
        assert.equal(m.has('k'), false);
    });

    it("keeps another tab's newer value", () => {
        const m = stubStorage({ k: 'b' });
        assert.equal(removeIfEquals('k', 'a'), false);
        assert.equal(m.get('k'), 'b');
    });

    it('does nothing for a missing key', () => {
        const m = stubStorage({});
        assert.equal(removeIfEquals('k', 'a'), false);
        assert.equal(m.size, 0);
    });
});
