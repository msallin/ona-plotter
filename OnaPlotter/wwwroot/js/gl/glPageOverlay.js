// What the page puts over Engine A's chart (C# GlPageOverlay,
// ContextMenuLayer): whether an alarm banner or the auth warning chip
// covers a chart point now, and the long-press buzz. Leaflet's long-press
// asks the same at fire time: a banner that popped in under a held finger
// keeps the finger's pointer on the chart, so only the page can tell the
// helm is touching the alarm, not the chart.
//
// Imported by C# on its own (not part of the glInterop bundle). Keeps no
// state.

/** The elements that may cover the chart and take a held finger's press. */
export const COVERING = '.alarm-banner-stack, .auth-warning-chip';

/**
 * Whether an element matching COVERING is on top at chart point (x, y),
 * CSS px in the canvas of the map in element `elementId`.
 * Example: a banner over the canvas's top 80 px ->
 * coveredAt('mapDiv', 100, 40) true.
 */
export function coveredAt(elementId, x, y, doc = globalThis.document) {
    const canvas = doc.getElementById(elementId)?.querySelector('canvas');
    if (!canvas) return false;
    const r = canvas.getBoundingClientRect();
    const el = doc.elementFromPoint(r.left + x, r.top + y);
    return !!el?.closest?.(COVERING);
}

/** A short buzz where the device has one (navigator.vibrate). */
export function vibrate(ms, nav = globalThis.navigator) {
    if (typeof nav?.vibrate === 'function') nav.vibrate(ms);
}
