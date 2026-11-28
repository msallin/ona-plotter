// Non-interactive text label pinned to a chart position, for labels
// that move on every fix (distance rings, COG vector tip, MOB range).
//
// A permanent L.tooltip repositions by toggling direction classes and
// reading offsetWidth / offsetHeight, a forced layout per label per
// move. This draws the label as a zero-size marker icon instead: moving
// it is one transform write, and CSS (.chart-label-*) does the
// placement and the map-rotation counter-turn with no measuring.

/** @typedef {'center' | 'right'} ChartLabelPlacement */

/**
 * @param {*} L Leaflet namespace.
 * @param {[number, number]} latlng
 * @param {string} html Label content.
 * @param {string} className Visual class (the label's look).
 * @param {ChartLabelPlacement} placement Where the text sits relative
 *   to the point: centred on it, or just right of it.
 */
export function createChartLabel(L, latlng, html, className, placement = 'center') {
    const slot = document.createElement('span');
    slot.className = 'chart-label-slot';
    const text = document.createElement('span');
    text.className = `chart-label chart-label--${placement} ${className}`;
    text.innerHTML = html;
    slot.appendChild(text);
    const marker = L.marker(latlng, {
        icon: L.divIcon({ className: 'chart-label-anchor', html: slot, iconSize: [0, 0], iconAnchor: [0, 0] }),
        interactive: false,
        keyboard: false,
        pane: 'tooltipPane',
    });
    marker._chartLabelText = text;
    marker._chartLabelHtml = html;
    return marker;
}

/** Replaces the label's content; a no-op when it is unchanged. */
export function setChartLabelHtml(marker, html) {
    if (marker._chartLabelHtml === html) return;
    marker._chartLabelHtml = html;
    marker._chartLabelText.innerHTML = html;
}
