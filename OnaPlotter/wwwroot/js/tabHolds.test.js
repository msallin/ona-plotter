// Tests for tabHolds.js. Run with: node --test OnaPlotter/wwwroot/js/tabHolds.test.js

import { describe, it, mock } from 'node:test';
import assert from 'node:assert/strict';
import { freshModule } from './__tests__/freshModule.mjs';

// Delivers at once to the other channels of its name, as the browser does
// soon after.
const channels = new Set();
const BroadcastChannel = class {
    constructor(name) { this.name = name; this.listeners = new Set(); channels.add(this); }
    addEventListener(_, listener) { this.listeners.add(listener); }
    removeEventListener(_, listener) { this.listeners.delete(listener); }
    postMessage(data) {
        for (const c of channels) if (c !== this && c.name === this.name) c.listeners.forEach((l) => l({ data }));
    }
};
mock.timers.enable({ apis: ['setTimeout'] });

// Each tab has a module of its own.
const MODULE = new URL('./tabHolds.js', import.meta.url);
const tab = () => freshModule(MODULE, { BroadcastChannel, setTimeout });
const asked = async (t, name) => {
    const held = t.heldElsewhere(name, 500);
    mock.timers.tick(500);
    return [...await held];
};

describe('tabHolds', () => {
    it('tells what the other tabs hold now, not what this one does', async () => {
        const [a, b, c] = [tab(), tab(), tab()];
        a.setHeld('t', ['edit-1', 'edit-2']);
        b.setHeld('t', ['edit-3']);
        c.setHeld('t', ['mine']);
        assert.deepEqual((await asked(c, 't')).sort(), ['edit-1', 'edit-2', 'edit-3']);

        a.setHeld('t', []);
        assert.deepEqual(await asked(c, 't'), ['edit-3']);
    });

    it('keeps names apart', async () => {
        const [a, b] = [tab(), tab()];
        a.setHeld('one', ['x']);
        assert.deepEqual(await asked(b, 'two'), []);
    });
});
