// Tests for hudLayout.js. Covers the stack heights the bottom corner
// HUD cards are lifted by and the Layers button offset the Layers panel
// opens from.
// Run with: node --test OnaPlotter/wwwroot/js/hudLayout.test.js

import { describe, it, afterEach, mock } from 'node:test';
import assert from 'node:assert/strict';
import { bottomStackOffset, sideStackOffset, anchorRightOffset, observeBottomStack, detachBottomStack, measureOverlays,
    observeOverlays, RETRY_MS } from './hudLayout.js';

describe('bottomStackOffset', () => {
    it('is zero for an empty stack', () => {
        assert.equal(bottomStackOffset(0, 8), 0);
    });

    it('adds the gap to a visible stack', () => {
        // Active route card on an iPad: 72 px card + 8 px HUD gap.
        assert.equal(bottomStackOffset(72, 8), 80);
    });

    it('rounds fractional layout heights up', () => {
        assert.equal(bottomStackOffset(72.4, 8), 81);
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

describe('measureOverlays', () => {
    const rect = (left, top, right, bottom) => ({
        getBoundingClientRect: () => ({ left, top, right, bottom, width: right - left, height: bottom - top }),
    });

    it('gives the chart size and each box shown, from the chart corner', () => {
        // The chart sits right of a 60 px sidebar; the second card is hidden.
        // A box without a height or a width, as an empty banner stack's, is none.
        const container = { ...rect(60, 10, 1060, 810),
            querySelectorAll: () => [rect(68, 18, 268, 118), rect(0, 0, 0, 0), rect(80, 200, 80, 260), rect(400, 750, 700, 800)] };
        // The alarm banners reach over the top bar above the chart.
        assert.deepEqual(measureOverlays('mapDiv', page(container, [rect(400, 0, 700, 60), rect(400, 70, 700, 70)])),
            [1000, 800, 8, 8, 208, 108, 340, 740, 640, 790, 340, -10, 640, 50]);
    });

    it('is empty without a chart', () => {
        assert.deepEqual(measureOverlays('mapDiv', page(null)), []);
        assert.deepEqual(measureOverlays('gone', page(null)), []);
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
// A document whose #mapDiv sits in `container` (null: in none).
function page(container, banners = []) {
    const map = { closest: (sel) => (sel === '.map-container' ? container : null) };
    return {
        getElementById: (id) => (id === 'mapDiv' ? map : null),
        querySelectorAll: (sel) => (sel === '.alarm-banner-stack' ? banners : []),
    };
}
// `left: true` adds the two left corner stacks (.hud-stack-bl / -tl).
// `controlBar` is a fakeControlBar() or null (no bar rendered); the
// container's right edge is `right` px (mutable: `container.right`).
function fakeMap(stackHeight, brHeight = null, { left = false, controlBar = null, right = 1280 } = {}) {
    const props = {};
    const writes = [];
    const stack = fakeStack(stackHeight);
    const br = brHeight === null ? null : fakeStack(brHeight);
    const bl = left ? fakeStack(56) : null;
    const tl = left ? fakeStack(97) : null;
    const container = {
        right,
        controlBar,
        bl,
        style: {
            setProperty: (k, v) => { props[k] = v; writes.push(k); },
            removeProperty: (k) => { delete props[k]; },
        },
        children: [],
        getBoundingClientRect() { return { right: this.right }; },
        querySelector: (sel) => (sel === ':scope > .hud-stack-bc' ? stack
            : sel === ':scope > .hud-stack-br' ? br
            : sel === ':scope > .hud-stack-bl' ? container.bl
            : sel === ':scope > .hud-stack-tl' ? tl
            : sel === ':scope > .map-controls' ? container.controlBar
            : sel === EDIT_BAR_SELECTOR ? firstEditBar(container.children)
            : sel === SAFETY_STRIP_SELECTOR ? container.children.find(c => c.classes.includes('hud-safety-strip')) ?? null
            : null),
    };
    return { doc: page(container), container, stack, br, bl, tl, props, writes };
}

/** As the browser: what is no element cannot be watched. */
function mustBeElement(el) {
    if (typeof el !== 'object' || el === null) throw new TypeError('parameter 1 is not of type Element');
}

function installObserverStub() {
    const observers = [];
    globalThis.ResizeObserver = class {
        constructor(cb) { this.cb = cb; this.disconnected = false; this.starts = 0; observers.push(this); }
        observe(el) { mustBeElement(el); this.starts++; this.target ??= el; (this.targets ??= []).push(el); }
        unobserve(el) { mustBeElement(el); this.targets = this.targets.filter(t => t !== el); }
        disconnect() { this.disconnected = true; }
    };
    const mutationObservers = [];
    globalThis.MutationObserver = class {
        constructor(cb) { this.cb = cb; this.disconnected = false; mutationObservers.push(this); }
        observe(el, opts) {
            mustBeElement(el);
            if (!opts.childList && !opts.attributeFilter) throw new TypeError('nothing to observe');
            this.target ??= el; this.opts ??= opts;
            (this.targets ??= new Set()).add(el);
        }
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
        // Nothing on the page: ends the test's attachment.
        observeBottomStack('mapDiv', { getElementById: () => null });
        delete globalThis.ResizeObserver;
        delete globalThis.MutationObserver;
        delete globalThis.getComputedStyle;
        delete globalThis.requestAnimationFrame;
        delete globalThis.cancelAnimationFrame;
    });

    it('publishes the stack offset at once and on resize', () => {
        const observers = installObserverStub();
        const { doc, stack, props } = fakeMap(72);
        observeBottomStack('mapDiv', doc);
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
        const { doc, stack, props } = fakeMap(72);
        observeBottomStack('mapDiv', doc);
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

    it('writes only what changed', () => {
        // The popups watch the container's style (glPopup.js).
        const observers = installObserverStub();
        const { doc, stack, writes } = fakeMap(72, 108);
        observeBottomStack('mapDiv', doc);
        writes.length = 0;

        fireResize(observers);
        assert.deepEqual(writes, []);
        stack.height = 40;
        fireResize(observers);
        assert.deepEqual(writes, ['--bc-stack-h']);
    });

    it('a publish leaves the watches of what is still there alone', () => {
        // A watch started again reports at once: it would publish for ever.
        const observers = installObserverStub();
        const { doc, container, br } = fakeMap(72, 108, { controlBar: fakeControlBar(890) });
        br.children.push(fakeCard(266), fakeCard(86));
        container.children.push(fakeBar(112), fakeStrip(92));
        observeBottomStack('mapDiv', doc);
        const { starts, targets } = observers[0];

        fireResize(observers);
        assert.deepEqual(observers[0].targets, targets);
        assert.equal(observers[0].starts, starts);
    });

    it('takes no gap for none before the stylesheet is there', () => {
        installObserverStub();
        globalThis.getComputedStyle = () => ({ rowGap: 'normal' });
        const { doc, props } = fakeMap(72);
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--bc-stack-h'], '72px');
    });

    it('a child added publishes at once', () => {
        const observers = installObserverStub();
        const { doc, container, props } = fakeMap(0);
        observeBottomStack('mapDiv', doc);
        container.children.push(fakeStrip(64));
        observers.mutation[0].cb();
        assert.equal(props['--safety-strip-h'], '72px');
        assert.equal(observers.frames.queue.size, 0);
    });

    it('detaching cancels a pending frame', () => {
        const observers = installObserverStub();
        const { doc, stack, props } = fakeMap(72);
        const gen = observeBottomStack('mapDiv', doc);
        stack.height = 0;
        observers[0].cb();
        detachBottomStack(gen);
        assert.equal(observers.frames.cancelled.length, 1);
        observers.frames.flush();
        assert.equal(props['--bc-stack-h'], '80px', 'no publish after detach');
    });

    it('publishes the bottom-right stack height', () => {
        // Desktop with the HDG card bottom right: the edit-mode waypoint
        // list keeps clear of it.
        const observers = installObserverStub();
        const { doc, container, stack, br, props } = fakeMap(0, 108);
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--bc-stack-h'], '0px');
        assert.equal(props['--br-stack-h'], '116px');
        assert.equal(observers.length, 1);
        assert.equal(observers[0].targets.length, 3);
        for (const el of [stack, br, container]) assert.ok(observers[0].targets.includes(el));

        br.height = 0;
        fireResize(observers);
        assert.equal(props['--br-stack-h'], '0px');
    });

    it('re-attaching disconnects the previous observer', () => {
        const observers = installObserverStub();
        observeBottomStack('mapDiv', fakeMap(10).doc);
        const gen = observeBottomStack('mapDiv', fakeMap(20).doc);
        assert.equal(observers.length, 2);
        assert.equal(observers[0].disconnected, true);
        assert.equal(observers[1].disconnected, false);
        assert.equal(observers.mutation[0].disconnected, true);
        assert.equal(observers.mutation[1].disconnected, false);
        detachBottomStack(gen);
        assert.equal(observers[1].disconnected, true);
        assert.equal(observers.mutation[1].disconnected, true);
    });

    it('answers 0 when nothing attaches', () => {
        const observers = installObserverStub();
        const { doc } = fakeMap(72);
        assert.equal(observeBottomStack('otherDiv', doc), 0, 'no such element');
        assert.equal(observeBottomStack('mapDiv', page(null)), 0, 'no map container');
        const bare = { style: { setProperty() {} }, querySelector: () => null };
        assert.equal(observeBottomStack('mapDiv', page(bare)), 0, 'no stacks');
        assert.equal(observers.length, 0);
    });

    it('answers a new generation per attachment', () => {
        installObserverStub();
        const first = observeBottomStack('mapDiv', fakeMap(10).doc);
        const second = observeBottomStack('mapDiv', fakeMap(20).doc);
        assert.ok(first > 0);
        assert.equal(second, first + 1);
    });

    it('a detach of an earlier generation leaves the later attachment', () => {
        // A chart torn down after the next one attached (leaving
        // and coming back at once) must not stop the new one's sizes.
        const observers = installObserverStub();
        const old = observeBottomStack('mapDiv', fakeMap(10).doc);
        const now = observeBottomStack('mapDiv', fakeMap(20).doc);
        detachBottomStack(old);
        assert.equal(observers[1].disconnected, false);
        assert.equal(observers.mutation[1].disconnected, false);
        detachBottomStack(now);
        assert.equal(observers[1].disconnected, true);
        assert.equal(observers.mutation[1].disconnected, true);
    });

    it('leaves nothing attached when the first publish throws', () => {
        const observers = installObserverStub();
        globalThis.getComputedStyle = () => { throw new Error('no layout'); };
        assert.throws(() => observeBottomStack('mapDiv', fakeMap(10).doc), /no layout/);
        assert.equal(observers[0].disconnected, true);
        assert.equal(observers.mutation[0].disconnected, true);
    });

    it('a detach without the current generation ends nothing', () => {
        const observers = installObserverStub();
        observeBottomStack('mapDiv', fakeMap(10).doc);
        detachBottomStack(undefined);
        detachBottomStack(0);
        assert.equal(observers[0].disconnected, false);
    });

    it('publishes no edit bar offset outside edit mode', () => {
        installObserverStub();
        const { doc, props } = fakeMap(0, 108);
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--edit-bar-h'], '0px');
    });

    it('tracks the edit bar as it comes and goes', () => {
        // Phone portrait: the wrapped edit bar is 112 px tall.
        const observers = installObserverStub();
        const { doc, container, props } = fakeMap(0, 108);
        observeBottomStack('mapDiv', doc);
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
        const { doc, container, props } = fakeMap(0, 108);
        observeBottomStack('mapDiv', doc);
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
        const { doc, container, props } = fakeMap(0, 108);
        const anchorBar = fakeBar(66, 'anchor-edit-bar');
        container.children.push(anchorBar);
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--edit-bar-h'], '0px');

        const routeBar = fakeBar(112);
        container.children.push(routeBar);
        observers.mutation[0].cb();
        assert.equal(props['--edit-bar-h'], '120px');
        assert.ok(!observers[0].targets.includes(anchorBar));
    });

    it('follows a bar replaced in one mutation (route edit to polygon edit)', () => {
        const observers = installObserverStub();
        const { doc, container, props } = fakeMap(0, 108);
        const routeBar = fakeBar(112);
        container.children.push(routeBar);
        observeBottomStack('mapDiv', doc);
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
        const { doc, br, props } = fakeMap(0, 247);
        const autopilot = fakeCard(266);
        const compass = fakeCard(86);
        br.children.push(autopilot, compass);
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--br-stack-w'], '274px');
        assert.ok(observers[0].targets.includes(autopilot));
        assert.ok(observers[0].targets.includes(compass));
        assert.ok(observers.mutation[0].targets.has(br));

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
        const { doc, props } = fakeMap(72);
        observeBottomStack('mapDiv', doc);
        assert.deepEqual(props, { '--bc-stack-h': '80px', '--edit-bar-h': '0px', '--safety-strip-h': '0px' });
    });

    it('publishes the widest left corner cards and follows them', () => {
        // Phone landscape: SOG/COG top left, depth bottom left; the helm
        // taps the depth card and it expands.
        const observers = installObserverStub();
        const { doc, bl, tl, props } = fakeMap(100, 247, { left: true });
        const depth = fakeCard(73);
        const sog = fakeCard(82);
        bl.children.push(depth);
        tl.children.push(sog);
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--bl-stack-w'], '81px');
        assert.equal(props['--tl-stack-w'], '90px');
        assert.equal(props['--br-stack-w'], '0px');
        assert.ok(observers[0].targets.includes(depth));
        assert.ok(observers[0].targets.includes(sog));
        assert.ok(observers.mutation[0].targets.has(bl));
        assert.ok(observers.mutation[0].targets.has(tl));

        depth.width = 140;
        fireResize(observers);
        assert.equal(props['--bl-stack-w'], '148px');
    });

    it('follows a corner stack that comes and goes with the default HUD', () => {
        // The helm hides the default HUD cards and shows them again: Blazor
        // removes the bottom-left stack and renders a new one.
        const observers = installObserverStub();
        const { doc, container, bl, props } = fakeMap(0, 108, { left: true });
        const depth = fakeCard(73);
        bl.children.push(depth);
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--bl-stack-w'], '81px');

        container.bl = null;
        observers.mutation[0].cb();
        assert.equal(props['--bl-stack-w'], undefined);
        assert.ok(!observers[0].targets.includes(depth));

        const again = fakeStack(56);
        const wider = fakeCard(140);
        again.children.push(wider);
        container.bl = again;
        observers.mutation[0].cb();
        assert.equal(props['--bl-stack-w'], '148px');
        assert.ok(observers[0].targets.includes(wider));
        assert.ok(observers.mutation[0].targets.has(again));
    });

    it('publishes the Layers button offset at attach and observes bar and map', () => {
        // Notebook (1440 x 900, sidebar open): 1280 px map, Layers button
        // ends 390 px in from its right edge.
        const observers = installObserverStub();
        const controlBar = fakeControlBar(890);
        const { doc, container, props } = fakeMap(0, 108, { controlBar });
        observeBottomStack('mapDiv', doc);
        assert.equal(props['--layers-btn-right'], '390px');
        assert.ok(observers[0].targets.includes(controlBar));
        assert.ok(observers[0].targets.includes(container));
    });

    it('republishes when the bar grows and moves the button', () => {
        // A route goes active: Stop joins the centred bar, which grows
        // both ways and moves the Layers button right.
        const observers = installObserverStub();
        const controlBar = fakeControlBar(890);
        const { doc, props } = fakeMap(0, 108, { controlBar });
        observeBottomStack('mapDiv', doc);

        controlBar.button.right = 930;
        fireResize(observers);
        assert.equal(props['--layers-btn-right'], '350px');
    });

    it('republishes when the map narrows', () => {
        // The sidebar widens: the map loses 160 px and the centred bar
        // follows half of it.
        const observers = installObserverStub();
        const controlBar = fakeControlBar(890);
        const { doc, container, props } = fakeMap(0, 108, { controlBar });
        observeBottomStack('mapDiv', doc);

        container.right = 1120;
        controlBar.button.right = 810;
        fireResize(observers);
        assert.equal(props['--layers-btn-right'], '310px');
    });

    it('publishes no offset without a bar or a Layers button', () => {
        // CSS then falls back to the map edge (var fallback).
        installObserverStub();
        const { doc, props } = fakeMap(0, 108);
        const gen = observeBottomStack('mapDiv', doc);
        assert.equal(props['--layers-btn-right'], undefined);

        detachBottomStack(gen);
        const noButton = fakeMap(0, 108, { controlBar: fakeControlBar(null) });
        observeBottomStack('mapDiv', noButton.doc);
        assert.equal(noButton.props['--layers-btn-right'], undefined);
    });

    it('drops the offset and follows a bar that leaves and returns', () => {
        // Blazor re-renders the bar as a new element: the old one stops
        // being observed, the new one is, and the offset follows it.
        const observers = installObserverStub();
        const first = fakeControlBar(890);
        const { doc, container, props } = fakeMap(0, 108, { controlBar: first });
        observeBottomStack('mapDiv', doc);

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
});

describe('observeOverlays', () => {
    let observers;
    afterEach(() => {
        observeBottomStack('mapDiv', { getElementById: () => null });
        for (const name of ['ResizeObserver', 'MutationObserver', 'getComputedStyle', 'requestAnimationFrame', 'cancelAnimationFrame'])
            delete globalThis[name];
    });

    const card = (left, top, right, bottom) =>
        ({ getBoundingClientRect: () => ({ left, top, right, bottom, width: right - left, height: bottom - top }) });

    // A 1000 x 800 chart with `cards` over it, in one stack: attached, its
    // boxes reported to `told`.
    // `answer` is what C# makes of a report.
    function attached(cards, banners = [], answer = () => Promise.resolve()) {
        observers = installObserverStub();
        const { container } = fakeMap(0);
        const stack = {};
        container.getBoundingClientRect = () => ({ left: 0, top: 0, right: 1000, bottom: 800, width: 1000, height: 800 });
        container.querySelectorAll = (sel) => (sel === ':scope > .hud-stack' ? [stack] : cards);
        const doc = page(container, banners);
        const told = [];
        const generation = observeBottomStack('mapDiv', doc);
        const [sizes, changes] = [observers.length, observers.mutation.length];
        observeOverlays('mapDiv', { invokeMethodAsync: (name, boxes) => { told.push([name, ...boxes]); return answer(); } }, doc);
        return { container, stack, told, doc, generation, sizes: observers[sizes], changes: observers.mutation[changes] };
    }

    it('a second start ends the first, as C# makes after one that failed', () => {
        const { doc, sizes, changes } = attached([]);
        observeOverlays('mapDiv', { invokeMethodAsync: () => Promise.resolve() }, doc);

        assert.equal(sizes.disconnected, true);
        assert.equal(changes.disconnected, true);
    });

    it('tells the boxes at once, in whole px, and then only a change', () => {
        const cards = [card(8.2, 8.4, 208.3, 107.8)];
        const { told, sizes } = attached(cards);
        assert.deepEqual(told, [['OnOverlays', 1000, 800, 8, 8, 208, 108]]);

        sizes.cb();
        observers.frames.flush();
        assert.equal(told.length, 1, 'nothing moved');

        cards.push(card(0, 700, 1000, 800));
        sizes.cb();
        sizes.cb();
        assert.equal(observers.frames.queue.size, 1, 'measured once, with the next frame');
        observers.frames.flush();
        assert.deepEqual(told[1], ['OnOverlays', 1000, 800, 8, 8, 208, 108, 0, 700, 1000, 800]);
        assert.ok(sizes.targets.includes(cards[1]), 'the new card is watched');

        cards.shift();
        sizes.cb();
        observers.frames.flush();
        assert.deepEqual(told[2], ['OnOverlays', 1000, 800, 0, 700, 1000, 800]);
        cards[0].getBoundingClientRect = card(0, 710, 1000, 800).getBoundingClientRect;
        sizes.cb();
        observers.frames.flush();
        assert.deepEqual(told[3], ['OnOverlays', 1000, 800, 0, 710, 1000, 800], 'moved, no box more or less');
        assert.equal(sizes.targets.includes(cards[0]), true);
        assert.equal(sizes.targets.length, 2, 'the chart and the card there');
    });

    it('watches the chart, the alarm banners, the stacks and what moves them', () => {
        const banner = card(0, 0, 0, 0);
        const { container, stack, sizes, changes } = attached([], [banner]);
        assert.deepEqual(sizes.targets, [container, banner]);
        assert.deepEqual([...changes.targets], [container, stack]);
        assert.deepEqual(changes.opts, { childList: true, attributeFilter: ['style', 'class'] });
    });

    it('counts what stays over the chart, and the Layers panel, which a fit does not', () => {
        const { container, doc, sizes, told } = attached([]);
        // Direct children of the chart, each a box of its own height.
        const kinds = ['.hud-stack > *', '.map-controls', '.chart-quick-bar', '.hud-safety-strip', '.route-edit-bar',
            '.route-edit-hint', '.route-edit-list', '.chart-panel', '.menu-backdrop', '.touch-coachmark'];
        const boxes = kinds.map((_, i) => card(0, 0, 100, i + 1));
        container.querySelectorAll = (sel) =>
            boxes.filter((_, i) => sel.split(', ').includes(`:scope > ${kinds[i]}`));
        const seen = ([, , ...edges]) => kinds.filter((_, i) => edges.some((edge, at) => at % 4 === 3 && edge === i + 1));

        assert.deepEqual(seen(measureOverlays('mapDiv', doc)), kinds.slice(0, 7));
        sizes.cb();
        observers.frames.flush();
        assert.deepEqual(seen(told.at(-1).slice(1)), kinds.slice(0, 8));
    });

    // Lets the answers of C# come in.
    const answered = () => new Promise(resolve => { setImmediate(resolve); });

    it('sends a report that failed again until C# has it', async () => {
        mock.timers.enable({ apis: ['setTimeout'] });
        try {
            let fails = 2;
            const cards = [card(0, 0, 10, 10)];
            const { told, sizes } = attached(cards, [],
                () => (fails-- > 0 ? Promise.reject(new Error('busy')) : Promise.resolve()));
            const after = async (ms) => { mock.timers.tick(ms); observers.frames.flush(); await answered(); };
            await answered();
            await after(RETRY_MS - 1);
            assert.equal(told.length, 1);
            await after(1);
            assert.equal(told.length, 2);
            await after(RETRY_MS);
            assert.equal(told.length, 2, 'twice as long the next time');
            await after(RETRY_MS);
            assert.equal(told.length, 3);
            assert.deepEqual(told[2], told[0]);
            // Taken: the same HUD is not sent again.
            await after(60_000);
            sizes.cb();
            observers.frames.flush();
            assert.equal(told.length, 3);

            // The next one that fails is a first one again.
            fails = 1;
            cards.push(card(0, 0, 20, 20));
            sizes.cb();
            await after(0);
            assert.equal(told.length, 4);
            await after(RETRY_MS);
            assert.equal(told.length, 5);
        } finally { mock.timers.reset(); }
    });

    it('a change that fails while a repeat is due takes its place', async () => {
        mock.timers.enable({ apis: ['setTimeout'] });
        try {
            const cards = [card(0, 0, 10, 10)];
            const { told, sizes } = attached(cards, [], () => Promise.reject(new Error('busy')));
            const after = async (ms) => { mock.timers.tick(ms); observers.frames.flush(); await answered(); };
            await answered();
            cards.push(card(0, 0, 20, 20));
            sizes.cb();
            await after(RETRY_MS / 2);
            assert.equal(told.length, 2);
            await after(2 * RETRY_MS - 1);
            assert.equal(told.length, 2);
            await after(1);
            assert.equal(told.length, 3);
        } finally { mock.timers.reset(); }
    });

    it('waits at most half a minute between two repeats', async () => {
        mock.timers.enable({ apis: ['setTimeout'] });
        try {
            const { told } = attached([card(0, 0, 10, 10)], [], () => Promise.reject(new Error('busy')));
            const after = async (ms) => { mock.timers.tick(ms); observers.frames.flush(); await answered(); };
            await answered();
            for (const wait of [1000, 2000, 4000, 8000, 16_000, 30_000, 30_000]) {
                const before = told.length;
                await after(wait - 1);
                assert.equal(told.length, before, `not before ${wait} ms`);
                await after(1);
                assert.equal(told.length, before + 1, `after ${wait} ms`);
            }
        } finally { mock.timers.reset(); }
    });

    it('sends nothing again once a later report is out or the page has left', async () => {
        mock.timers.enable({ apis: ['setTimeout'] });
        try {
            const cards = [card(0, 0, 10, 10)];
            const answers = [Promise.reject(new Error('busy')), Promise.resolve()];
            const { told, sizes, generation } = attached(cards, [], () => answers.shift() ?? Promise.reject(new Error('left')));
            cards.push(card(0, 0, 20, 20));
            sizes.cb();
            observers.frames.flush();
            await answered();
            mock.timers.tick(60_000);
            observers.frames.flush();
            assert.equal(told.length, 2);

            cards.pop();
            sizes.cb();
            observers.frames.flush();
            detachBottomStack(generation);
            await answered();
            mock.timers.tick(60_000);
            observers.frames.flush();
            assert.equal(told.length, 3);
        } finally { mock.timers.reset(); }
    });

    it('ends with the attachment, what it was about to send too', async () => {
        const cards = [card(0, 0, 10, 10)];
        const { told, sizes, changes, generation } = attached(cards);
        cards.pop();
        sizes.cb();
        detachBottomStack(generation);
        observers.frames.flush();
        assert.equal(told.length, 1);
        assert.ok(sizes.disconnected && changes.disconnected);

        mock.timers.enable({ apis: ['setTimeout'] });
        try {
            const failed = attached(cards, [], () => Promise.reject(new Error('busy')));
            await answered();
            detachBottomStack(failed.generation);
            mock.timers.tick(RETRY_MS);
            observers.frames.flush();
            assert.equal(failed.told.length, 1);
        } finally { mock.timers.reset(); }
    });

    it('does nothing without an attachment', () => {
        const { doc, generation } = attached([]);
        detachBottomStack(generation);
        const before = observers.length;
        for (const id of ['mapDiv', 'gone']) observeOverlays(id, { invokeMethodAsync: () => assert.fail('told') }, doc);
        assert.equal(observers.length, before);
    });
});
