// Tests for hudLayout.js. Covers the stack heights the bottom corner
// HUD cards are lifted by and the Layers button offset the Layers panel
// opens from.
// Run with: node --test OnaPlotter/wwwroot/js/hudLayout.test.js

import { describe, it, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { bottomStackOffset, sideStackOffset, anchorRightOffset, observeBottomStack, detachBottomStack } from './hudLayout.js';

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

describe('sideStackOffset', () => {
    it('is zero without cards', () => {
        assert.equal(sideStackOffset([], 8), 0);
    });

    it('is zero when every card is hidden', () => {
        // Editing hides the corner cards (display: none, zero wide).
        assert.equal(sideStackOffset([0, 0], 8), 0);
    });

    it('ignores negative or missing widths', () => {
        assert.equal(sideStackOffset([-5, NaN, undefined], 8), 0);
    });

    it('takes the widest card plus the gap, rounded up', () => {
        // Phone landscape: heading compass (86 px) under the full
        // autopilot card (265.6 px) + 8 px HUD gap.
        assert.equal(sideStackOffset([265.6, 86], 8), 274);
    });
});

describe('anchorRightOffset', () => {
    it('is zero for non-finite edges', () => {
        assert.equal(anchorRightOffset(NaN, 890), 0);
        assert.equal(anchorRightOffset(1280, undefined), 0);
        assert.equal(anchorRightOffset(Infinity, 890), 0);
        assert.equal(anchorRightOffset(1280, -Infinity), 0);
    });

    it('is the distance from the map edge in to the button edge', () => {
        // Notebook (1440 x 900, sidebar open): 1280 px map, the centred
        // bar's Layers button ends at 890 px.
        assert.equal(anchorRightOffset(1280, 890), 390);
    });

    it('rounds fractional layout edges', () => {
        assert.equal(anchorRightOffset(1280.4, 889.8), 391);
        assert.equal(anchorRightOffset(1280.2, 890), 390);
    });

    it('is zero when the button pokes past the map edge', () => {
        assert.equal(anchorRightOffset(800, 810), 0);
    });

    it('is zero when the button ends on the map edge', () => {
        assert.equal(anchorRightOffset(800, 800), 0);
    });
});

// Minimal DOM + observer stand-ins: a map div inside a .map-container
// that holds a .hud-stack-bc and, unless brHeight is null, a
// .hud-stack-br of the given heights. `children` is mutable: push
// fakeBar()s to model the edit panels Blazor renders into the container.
function fakeStack(height) {
    return { height, children: [], getBoundingClientRect() { return { height: this.height }; } };
}
function fakeCard(width) {
    return { width, getBoundingClientRect() { return { width: this.width }; } };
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
const SAFETY_STRIP_SELECTOR = ':scope > .hud-safety-strip';
function fakeStrip(height) {
    return { ...fakeStack(height), classes: ['hud-safety-strip'] };
}
// The control bar and its Layers button. `buttonRight` is the button's
// right edge in px; null leaves the bar without a Layers button.
function fakeControlBar(buttonRight) {
    const button = buttonRight === null ? null
        : { right: buttonRight, getBoundingClientRect() { return { right: this.right }; } };
    return {
        button,
        querySelector: (sel) => (sel === '.ctrl-btn-layers' ? button : null),
    };
}
// `left: true` adds the two left corner stacks (.hud-stack-bl / -tl).
// `controlBar` is a fakeControlBar() or null (no bar rendered); the
// container's right edge is `right` px (mutable: `container.right`).
function fakeMap(stackHeight, brHeight = null, { left = false, controlBar = null, right = 1280 } = {}) {
    const props = {};
    const stack = fakeStack(stackHeight);
    const br = brHeight === null ? null : fakeStack(brHeight);
    const bl = left ? fakeStack(56) : null;
    const tl = left ? fakeStack(97) : null;
    const container = {
        right,
        controlBar,
        style: {
            setProperty: (k, v) => { props[k] = v; },
            removeProperty: (k) => { delete props[k]; },
        },
        children: [],
        getBoundingClientRect() { return { right: this.right }; },
        querySelector: (sel) => (sel === '.hud-stack-bc' ? stack
            : sel === '.hud-stack-br' ? br
            : sel === '.hud-stack-bl' ? bl
            : sel === '.hud-stack-tl' ? tl
            : sel === '.map-controls' ? container.controlBar
            : sel === EDIT_BAR_SELECTOR ? firstEditBar(container.children)
            : sel === SAFETY_STRIP_SELECTOR ? container.children.find(c => c.classes.includes('hud-safety-strip')) ?? null
            : null),
    };
    const mapElement = { closest: (sel) => (sel === '.map-container' ? container : null) };
    return { mapElement, container, stack, br, bl, tl, props };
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
        observe(el, opts) { this.target ??= el; this.opts ??= opts; (this.targets ??= []).push(el); }
        disconnect() { this.disconnected = true; }
    };
    observers.mutation = mutationObservers;
    globalThis.getComputedStyle = () => ({ rowGap: '8px' });
    // Resize publishes wait for the next animation frame: the stub queues
    // frames like a browser, `observers.frames.flush()` runs them.
    const frames = { queue: new Map(), next: 1, cancelled: [] };
    frames.flush = () => {
        const due = [...frames.queue.values()];
        frames.queue.clear();
        for (const cb of due) cb();
    };
    globalThis.requestAnimationFrame = (cb) => {
        const id = frames.next++;
        frames.queue.set(id, cb);
        return id;
    };
    globalThis.cancelAnimationFrame = (id) => { frames.cancelled.push(id); frames.queue.delete(id); };
    observers.frames = frames;
    return observers;
}

/** Delivers a resize to the first ResizeObserver and runs the frame it
 * schedules, so the test reads what the next frame publishes. */
function fireResize(observers) {
    observers[0].cb();
    observers.frames.flush();
}

describe('observeBottomStack', () => {
    afterEach(() => {
        detachBottomStack();
        delete globalThis.ResizeObserver;
        delete globalThis.MutationObserver;
        delete globalThis.getComputedStyle;
        delete globalThis.requestAnimationFrame;
        delete globalThis.cancelAnimationFrame;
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
        fireResize(observers);
        assert.equal(props['--bc-stack-h'], '0px');
    });

    it('publishes a resize on the next frame, once per frame', () => {
        // Writing inside the ResizeObserver delivery would resize the
        // centre stack in the same frame (a reported ResizeObserver loop).
        const observers = installObserverStub();
        const { mapElement, stack, props } = fakeMap(72);
        observeBottomStack(mapElement);
        assert.equal(props['--bc-stack-h'], '80px', 'the first publish is at once');

        stack.height = 40;
        observers[0].cb();
        observers[0].cb();
        assert.equal(props['--bc-stack-h'], '80px', 'nothing written inside the delivery');
        assert.equal(observers.frames.queue.size, 1, 'two resizes, one frame');
        observers.frames.flush();
        assert.equal(props['--bc-stack-h'], '48px');

        // The next resize gets a frame of its own.
        stack.height = 0;
        observers[0].cb();
        assert.equal(observers.frames.queue.size, 1);
        observers.frames.flush();
        assert.equal(props['--bc-stack-h'], '0px');
    });

    it('a child added publishes at once', () => {
        const observers = installObserverStub();
        const { mapElement, container, props } = fakeMap(0);
        observeBottomStack(mapElement);
        container.children.push(fakeStrip(64));
        observers.mutation[0].cb();
        assert.equal(props['--safety-strip-h'], '72px');
        assert.equal(observers.frames.queue.size, 0);
    });

    it('detaching cancels a pending frame', () => {
        const observers = installObserverStub();
        const { mapElement, stack, props } = fakeMap(72);
        observeBottomStack(mapElement);
        stack.height = 0;
        observers[0].cb();
        detachBottomStack();
        assert.equal(observers.frames.cancelled.length, 1);
        observers.frames.flush();
        assert.equal(props['--bc-stack-h'], '80px', 'no publish after detach');
    });

    it('publishes the bottom-right stack height', () => {
        // Desktop with the HDG card bottom right: the edit-mode waypoint
        // list keeps clear of it.
        const observers = installObserverStub();
        const { mapElement, container, stack, br, props } = fakeMap(0, 108);
        observeBottomStack(mapElement);
        assert.equal(props['--bc-stack-h'], '0px');
        assert.equal(props['--br-stack-h'], '116px');
        assert.equal(observers.length, 1);
        assert.equal(observers[0].targets.length, 3);
        for (const el of [stack, br, container]) assert.ok(observers[0].targets.includes(el));

        br.height = 0;
        fireResize(observers);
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
        fireResize(observers);
        assert.equal(props['--edit-bar-h'], '70px');

        // Save / Cancel: the bar leaves, the offset drops and the
        // detached bar is no longer observed.
        container.children = [];
        mutations.cb();
        assert.equal(props['--edit-bar-h'], '0px');
        assert.ok(!observers[0].targets.includes(bar));
    });

    it('tracks the editing safety strip as it comes and goes', () => {
        // Phone portrait: the depth + SOG strip is 92 px tall while editing.
        const observers = installObserverStub();
        const { mapElement, container, props } = fakeMap(0, 108);
        observeBottomStack(mapElement);
        assert.equal(props['--safety-strip-h'], '0px');

        const strip = fakeStrip(92);
        container.children.push(fakeBar(112), strip);
        observers.mutation[0].cb();
        assert.equal(props['--safety-strip-h'], '100px');
        assert.equal(props['--edit-bar-h'], '120px');
        assert.ok(observers[0].targets.includes(strip));

        // Short map: the readouts go side by side.
        strip.height = 46;
        fireResize(observers);
        assert.equal(props['--safety-strip-h'], '54px');

        container.children = [];
        observers.mutation[0].cb();
        assert.equal(props['--safety-strip-h'], '0px');
        assert.ok(!observers[0].targets.includes(strip));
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

    it('publishes the widest bottom-right card and follows its width', () => {
        // Phone landscape: the full autopilot card above the compass.
        const observers = installObserverStub();
        const { mapElement, br, props } = fakeMap(0, 247);
        const autopilot = fakeCard(266);
        const compass = fakeCard(86);
        br.children.push(autopilot, compass);
        observeBottomStack(mapElement);
        assert.equal(props['--br-stack-w'], '274px');
        assert.ok(observers[0].targets.includes(autopilot));
        assert.ok(observers[0].targets.includes(compass));
        assert.ok(observers.mutation[0].targets.includes(br));

        // A card swapped for another of the same height: only the
        // corner's child list changes.
        const radar = fakeCard(250);
        br.children.splice(1, 1, radar);
        observers.mutation[0].cb();
        assert.equal(props['--br-stack-w'], '274px');
        assert.ok(observers[0].targets.includes(radar));
        assert.ok(!observers[0].targets.includes(compass));
        br.children.splice(1, 1, compass);
        observers.mutation[0].cb();

        // A card that only changes width republishes through its own
        // observation (the zero-wide stack does not resize).
        autopilot.width = 236;
        fireResize(observers);
        assert.equal(props['--br-stack-w'], '244px');

        // The autopilot card leaves: it is no longer observed and the
        // compass alone sets the width.
        br.children.splice(0, 1);
        fireResize(observers);
        assert.equal(props['--br-stack-w'], '94px');
        assert.ok(!observers[0].targets.includes(autopilot));
    });

    it('publishes no corner width without that stack', () => {
        // CSS reads the missing property as 0 (var fallback).
        installObserverStub();
        const { mapElement, props } = fakeMap(72);
        observeBottomStack(mapElement);
        assert.equal(props['--br-stack-w'], undefined);
        assert.equal(props['--bl-stack-w'], undefined);
        assert.equal(props['--tl-stack-w'], undefined);
    });

    it('publishes the widest left corner cards and follows them', () => {
        // Phone landscape: SOG/COG top left, depth bottom left; the helm
        // taps the depth card and it expands.
        const observers = installObserverStub();
        const { mapElement, bl, tl, props } = fakeMap(100, 247, { left: true });
        const depth = fakeCard(73);
        const sog = fakeCard(82);
        bl.children.push(depth);
        tl.children.push(sog);
        observeBottomStack(mapElement);
        assert.equal(props['--bl-stack-w'], '81px');
        assert.equal(props['--tl-stack-w'], '90px');
        assert.equal(props['--br-stack-w'], '0px');
        assert.ok(observers[0].targets.includes(depth));
        assert.ok(observers[0].targets.includes(sog));
        assert.ok(observers.mutation[0].targets.includes(bl));
        assert.ok(observers.mutation[0].targets.includes(tl));

        depth.width = 140;
        fireResize(observers);
        assert.equal(props['--bl-stack-w'], '148px');
    });

    it('publishes the Layers button offset at attach and observes bar and map', () => {
        // Notebook (1440 x 900, sidebar open): 1280 px map, Layers button
        // ends 390 px in from its right edge.
        const observers = installObserverStub();
        const controlBar = fakeControlBar(890);
        const { mapElement, container, props } = fakeMap(0, 108, { controlBar });
        observeBottomStack(mapElement);
        assert.equal(props['--layers-btn-right'], '390px');
        assert.ok(observers[0].targets.includes(controlBar));
        assert.ok(observers[0].targets.includes(container));
    });

    it('republishes when the bar grows and moves the button', () => {
        // A route goes active: Stop joins the centred bar, which grows
        // both ways and moves the Layers button right.
        const observers = installObserverStub();
        const controlBar = fakeControlBar(890);
        const { mapElement, props } = fakeMap(0, 108, { controlBar });
        observeBottomStack(mapElement);

        controlBar.button.right = 930;
        fireResize(observers);
        assert.equal(props['--layers-btn-right'], '350px');
    });

    it('republishes when the map narrows', () => {
        // The sidebar widens: the map loses 160 px and the centred bar
        // follows half of it.
        const observers = installObserverStub();
        const controlBar = fakeControlBar(890);
        const { mapElement, container, props } = fakeMap(0, 108, { controlBar });
        observeBottomStack(mapElement);

        container.right = 1120;
        controlBar.button.right = 810;
        fireResize(observers);
        assert.equal(props['--layers-btn-right'], '310px');
    });

    it('publishes no offset without a bar or a Layers button', () => {
        // CSS then falls back to the map edge (var fallback).
        installObserverStub();
        const { mapElement, props } = fakeMap(0, 108);
        observeBottomStack(mapElement);
        assert.equal(props['--layers-btn-right'], undefined);

        detachBottomStack();
        const noButton = fakeMap(0, 108, { controlBar: fakeControlBar(null) });
        observeBottomStack(noButton.mapElement);
        assert.equal(noButton.props['--layers-btn-right'], undefined);
    });

    it('drops the offset and follows a bar that leaves and returns', () => {
        // Blazor re-renders the bar as a new element: the old one stops
        // being observed, the new one is, and the offset follows it.
        const observers = installObserverStub();
        const first = fakeControlBar(890);
        const { mapElement, container, props } = fakeMap(0, 108, { controlBar: first });
        observeBottomStack(mapElement);

        container.controlBar = null;
        observers.mutation[0].cb();
        assert.equal(props['--layers-btn-right'], undefined);
        assert.ok(!observers[0].targets.includes(first));

        const second = fakeControlBar(900);
        container.controlBar = second;
        observers.mutation[0].cb();
        assert.equal(props['--layers-btn-right'], '380px');
        assert.ok(observers[0].targets.includes(second));
    });

    it('re-attaching with a bar still disconnects the previous observer', () => {
        const observers = installObserverStub();
        observeBottomStack(fakeMap(10, null, { controlBar: fakeControlBar(890) }).mapElement);
        observeBottomStack(fakeMap(20, null, { controlBar: fakeControlBar(890) }).mapElement);
        assert.equal(observers[0].disconnected, true);
        assert.equal(observers[1].disconnected, false);
    });
});
