// Lets the helm paste into a field.

/**
 * Whether the page may ask for the clipboard's text. Browsers offer it on
 * https and localhost only; a boat's server is often plain http, where the
 * browser's own Paste still works.
 */
export function canReadText() {
    return typeof navigator.clipboard?.readText === 'function';
}

/** The clipboard's text, or null when the browser or the helm refuses it. */
export async function readText() {
    try {
        return await navigator.clipboard.readText();
    } catch {
        return null;
    }
}

/** Focuses `input`, unless the helm has meanwhile gone on from `button` to
 * another control. */
export function focusUnlessMovedOn(input, button) {
    const active = document.activeElement;
    if (active === button || active === document.body) input?.focus();
}

/**
 * Makes a paste replace the whole text of `input`, not only the selection: a
 * position pasted into the middle of another one is neither.
 */
export function replaceOnPaste(input) {
    input?.addEventListener('paste', () => input.select());
}
