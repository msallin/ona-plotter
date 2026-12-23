// Tests for gl/glInput.js: pointer capture (and a refused capture) and the
// 9-field records (contract §3.1), positions from clientX/Y and the cached
// canvas box, the rAF start on pointerdown, wheel scaling as Leaflet
// 1.9.4's getWheelDelta and wheelPxFactor, preventDefault on wheel /
// touchmove / contextmenu, Cancel on lostpointercapture, CancelAll on blur
// and a hidden page, mouse leave, and detach.
// Run with: node --test OnaPlotter/wwwroot/js/__tests__/glInput.test.mjs

import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
    attachInput, wheelDelta, wheelPxFactor, pointerKind,
    TYPE_DOWN, TYPE_MOVE, TYPE_UP, TYPE_CANCEL, TYPE_WHEEL, KIND_MOUSE, KIND_TOUCH, KIND_PEN,
} from '../gl/glInput.js';

class Target {
    constructor() { this.listeners = new Map(); this.options = new Map(); }
    addEventListener(type, fn, opts) { this.listeners.set(type, fn); this.options.set(type, opts); }
    removeEventListener(type, fn) { if (this.listeners.get(type) === fn) this.listeners.delete(type); }
    fire(type, e = {}) {
        let prevented = false;
        this.listeners.get(type)?.({ preventDefault() { prevented = true; }, ...e });
        return prevented;
    }
}

const SAFARI = 'Mozilla/5.0 (Macintosh) AppleWebKit (KHTML, like Gecko) Safari';
const CHROME = 'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120 Safari/537.36';
const FIREFOX = 'Mozilla/5.0 (X11; Linux x86_64; rv:120.0) Gecko/20100101 Firefox/120.0';

function rig({ userAgent = SAFARI, platform = 'MacIntel', captureThrows = false } = {}) {
    const canvas = new Target();
    canvas.style = {};
    canvas.captured = [];
    canvas.rect = { left: 0, top: 0 };
    canvas.rectReads = 0;
    canvas.getBoundingClientRect = () => { canvas.rectReads++; return { ...canvas.rect }; };
    canvas.setPointerCapture = (id) => {
        if (captureThrows) throw new DOMException('No active pointer with the given id', 'NotFoundError');
        canvas.captured.push(id);
    };
    const classes = new Set();
    canvas.classList = { add: (c) => classes.add(c), remove: (c) => classes.delete(c) };
    const win = new Target();
    const doc = new Target();
    doc.visibilityState = 'visible';
    const sent = [];
    const sink = {
        pointer: (...r) => sent.push(r),
        leave: (t) => sent.push(['leave', t]),
        cancelAll: (t) => sent.push(['cancelAll', t]),
        startFrame: () => sent.push(['frame']),
    };
    const input = attachInput(canvas, sink, {
        window: win, document: doc, now: () => 999, userAgent, platform, devicePixelRatio: () => 2,
    });
    return { canvas, win, doc, sent, input, classes };
}

const ev = (over) => ({ pointerId: 3, clientX: 10, clientY: 20, timeStamp: 1500, buttons: 1, pointerType: 'touch', ...over });

test('touch-action is off and a press captures, records and starts the loop', () => {
    const r = rig();
    assert.equal(r.canvas.style.touchAction, 'none');

    r.canvas.fire('pointerdown', ev());

    assert.deepEqual(r.canvas.captured, [3]);
    assert.deepEqual(r.sent, [[TYPE_DOWN, 3, 10, 20, 0, 0, 1500, 1, KIND_TOUCH], ['frame']]);
});

test('a refused capture (a pointer the browser does not know) still records the press and its moves', () => {
    const r = rig({ captureThrows: true });

    assert.doesNotThrow(() => r.canvas.fire('pointerdown', ev()));
    r.canvas.fire('pointermove', ev({ clientX: 14 }));

    assert.deepEqual(r.sent.map((s) => s[0]), [TYPE_DOWN, 'frame', TYPE_MOVE]);
});

test('positions are client coordinates minus the canvas box, read on a press, not per move', () => {
    const r = rig();
    r.canvas.rect = { left: 100, top: 50 };
    r.canvas.fire('pointerdown', ev({ clientX: 110, clientY: 70 }));
    const reads = r.canvas.rectReads;
    r.canvas.fire('pointermove', ev({ clientX: 120, clientY: 75 }));
    r.canvas.fire('pointermove', ev({ clientX: 125, clientY: 80 }));

    assert.deepEqual(r.sent[0].slice(2, 4), [10, 20]);
    assert.deepEqual(r.sent.at(-1).slice(2, 6), [25, 30, 5, 5]);
    assert.equal(r.canvas.rectReads, reads, 'moves reuse the cached box');
});

