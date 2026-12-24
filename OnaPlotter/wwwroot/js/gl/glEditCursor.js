// The crosshair cursor over the chart while measuring (C#
// GlEditCursor; app.css .ona-gl-measuring).
//
// Imported by C# on its own (not part of the glInterop bundle). Keeps no
// state.

/** Shows the crosshair over the map in element `elementId`, or the
 *  chart's own cursor again; a no-op without a map there. */
export function setCrosshair(elementId, crosshair, doc = globalThis.document) {
    doc.getElementById(elementId)?.querySelector('[data-ona-map]')?.classList.toggle('ona-gl-measuring', crosshair);
}
