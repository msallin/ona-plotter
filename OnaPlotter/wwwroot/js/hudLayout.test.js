// Tests for hudLayout.js. Covers the offset the bottom corner HUD
// cards need above the bottom-centre stack.
// Run with: node --test OnaPlotter/wwwroot/js/hudLayout.test.js

import { describe, it, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { bottomStackOffset, observeBottomStack, detachBottomStack } from './hudLayout.js';

describe('bottomStackOffset', () => {
    it('is zero for an empty stack', () => {
        assert.equal(bottomStackOffset(0, 8), 0);
    });

    it('is zero for negative or missing heights', () => {
        assert.equal(bottomStackOffset(-5, 8), 0);
        assert.equal(bottomStackOffset(NaN, 8), 0);
        assert.equal(bottomStackOffset(undefined, 8), 0);
    });

    it('adds the gap to a visible stack', () => {
        // Active route card on an iPad: 72 px card + 8 px HUD gap.
        assert.equal(bottomStackOffset(72, 8), 80);
    });

    it('rounds fractional layout heights up', () => {
        assert.equal(bottomStackOffset(72.4, 8), 81);
    });

    it('ignores a negative gap', () => {
        assert.equal(bottomStackOffset(50, -4), 50);
    });
});

// Minimal DOM + ResizeObserver stand-ins: a map div inside a
// .map-container that holds a .hud-stack-bc of a given height.
function fakeMap(stackHeight) {
    const props = {};
    const stack = { height: stackHeight, getBoundingClientRect() { return { height: this.height }; } };
    const container = {
        style: { setProperty: (k, v) => { props[k] = v; } },
        querySelector: (sel) => (sel === '.hud-stack-bc' ? stack : null),
    };
    const mapElement = { closest: (sel) => (sel === '.map-container' ? container : null) };
    return { mapElement, stack, props };
}

function installObserverStub() {
    const observers = [];
    globalThis.ResizeObserver = class {
        constructor(cb) { this.cb = cb; this.disconnected = false; observers.push(this); }
        observe(el) { this.target = el; }
        disconnect() { this.disconnected = true; }
    };
    globalThis.getComputedStyle = () => ({ rowGap: '8px' });
    return observers;
}

describe('observeBottomStack', () => {
    afterEach(() => {
        detachBottomStack();
        delete globalThis.ResizeObserver;
        delete globalThis.getComputedStyle;
    });

    it('is a no-op without a map container', () => {
        assert.doesNotThrow(() => observeBottomStack(null));
        assert.doesNotThrow(() => observeBottomStack({}));
    });

    it('is a no-op without ResizeObserver', () => {
        const { mapElement, props } = fakeMap(72);
        observeBottomStack(mapElement);
        assert.deepEqual(props, {});
    });

    it('publishes the stack offset at once and on resize', () => {
        const observers = installObserverStub();
        const { mapElement, stack, props } = fakeMap(72);
        observeBottomStack(mapElement);
        assert.equal(props['--bc-stack-h'], '80px');
        assert.equal(observers[0].target, stack);

        // Route card collapses: the stack empties, corners drop back.
        stack.height = 0;
        observers[0].cb();
        assert.equal(props['--bc-stack-h'], '0px');
    });

    it('re-attaching disconnects the previous observer', () => {
        const observers = installObserverStub();
        observeBottomStack(fakeMap(10).mapElement);
        observeBottomStack(fakeMap(20).mapElement);
        assert.equal(observers.length, 2);
        assert.equal(observers[0].disconnected, true);
        assert.equal(observers[1].disconnected, false);
        detachBottomStack();
        assert.equal(observers[1].disconnected, true);
    });
});