test('a scroll or a resize marks the box stale; the next event re-reads it', () => {
    const r = rig();
    r.canvas.fire('pointermove', ev({ pointerType: 'mouse', clientX: 10 }));
    r.canvas.rect = { left: 0, top: -40 };
    r.win.fire('scroll');
    r.canvas.fire('pointermove', ev({ pointerType: 'mouse', clientX: 10, clientY: 20 }));
    assert.deepEqual(r.sent.at(-1).slice(2, 4), [10, 60]);
    assert.equal(r.win.options.get('scroll').capture, true);

    r.canvas.rect = { left: 5, top: 0 };
    r.input.invalidateRect();
    r.canvas.fire('wheel', { deltaY: 100, deltaMode: 0, clientX: 10, clientY: 20, timeStamp: 1 });
    assert.deepEqual(r.sent.at(-1).slice(2, 4), [5, 20]);
});

test('moves carry the delta since the pointer\'s previous event; up and cancel end it', () => {
    const r = rig();
    r.canvas.fire('pointerdown', ev());
    r.canvas.fire('pointermove', ev({ clientX: 14, clientY: 23, timeStamp: 1516 }));
    r.canvas.fire('pointerup', ev({ clientX: 14, clientY: 23, timeStamp: 1530, buttons: 0 }));
    r.canvas.fire('pointerdown', ev({ clientX: 50, timeStamp: 1600 }));
    r.canvas.fire('pointercancel', ev({ clientX: 51, timeStamp: 1610 }));

    assert.deepEqual(r.sent[2], [TYPE_MOVE, 3, 14, 23, 4, 3, 1516, 1, KIND_TOUCH]);
    assert.equal(r.sent[3][0], TYPE_UP);
    // A new press after the lift starts its deltas afresh.
    assert.deepEqual(r.sent[4].slice(4, 6), [0, 0]);
    assert.equal(r.sent[6][0], TYPE_CANCEL);
    assert.equal(r.input.lastX, 51);
});

test('a lost capture sends Cancel for that pointer', () => {
    const r = rig();
    r.canvas.fire('pointerdown', ev({ pointerId: 9 }));
    r.canvas.fire('lostpointercapture', ev({ pointerId: 9 }));

    assert.deepEqual(r.sent.at(-1).slice(0, 2), [TYPE_CANCEL, 9]);
});

test('window blur and a hidden page cancel every pointer; a visible page does not', () => {
    const r = rig();
    r.win.fire('blur');
    r.doc.fire('visibilitychange');
    r.doc.visibilityState = 'hidden';
    r.doc.fire('visibilitychange');

    assert.deepEqual(r.sent, [['cancelAll', 999], ['cancelAll', 999]]);
});

test('a Ctrl+click on macOS goes as the secondary button; elsewhere, or without Ctrl, as it is', () => {
    const mac = rig({ platform: 'MacIntel' });
    mac.canvas.fire('pointerdown', ev({ pointerType: 'mouse', ctrlKey: true, buttons: 1 }));
    mac.canvas.fire('pointerdown', ev({ pointerId: 4, pointerType: 'mouse', buttons: 1 }));
    mac.canvas.fire('pointerdown', ev({ pointerId: 5, pointerType: 'touch', ctrlKey: true, buttons: 1 }));
    const linux = rig({ platform: 'Linux x86_64', userAgent: CHROME });
    linux.canvas.fire('pointerdown', ev({ pointerType: 'mouse', ctrlKey: true, buttons: 1 }));

    const downs = (r) => r.sent.filter(s => s[0] === TYPE_DOWN).map(s => s[7]);
    assert.deepEqual(downs(mac), [2, 1, 1]);
    assert.deepEqual(downs(linux), [1]);
});

test('a press on an alarm banner cancels every pointer; one elsewhere does not', () => {
    const r = rig();
    const on = (selector) => ({ closest: (s) => (s === '.alarm-banner-stack' && selector === s ? {} : null) });

    r.doc.fire('pointerdown', { target: on('.alarm-banner-stack'), timeStamp: 4100 });
    r.doc.fire('pointerdown', { target: on('.hud'), timeStamp: 4200 });
    r.doc.fire('pointerdown', { target: null, timeStamp: 4300 });

    assert.deepEqual(r.sent, [['cancelAll', 4100]]);
    assert.deepEqual(r.doc.options.get('pointerdown'), { capture: true, passive: true });
    r.input.detach();
    assert.equal(r.doc.listeners.has('pointerdown'), false);
});

