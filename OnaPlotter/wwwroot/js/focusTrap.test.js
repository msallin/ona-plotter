// Tests for the focus-trap helpers in platform/viewport.js.
// Run with: node --test OnaPlotter/wwwroot/js/focusTrap.test.js
//
// The alarm-log dialog is aria-modal; browsers don't trap focus for
// that, so Tab from the last control must wrap to the first (and
// Shift+Tab from the first to the last) instead of escaping into the
// chart underneath on an iPad with a keyboard. The wrap decision is
// pure; the DOM wrapper is exercised with a minimal fake element.

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { focusWrapTarget, attachFocusTrap } from './platform/viewport.js';

const a = { name: 'a' }, b = { name: 'b' }, c = { name: 'c' };

describe('focusWrapTarget', () => {
    it('wraps Tab from the last control to the first', () => {
        assert.equal(focusWrapTarget([a, b, c], c, false), a);
    });
    it('wraps Shift+Tab from the first control to the last', () => {
        assert.equal(focusWrapTarget([a, b, c], a, true), c);
    });
    it('leaves mid-list moves to the browser', () => {
        assert.equal(focusWrapTarget([a, b, c], b, false), null);
        assert.equal(focusWrapTarget([a, b, c], b, true), null);
    });
    it('pulls focus back in when it sits outside the list', () => {
        assert.equal(focusWrapTarget([a, b, c], { name: 'outside' }, false), a);
        assert.equal(focusWrapTarget([a, b, c], { name: 'outside' }, true), c);
    });
    it('returns null when there is nothing focusable', () => {
        assert.equal(focusWrapTarget([], a, false), null);
    });
});

// What the dialogs' markup has, as `querySelectorAll` finds it: each element
// is one simple selector.
const CONTROLS = ['button', '[href]', 'input', 'select', 'textarea', '[tabindex]:not([tabindex="-1"])'];

/** A dialog of these controls on a page, and its keyboard. */
function dialog(selectors) {
    const page = { activeElement: null };
    const controls = selectors.map((selector) => {
        const el = { selector, focus() { page.activeElement = el; } };
        return el;
    });
    const panel = Object.assign(new EventTarget(), {
        querySelectorAll: (list) => controls.filter((el) => list.split(',').includes(el.selector)),
    });
    globalThis.document = page;
    const press = (key, shiftKey = false) => {
        const event = Object.assign(new Event('keydown', { cancelable: true }), { key, shiftKey });
        panel.dispatchEvent(event);
        return event;
    };
    return { panel, controls, page, press };
}

describe('attachFocusTrap', () => {
    it('Tab goes from the last control round to the first, whatever kind they are', () => {
        for (const kind of CONTROLS) {
            const { panel, controls, page, press } = dialog([kind, 'div', kind, 'div']);
            attachFocusTrap(panel);
            controls[2].focus();

            assert.equal(press('Tab').defaultPrevented, true);
            assert.equal(page.activeElement, controls[0], kind);
        }
    });

    it('does not interfere mid-list or with other keys', () => {
        const { panel, controls, page, press } = dialog(['button', 'button', 'button']);
        attachFocusTrap(panel);

        controls[1].focus();
        assert.equal(press('Tab').defaultPrevented, false);
        controls[2].focus();
        assert.equal(press('Escape').defaultPrevented, false);
        assert.equal(page.activeElement, controls[2]);
    });

    it('tolerates a missing panel', () => {
        assert.doesNotThrow(() => attachFocusTrap(null));
    });
});
