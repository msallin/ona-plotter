/**
 * Pure filters for the chart's global keydown handler (leafletInterop
 * enableKeyboardShortcuts). Kept free of Leaflet so node can test them.
 */

/**
 * Whether a keydown target is somewhere the helm is typing or picking a
 * value, so single-letter shortcuts must stay with the element.
 */
export function isTypingTarget(target) {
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
export function shortcutKey(e) {
    if (e.repeat) return null;
    return typeof e.key === 'string' && e.key.length > 0 ? e.key.toLowerCase() : null;
}
