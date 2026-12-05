// Tests for hudLayout.js. Covers the stack heights the bottom corner
// HUD cards and the Layers panel are lifted by.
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

// Minimal DOM + observer stand-ins: a map div inside a .map-container
// that holds a .hud-stack-bc and, unless brHeight is null, a
// .hud-stack-br of the given heights. `children` is mutable: push
// fakeBar()s to model the edit panels Blazor renders into the container.
function fakeStack(height) {
    return { height, getBoundingClientRect() { return { height: this.height }; } };
}
function fakeBar(height, ...classes) {
    return { ...fakeStack(height), classes: ['route-edit-bar', ...classes] };
}
// The one bar selector hudLayout.js uses, evaluated over the fake
// container's direct children.
const EDIT_BAR_SELECTOR = ':scope > .route-edit-bar:not(.anchor-edit-bar)';
function firstEditBar(children) {
    return children.find(c => c.classes.includes('route-edit-bar')
        && !c.classes.includes('anchor-edit-bar')) ?? null;
}
function fakeMap(stackHeight, brHeight = null) {
    const props = {};
    const stack = fakeStack(stackHeight);
    const br = brHeight === null ? null : fakeStack(brHeight);
    const container = {
        style: { setProperty: (k, v) => { props[k] = v; } },
        children: [],
        querySelector: (sel) => (sel === '.hud-stack-bc' ? stack
            : sel === '.hud-stack-br' ? br
            : sel === EDIT_BAR_SELECTOR ? firstEditBar(container.children) : null),
    };
    const mapElement = { closest: (sel) => (sel === '.map-container' ? container : null) };
    return { mapElement, container, stack, br, props };
}

function installObserverStub() {
    const observers = [];
    globalThis.ResizeObserver = class {
        constructor(cb) { this.cb = cb; this.disconnected = false; observers.push(this); }
        observe(el) { this.target ??= el; (this.targets ??= []).push(el); }
        unobserve(el) { this.targets = this.targets.filter(t => t !== el); }
        disconnect() { this.disconnected = true; }
    };
    const mutationObservers = [];
    globalThis.MutationObserver = class {
        constructor(cb) { this.cb = cb; this.disconnected = false; mutationObservers.push(this); }
        observe(el, opts) { this.target = el; this.opts = opts; }
        disconnect() { this.disconnected = true; }
    };
    observers.mutation = mutationObservers;
    globalThis.getComputedStyle = () => ({ rowGap: '8px' });
    return observers;
}

describe('observeBottomStack', () => {
    afterEach(() => {
        detachBottomStack();
        delete globalThis.ResizeObserver;
        delete globalThis.MutationObserver;
        delete globalThis.getComputedStyle;
    });

    it('is a no-op without a map container', () => {
        assert.doesNotThrow(() => observeBottomStack(null));
        assert.doesNotThrow(() => observeBottomStack({}));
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

    it('publishes the bottom-right stack for the Layers panel', () => {
        // Desktop with the HDG card bottom right: the panel opens above it.
        const observers = installObserverStub();
        const { mapElement, br, props } = fakeMap(0, 108);
        observeBottomStack(mapElement);
        assert.equal(props['--bc-stack-h'], '0px');
        assert.equal(props['--br-stack-h'], '116px');
        assert.equal(observers.length, 1);
        assert.equal(observers[0].targets.length, 2);

        br.height = 0;
        observers[0].cb();
        assert.equal(props['--br-stack-h'], '0px');
    });

    it('is a no-op without any stack', () => {
        const observers = installObserverStub();
        const container = { style: { setProperty() {} }, querySelector: () => null };
        observeBottomStack({ closest: () => container });
        assert.equal(observers.length, 0);
    });

    it('re-attaching disconnects the previous observer', () => {
        const observers = installObserverStub();
        observeBottomStack(fakeMap(10).mapElement);
        observeBottomStack(fakeMap(20).mapElement);
        assert.equal(observers.length, 2);
        assert.equal(observers[0].disconnected, true);
        assert.equal(observers[1].disconnected, false);
        assert.equal(observers.mutation[0].disconnected, true);
        assert.equal(observers.mutation[1].disconnected, false);
        detachBottomStack();
        assert.equal(observers[1].disconnected, true);
        assert.equal(observers.mutation[1].disconnected, true);
    });

    it('publishes no edit bar offset outside edit mode', () => {
        installObserverStub();
        const { mapElement, props } = fakeMap(0, 108);
        observeBottomStack(mapElement);
        assert.equal(props['--edit-bar-h'], '0px');
    });

    it('tracks the edit bar as it comes and goes', () => {
        // Phone portrait: the wrapped edit bar is 112 px tall.
        const observers = installObserverStub();
        const { mapElement, container, props } = fakeMap(0, 108);
        observeBottomStack(mapElement);
        const mutations = observers.mutation[0];
        assert.equal(mutations.target, container);
        assert.deepEqual(mutations.opts, { childList: true });

        // Edit mode starts: Blazor adds the bar to the container.
        const bar = fakeBar(112);
        container.children.push(bar);
        mutations.cb();
        assert.equal(props['--edit-bar-h'], '120px');
        assert.ok(observers[0].targets.includes(bar));

        // The bar wraps onto one row (landscape): resize republishes.
        bar.height = 62;
        observers[0].cb();
        assert.equal(props['--edit-bar-h'], '70px');

        // Save / Cancel: the bar leaves, the offset drops and the
        // detached bar is no longer observed.
        container.children = [];
        mutations.cb();
        assert.equal(props['--edit-bar-h'], '0px');
        assert.ok(!observers[0].targets.includes(bar));
    });

    it('ignores the anchor panel bar, which shares the edit bar styling', () => {
        // Anchor panel open (66 px) while a route is being edited (112 px).
        const observers = installObserverStub();
        const { mapElement, container, props } = fakeMap(0, 108);
        const anchorBar = fakeBar(66, 'anchor-edit-bar');
        container.children.push(anchorBar);
        observeBottomStack(mapElement);
        assert.equal(props['--edit-bar-h'], '0px');

        const routeBar = fakeBar(112);
        container.children.push(routeBar);
        observers.mutation[0].cb();
        assert.equal(props['--edit-bar-h'], '120px');
        assert.ok(!observers[0].targets.includes(anchorBar));
    });

    it('follows a bar replaced in one mutation (route edit to polygon edit)', () => {
        const observers = installObserverStub();
        const { mapElement, container, props } = fakeMap(0, 108);
        const routeBar = fakeBar(112);
        container.children.push(routeBar);
        observeBottomStack(mapElement);
        assert.equal(props['--edit-bar-h'], '120px');

        // Starting a polygon edit cancels the route edit in the same
        // render: one mutation swaps the bars.
        const polygonBar = fakeBar(62);
        container.children = [polygonBar];
        observers.mutation[0].cb();
        assert.equal(props['--edit-bar-h'], '70px');
        assert.ok(!observers[0].targets.includes(routeBar));
        assert.ok(observers[0].targets.includes(polygonBar));
    });
});
