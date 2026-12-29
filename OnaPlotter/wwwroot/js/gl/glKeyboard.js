// The chart's keyboard listener (C# GlKeyboard, KeyboardLayer): one document
// keydown listener per chart that hands C# the arrow keys and the bound
// shortcut keys. JS decides nothing about what a key does: C# pans the camera
// for an arrow and forwards a shortcut to the page.
//
//   - nothing while the helm types in a field, or with Ctrl, Cmd or Alt
//     held (browser shortcuts such as reload stay the browser's), but for a
//     key bound with one: "mod+z" is Ctrl+Z, or Cmd+Z on a Mac;
//   - an arrow goes with its Shift state, repeats included (a held arrow
//     keeps panning), and its default (page scroll) is prevented;
//   - any other key goes lower-cased, only when C# bound it and never as
//     an auto-repeat (A and M confirm on a second press).
//   - Escape inside a popup or a question is its own: it closes that alone
//     (MapPopupHost.razor, ConfirmationDialog.razor), not whatever else the
//     page's Escape would.
//
// Imported by C# on its own (not part of the glInterop bundle); the
// document carries data-ona-key-shortcuts="on" while it listens.

const ARROWS = ['ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight'];

/**
 * Whether a keydown target is somewhere the helm is typing or picking a
 * value, so single-letter shortcuts must stay with the element.
 */
function isTypingTarget(target) {
    if (!target) return false;
    const tag = target.tagName;
    if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return true;
    return !!target.isContentEditable;
}

/**
 * Lower-cased key for a keydown, or null when the event carries none
 * or is an auto-repeat. Autofill and some IME / virtual-keyboard paths
 * dispatch keydown with an undefined or empty `key`. Repeats are
 * dropped because A and M confirm on a second press: a held key must
 * never count as that second press.
 *
 * Example: { key: 'F' } -> 'f'; { key: undefined } -> null;
 * { key: 'a', repeat: true } -> null
 */
function shortcutKey(e) {
    if (e.repeat) return null;
    return typeof e.key === 'string' && e.key.length > 0 ? e.key.toLowerCase() : null;
}

/**
 * What a keydown hands C#: { key, shift } or null. `keys` is the bound set
 * (lower-cased KeyboardEvent.key values).
 * Example: ({ key: 'ArrowUp', shiftKey: true }, []) -> { key: 'ArrowUp', shift: true };
 * ({ key: 'F' }, ['f']) -> { key: 'f', shift: false }; ({ key: 'r', ctrlKey: true }, ['r']) -> null;
 * ({ key: 'z', metaKey: true }, ['mod+z']) -> { key: 'mod+z', shift: false }.
 */
export function keyAction(e, keys) {
    if (isTypingTarget(e.target)) return null;
    if (e.altKey) return null;
    if (e.ctrlKey || e.metaKey) {
        // With Shift it is the browser's again (redo).
        const chord = `mod+${shortcutKey(e)}`;
        return !e.shiftKey && keys.includes(chord) ? { key: chord, shift: false } : null;
    }
    if (ARROWS.includes(e.key)) return { key: e.key, shift: !!e.shiftKey };
    if (e.key === 'Escape' && e.target?.closest?.('[data-ona-popup], [role="alertdialog"]')) return null;
    const key = shortcutKey(e);
    return key && keys.includes(key) ? { key, shift: !!e.shiftKey } : null;
}

// The listeners by the id attach gave out: a chart torn down after the next
// one attached takes only its own away.
const listening = new Map();
let lastId = 0;

/** Listens on `doc` for `keys` and the arrows; `onKey(key, shift)` is C#'s
 *  callback. Returns the id for {@link detach}. */
export function attach(keys, onKey, doc = globalThis.document) {
    const bound = Array.from(keys ?? []);
    const handler = (e) => {
        const action = keyAction(e, bound);
        if (!action) return;
        e.preventDefault();
        onKey(action.key, action.shift);
    };
    doc.addEventListener('keydown', handler);
    doc.documentElement.setAttribute('data-ona-key-shortcuts', 'on');
    listening.set(++lastId, { doc, handler });
    return lastId;
}

/** Stops the listener `id`; a no-op when it has stopped. */
export function detach(id) {
    const entry = listening.get(id);
    if (!entry) return;
    listening.delete(id);
    entry.doc.removeEventListener('keydown', entry.handler);
    if (listening.size === 0) entry.doc.documentElement.removeAttribute('data-ona-key-shortcuts');
}
