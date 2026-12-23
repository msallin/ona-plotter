// Calibrates a Leaflet chart layer's maxNativeZoom to what its server
// really has. Some charts declare a deeper maxzoom than their tile pyramid
// reaches (common with MBTiles providers that publish the requested-build
// maxzoom even when the build truncated earlier): once tiles fail at the
// cap, the cap drops by one level and Leaflet upscales the level below
// instead of leaving holes. The rule is decideDownshift (chartDownshift.js).
//
// An <img> doesn't tell a missing tile from a dead link, so an outage
// lowers the cap too. The tiles that lowered it are therefore asked for
// again like failed ones (tileRetry.js), and as soon as one loads, its
// level is put back.
//
//   declared 18, truncated at 16: 18 -> 17 -> 16; on a retry 18 and 17
//     still fail, stays 16
//   an outage at zoom 14:         14 -> 13 -> 12; on a retry 14 loads,
//     back to 14
//
// Pinned by tileRetry.test.js.

import { CHART_DOWNSHIFT_THRESHOLD, decideDownshift } from './chartDownshift.js';
import { asker, retries, retryFailedTiles } from './tileRetry.js';

/**
 * Retries the layer's failed tiles and keeps its maxNativeZoom at what
 * loads. Call it before the layer is added.
 * @param {object} layer  the chart's L.TileLayer
 * @param {string} id     the chart, for the console
 */
export function calibrateNativeZoom(layer, id) {
    const missing = retries(layer);
    /** The last failed tiles at the current cap: how each was asked for. */
    let failing = [];
    /** What lowered the cap, deepest first: the level given up and an <img>
     *  for each tile that failed on it. */
    const lowered = [];

    function setCap(zoom) {
        failing = [];
        layer.options.maxNativeZoom = zoom;
        // Leaflet's own way to a new tile zoom, as after a zoom of the map.
        // Not redraw(): between two zoom levels, where the map rests after
        // a pinch, that asks for tiles of a fractional zoom, and it drops
        // the tiles on screen before the new ones are there.
        if (layer._map) layer._resetView();
    }

    function onFailed({ coords, tile }, url) {
        const cap = layer.options.maxNativeZoom;
        // The same tile once more: zoomed out, the world repeats itself.
        if (coords?.z === cap && failing.some((other) => other.url === url)) return;
        const decision = decideDownshift({
            errorZ: coords?.z,
            currentNative: cap,
            minZoom: layer.options.minZoom,
            priorErrorsAtZ: failing.length,
        });
        if (coords?.z === cap) {
            const { crossOrigin, referrerPolicy } = tile;
            failing = [...failing, { url, crossOrigin, referrerPolicy }].slice(-CHART_DOWNSHIFT_THRESHOLD);
        }
        if (!decision.shouldDownshift) return;
        giveUp(cap);
        setCap(decision.newNative);
        console.warn(`[chart] ${id}: tiles at zoom ${cap} failed; `
            + `downshifted maxNativeZoom to ${decision.newNative}`);
    }

    function giveUp(zoom) {
        const level = { zoom, probes: [] };
        const asks = failing.map(({ url, crossOrigin, referrerPolicy }) => {
            const img = Object.assign(new Image(), { crossOrigin, referrerPolicy });
            img.onload = () => putBack(level);
            level.probes.push(img);
            return asker(img, url);
        });
        lowered.push(level);
        missing.add(level, (anew) => { for (const ask of asks) ask(anew); });
    }

    function putBack(level) {
        const at = lowered.indexOf(level);
        // A deeper one was quicker.
        if (at < 0) return;
        for (const done of lowered.splice(at)) {
            missing.delete(done);
            // As Leaflet lets go of a tile.
            for (const img of done.probes) img.src = L.Util.emptyImageUrl;
        }
        setCap(level.zoom);
        console.info(`[chart] ${id}: zoom ${level.zoom} loads again; maxNativeZoom is back at it`);
    }

    retryFailedTiles(layer, onFailed, missing);
}
