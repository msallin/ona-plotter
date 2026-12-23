// Engine A's range-scale chip (C# GlRangeScale, RangeScaleLayer): the
// Leaflet chart's .ona-range-scale chip (leafletInterop.js initRangeScale),
// the same three spans under the same CSS, so it sits in the bottom-centre
// column above the card stack and fades in and out the same way. C# picks
// the reading and decides when it shows and fades; this module only writes
// the DOM, and only what changed (a pinch updates it every frame).
//
// Imported by C# on its own (not part of the glInterop bundle). One chip per
// page, the chart's: each mount answers a new id, and every call names the
// id it was given, so a chart torn down after the next one mounted (an
// async page change) neither writes to nor removes the new chip.

let chip = null;
let lastId = 0;

/**
 * Mounts the chip for the map in element `elementId`, in the chart's
 * upright viewport (.map-viewport) when there is one, else in the map's
 * element, and answers its id. A second mount replaces the first. 0 (and
 * nothing mounted) without that element.
 */
export function mount(elementId, doc = globalThis.document) {
    if (chip) unmount(chip.id);
    const map = doc.getElementById(elementId);
    if (!map) return 0;
    const parent = map.closest('.map-viewport') ?? map;
    const el = doc.createElement('div');
    el.className = 'ona-range-scale';
    const label = doc.createElement('span');
    label.className = 'ona-range-scale-label';
    const bar = doc.createElement('span');
    bar.className = 'ona-range-scale-bar';
    const zoom = doc.createElement('span');
    zoom.className = 'ona-range-scale-zoom';
    el.append(label, bar, zoom);
    parent.append(el);
    chip = { id: ++lastId, el, label, bar, zoom, timer: null, shown: { label: null, width: null, zoom: null } };
    return chip.id;
}

// The chip mounted as `id`, or null when another one (or none) is.
function current(id) {
    return chip && chip.id === id ? chip : null;
}

/**
 * Writes chip `id`'s reading: `label` ("0.5 nm"), the bar `widthPx` wide, the
 * zoom rounded ("z14") and the title with the zoom whole
 * ("Range: 0.5 nm - Zoom 14.5"); each DOM write only when its value changed.
 */
export function update(id, label, widthPx, zoom) {
    const c = current(id);
    if (!c) return;
    const shown = c.shown;
    if (label !== shown.label) c.label.textContent = label;
    if (widthPx !== shown.width) c.bar.style.width = `${widthPx}px`;
    if (zoom !== shown.zoom) c.zoom.textContent = `z${Math.round(zoom)}`;
    if (label !== shown.label || zoom !== shown.zoom) c.el.title = `Range: ${label} - Zoom ${zoom}`;
    shown.label = label;
    shown.width = widthPx;
    shown.zoom = zoom;
}

/** Shows the chip, cancelling a pending fade. */
export function show(id) {
    const c = current(id);
    if (!c) return;
    clearTimer(c);
    c.el.classList.add('visible');
}

/** Fades the chip `ms` from now (the CSS transition does the fade). */
export function linger(id, ms) {
    const c = current(id);
    if (!c) return;
    clearTimer(c);
    c.timer = setTimeout(() => c.el.classList.remove('visible'), ms);
}

/** Hides the chip whatever else asks (.ona-range-scale-hidden). */
export function setHidden(id, hidden) {
    const c = current(id);
    if (!c) return;
    c.el.classList.toggle('ona-range-scale-hidden', !!hidden);
}

/** Takes chip `id` off the page; a no-op for any other id. */
export function unmount(id) {
    const c = current(id);
    if (!c) return;
    clearTimer(c);
    c.el.remove();
    chip = null;
}

function clearTimer(c) {
    if (c.timer !== null) {
        clearTimeout(c.timer);
        c.timer = null;
    }
}
