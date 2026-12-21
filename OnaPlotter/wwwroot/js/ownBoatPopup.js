/**
 * Own-boat popup HTML: the AIS popup's shape minus the vessel-lookup
 * links and buddy toggle. Rebuilt on every popupopen from the boat
 * marker's latest fix so the numbers track nav updates live. MMSI and
 * callsign come off the SignalK feed and are escaped like any other
 * server string.
 */

import { MS_TO_KNOTS } from './format.js';
import { esc } from './popupHelpers.js';

/**
 * @param {{lat?: number, lon?: number, sogMs?: number,
 *          readout?: {heading?: string, cog?: string}}} data
 *        `readout` is C#'s text in the helm's reference, T / M included
 *        (Directions.Text); the drawn angles are true north
 *        and never printed here.
 * @param {string|null} ownMmsi
 * @param {string|null} ownCallsign
 * @param {(mmsi: string) => string} flagUrl signalk-flags image URL for an MMSI
 */
export function buildSelfPopupHtml(data, ownMmsi, ownCallsign, flagUrl) {
    const lat = data.lat, lon = data.lon;
    const sog = data.sogMs != null ? (data.sogMs * MS_TO_KNOTS).toFixed(1) : '--';
    const cog = data.readout?.cog ?? '--\u00b0';
    const hdg = data.readout?.heading ?? '--\u00b0';
    // C#'s positionStale: the fix is the last known one, not live. Say
    // so beside it, so nobody reads it onto the VHF as the boat's
    // position now.
    const pos = (lat != null && lon != null)
        ? `${lat.toFixed(5)}, ${lon.toFixed(5)}` + (data.positionStale ? ' <span class="popup-stale">(last fix, not live)</span>' : '')
        : '--';
    // Country flag from the signalk-flags plugin when the own MMSI is
    // known; hidden on error (plugin not installed).
    const flagHtml = ownMmsi
        ? `<img class="ais-popup-flag" src="${esc(flagUrl(ownMmsi))}" alt="" onerror="this.style.display='none'">`
        : '';
    // Identity rows only when known. The helm reads the MMSI off the
    // popup onto the VHF mic during distress comms.
    const mmsiRow = ownMmsi
        ? `<tr><td>MMSI</td><td>${esc(ownMmsi)}</td></tr>`
        : '';
    const callsignRow = ownCallsign
        ? `<tr><td>Call</td><td>${esc(ownCallsign)}</td></tr>`
        : '';
    return `<div class="ais-popup-content">` +
        `<div class="ais-popup-title">${flagHtml}&#9733; Own boat</div>` +
        `<table class="ais-popup-table">` +
            `<tr><td>Pos</td><td>${pos}</td></tr>` +
            `<tr><td>SOG</td><td>${sog} kn</td></tr>` +
            `<tr><td>COG</td><td>${esc(cog)}</td></tr>` +
            `<tr><td>HDG</td><td>${esc(hdg)}</td></tr>` +
            mmsiRow +
            callsignRow +
        `</table>` +
        `</div>`;
}