test('wheel: prevented, non-passive, dy is minus Leaflet\'s wheel delta', () => {
    // Linux Chrome at ratio 2: the factor is 2.
    const r = rig({ userAgent: CHROME, platform: 'Linux x86_64' });
    assert.equal(r.canvas.options.get('wheel').passive, false);
    assert.equal(r.canvas.options.get('touchmove').passive, false);

    const prevented = r.canvas.fire('wheel', { deltaY: 100, deltaMode: 0, clientX: 5, clientY: 6, timeStamp: 2000 });

    assert.ok(prevented);
    assert.deepEqual(r.sent[0], [TYPE_WHEEL, 0, 5, 6, 0, 50, 2000, 0, KIND_MOUSE]);
});

test('Leaflet\'s wheel scaling: pixels / factor, lines x 20, pages x 60, horizontal 0', () => {
    assert.equal(wheelDelta({ deltaY: 100, deltaMode: 0 }, 2), -50);
    assert.equal(wheelDelta({ deltaY: -3, deltaMode: 1 }, 1), 60);
    assert.equal(wheelDelta({ deltaY: 1, deltaMode: 2 }, 1), -60);
    assert.equal(wheelDelta({ deltaY: 0, deltaX: 40, deltaMode: 0 }, 1), 0);
});

test('Leaflet 1.9.4\'s wheelPxFactor: Linux Chrome dpr, Mac 3 dpr, everything else 2 dpr', () => {
    assert.equal(wheelPxFactor('Linux x86_64', CHROME, 1.5), 1.5);
    assert.equal(wheelPxFactor('Linux aarch64', CHROME, 1), 1);
    assert.equal(wheelPxFactor('MacIntel', SAFARI, 2), 6);
    assert.equal(wheelPxFactor('MacIntel', CHROME, 1), 3);
    assert.equal(wheelPxFactor('Win32', CHROME, 1.25), 2.5);
    assert.equal(wheelPxFactor('Linux x86_64', FIREFOX, 1), 2);
    assert.equal(wheelPxFactor('iPad', SAFARI, 2), 4);
    assert.equal(wheelPxFactor(undefined, undefined, 0), 1);
});

test('the wheel factor follows a ratio change', () => {
    let dpr = 1;
    const canvas = new Target();
    canvas.style = {};
    canvas.classList = { add() {}, remove() {} };
    canvas.getBoundingClientRect = () => ({ left: 0, top: 0 });
    const sent = [];
    const input = attachInput(canvas, { pointer: (...a) => sent.push(a) }, {
        window: new Target(), document: new Target(), now: () => 0, userAgent: SAFARI, platform: 'MacIntel', devicePixelRatio: () => dpr,
    });
    dpr = 2;
    input.updateRatio();
    canvas.fire('wheel', { deltaY: 60, deltaMode: 0, clientX: 0, clientY: 0, timeStamp: 0 });
    assert.equal(sent[0][5], 10);
});

test('touchmove and the context menu are prevented; a mouse leave ends hover', () => {
    const r = rig();
    assert.ok(r.canvas.fire('touchmove'));
    assert.ok(r.canvas.fire('contextmenu'));
    r.canvas.fire('pointerleave', ev({ pointerType: 'mouse', timeStamp: 3000 }));
    r.canvas.fire('pointerleave', ev({ pointerType: 'touch' }));

    assert.deepEqual(r.sent, [['leave', 3000]]);
});

test('a mouse press shows the dragging cursor until it lifts', () => {
    const r = rig();
    r.canvas.fire('pointerdown', ev({ pointerType: 'mouse' }));
    assert.ok(r.classes.has('ona-gl-dragging'));
    r.canvas.fire('pointerup', ev({ pointerType: 'mouse', buttons: 0 }));
    assert.ok(!r.classes.has('ona-gl-dragging'));
});

test('pointer kinds and detach', () => {
    assert.equal(pointerKind('mouse'), KIND_MOUSE);
    assert.equal(pointerKind('touch'), KIND_TOUCH);
    assert.equal(pointerKind('pen'), KIND_PEN);
    assert.equal(pointerKind(''), KIND_MOUSE);

    const r = rig();
    r.input.detach();
    assert.equal(r.canvas.listeners.size, 0);
    assert.equal(r.win.listeners.size, 0);
    assert.equal(r.doc.listeners.size, 0);
});

test('more pointers than slots reuse the first slot rather than grow', () => {
    const r = rig();
    for (let id = 1; id <= 12; id++) r.canvas.fire('pointerdown', ev({ pointerId: id }));
    assert.equal(r.sent.filter((s) => s[0] === TYPE_DOWN).length, 12);
});
