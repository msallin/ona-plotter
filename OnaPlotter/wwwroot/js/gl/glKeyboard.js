// Engine A's keyboard listener (C# GlKeyboard, KeyboardLayer): one
// document keydown listener that hands C# the arrow keys and the bound
// shortcut keys, as the Leaflet chart's enableKeyboardShortcuts does. JS
// decides nothing about what a key does: C# pans the camera for an arrow
// and forwards a shortcut to the page.
//
//   - nothing while the helm types in a field, or with Ctrl, Cmd or Alt
//     held (browser shortcuts such as reload stay the browser's);
//   - an arrow goes with its Shift state, repeats included (a held arrow
//     keeps panning), and its default (page scroll) is prevented;
//   - any other key goes lower-cased, only when C# bound it and never as
//     an auto-repeat (A and M confirm on a second press).
//   - Escape inside a popup is the popup's: it closes that alone
//     (MapPopupHost.razor), not whatever else the page's Escape would.
//
// Imported by C# on its own (not part of the glInterop bundle); the
// document carries data-ona-key-shortcuts="on" while it listens.

import { isTypingTarget, shortcutKey } from '../keyboardShortcuts.js';

const ARROWS = ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'];

/**
 * What a keydown hands C#: { key, shift } or null. `keys` is the bound set
 * (lower-cased KeyboardEvent.key values).
 * Example: ({ key: 'ArrowUp', shiftKey: true }, []) -> { key: 'ArrowUp', shift: true };
 * ({ key: 'F' }, ['f']) -> { key: 'f', shift: false }; ({ key: 'r', ctrlKey: true }, ['r']) -> null.
 */
export function keyAction(e, keys) {
    if (isTypingTarget(e.target)) return null;
    if (e.ctrlKey || e.metaKey || e.altKey) return null;
    if (ARROWS.includes(e.key)) return { key: e.key, shift: !!e.shiftKey };
    if (e.key === 'Escape' && e.target?.closest?.('[data-ona-popup]')) return null;
    const key = shortcutKey(e);
    return key && keys.includes(key) ? { key, shift: !!e.shiftKey } : null;
}

let listening = null;

/** Listens on `doc` for `keys` and the arrows, replacing any earlier
 *  listener; `onKey(key, shift)` is C#'s callback. */
export function attach(keys, onKey, doc = globalThis.document) {
    detach();
    const bound = Array.from(keys ?? []);
    const handler = (e) => {
        const action = keyAction(e, bound);
        if (!action) return;
        e.preventDefault();
        onKey(action.key, action.shift);
    };
    doc.addEventListener('keydown', handler);
    doc.documentElement.setAttribute('data-ona-key-shortcuts', 'on');
    listening = { doc, handler };
}

/** Stops listening; a no-op when not listening. */
export function detach() {
    if (!listening) return;
    const { doc, handler } = listening;
    listening = null;
    doc.removeEventListener('keydown', handler);
    doc.documentElement.removeAttribute('data-ona-key-shortcuts');
}
