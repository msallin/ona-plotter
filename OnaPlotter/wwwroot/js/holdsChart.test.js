// Tests for holdsChart.js: C# hears when CSS hides an overlay that is still
// open, and when it shows it again.
// Run with: node --test OnaPlotter/wwwroot/js/holdsChart.test.js

import { describe, it, beforeEach, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { watchShown } from './holdsChart.js';

describe('watchShown', () => {
    let resized;
    let ended;
    beforeEach(() => {
        ended = false;
        globalThis.ResizeObserver = class {
            constructor(cb) { resized = () => cb([], this); }
            observe() {}
            disconnect() { ended = true; }
        };
    });
    afterEach(() => { delete globalThis.ResizeObserver; });

    function watched(width) {
        const marker = { offsetWidth: width, isConnected: true };
        const told = [];
        watchShown(marker, { invokeMethodAsync: (name, shown) => { told.push([name, shown]); return Promise.reject(new Error('closed')); } });
        return { marker, told };
    }

    it('tells of a change only', () => {
        const { marker, told } = watched(1);
        resized();
        assert.deepEqual(told, []);
        marker.offsetWidth = 0;
        resized();
        resized();
        marker.offsetWidth = 1;
        resized();
        assert.deepEqual(told, [['OnShown', false], ['OnShown', true]]);
    });

    it('tells at once of an overlay that is hidden from the start', () => {
        assert.deepEqual(watched(0).told, [['OnShown', false]]);
    });

    it('says nothing of an overlay that closed while this script loaded', () => {
        const told = [];
        watchShown({ offsetWidth: 0, isConnected: false }, { invokeMethodAsync: (...call) => told.push(call) });
        assert.deepEqual(told, []);
    });

    it('ends without a word when the overlay closes', () => {
        const { marker, told } = watched(1);
        marker.isConnected = false;
        marker.offsetWidth = 0;
        resized();
        assert.deepEqual(told, []);
        assert.ok(ended);
    });
});
