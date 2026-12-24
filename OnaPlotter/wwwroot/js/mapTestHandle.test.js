// Tests for mapTestHandle.js: installing and removing window.__onaMap.
// The handle's own answers are glRenderer's and glCamera's tests.
// Run with: node --test OnaPlotter/wwwroot/js/mapTestHandle.test.js

import { describe, it, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { installTestHandle, removeTestHandle } from './mapTestHandle.js';

describe('installTestHandle / removeTestHandle', () => {
    afterEach(() => { delete globalThis.__onaMap; });

    it('installs on window and removes its own handle', () => {
        const handle = {};
        installTestHandle(handle);
        assert.equal(globalThis.__onaMap, handle);
        removeTestHandle(handle);
        assert.equal('__onaMap' in globalThis, false);
    });

    it('a stale map leaving does not remove the next map\'s handle', () => {
        const old = {};
        const next = {};
        installTestHandle(old);
        installTestHandle(next);
        removeTestHandle(old);
        assert.equal(globalThis.__onaMap, next);
    });
});
