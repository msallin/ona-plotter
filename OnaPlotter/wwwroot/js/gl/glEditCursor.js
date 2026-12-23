// The crosshair cursor over Engine A's chart while measuring (C#
// GlEditCursor; app.css .ona-gl-measuring), as measureLayer.js shows it on
// the Leaflet map.
//
// Imported by C# on its own (not part of the glInterop bundle). Keeps no
// state.

/** Shows the crosshair over the GL map in element `elementId`, or the
 *  chart's own cursor again; a no-op without a GL map there. */
export function setCrosshair(elementId, crosshair, doc = globalThis.document) {
    doc.getElementById(elementId)?.querySelector('[data-ona-map="gl"]')?.classList.toggle('ona-gl-measuring', crosshair);
}
