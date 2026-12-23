// Tests for keyValueStore.js. Run with: node --test OnaPlotter/wwwroot/js/keyValueStore.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { getMany, replaceIfEquals } from './keyValueStore.js';

function stubStorage(initial) {
    const map = new Map(Object.entries(initial));
    globalThis.localStorage = {
        getItem: k => (map.has(k) ? map.get(k) : null),
        setItem: (k, v) => { map.set(k, v); },
        removeItem: k => { map.delete(k); },
    };
    return map;
}

describe('getMany', () => {
    it('returns the values in the order of the keys, null for a missing one', () => {
        stubStorage({ a: '1', b: '', c: '3' });
        assert.deepEqual(getMany(['c', 'gone', 'b']), ['3', null, '']);
        assert.deepEqual(getMany([]), []);
    });

    it('throws when the storage is blocked, so that C# learns of it', () => {
        globalThis.localStorage = { getItem: () => { throw new Error('SecurityError'); } };
        assert.throws(() => getMany(['a']), /SecurityError/);
    });
});

describe('replaceIfEquals', () => {
    it('writes over a matching value, null removing it', () => {
        const m = stubStorage({ k: 'a' });
        assert.equal(replaceIfEquals('k', 'a', 'b'), true);
        assert.equal(m.get('k'), 'b');
        assert.equal(replaceIfEquals('k', 'b', null), true);
        assert.equal(m.has('k'), false);
    });

    it("keeps another tab's newer value", () => {
        const m = stubStorage({ k: 'b' });
        assert.equal(replaceIfEquals('k', 'a', null), false);
        assert.equal(replaceIfEquals('k', null, 'c'), false);
        assert.equal(m.get('k'), 'b');
    });

    it('takes a missing key as null', () => {
        const m = stubStorage({});
        assert.equal(replaceIfEquals('k', 'a', 'b'), false);
        assert.equal(replaceIfEquals('k', null, 'b'), true);
        assert.equal(m.get('k'), 'b');
    });
});
