// Leaflet side of the bake-off scene (IBenchApi, plan WP-F6b): the
// 200 bench icons as divIcon markers with permanent tooltips as their
// labels, and the 5000-point bench track as one polyline per run of
// equal speed bucket, coloured from the palette C# hands over
// (SpeedColor.PaletteFor, exactly as the own track). Used by both
// Leaflet maps: the History page (historyMapLayer.js) and the chart
// page (leafletInterop.js), each with its own scene.
//
// Everything here is a renderer: positions, headings, labels and
// colours arrive decided. The scene is rebuilt only where the payload
// asks: setIcons moves and turns the markers it already has and only
// creates or removes the difference, so the 1 Hz icon push costs what
// Leaflet's own marker update costs.
//
// Also leafletPendingTiles, the bench's "tiles in flight" reader for a
// Leaflet map (bench.js setPendingTilesProvider).

// Doubles per icon in setIcons (BenchScript.IconStride):
// [lat, lon, headingDeg, labelIdx, ...].
export const ICON_STRIDE = 4;

// Pane of the bench icons: above the overlay pane (tracks, 400) and the
// marker pane (600), under tooltips (650), like the AIS markers.
export const BENCH_PANE = 'onaBenchPane';
const BENCH_PANE_Z = '610';

// 24 px arrow pointing north before rotation; the inner span turns. It
// is a block box: a CSS transform does nothing on an inline one.
const ICON_SIZE = 24;
export const ICON_HTML = '<span class="bench-icon-rot" style="display:block;width:24px;height:24px">'
    + '<svg viewBox="0 0 24 24" width="24" height="24" aria-hidden="true">'
    + '<path d="M12 2 L19 21 L12 17 L5 21 Z" fill="#f59e0b" stroke="#1f2937" stroke-width="1.5"/></svg></span>';

/**
 * Splits the bench track into runs of one colour. Segment i (point i to
 * point i+1) takes point i's bucket, so a run ends on the first point of
 * the next run and the line has no gaps.
 * Input:  lonLat [0,0, 1,0, 2,0, 3,0], bucket [5, 5, 7, 7]
 * Output: [{ bucket: 5, latLngs: [[0,0],[0,1],[0,2]] }, { bucket: 7, latLngs: [[0,2],[0,3]] }]
 * (segments 0-1 and 1-2 are bucket 5, segment 2-3 is bucket 7).
 */
export function trackRuns(lonLat, bucket) {
    const points = lonLat.length / 2;
    if (!Number.isInteger(points) || bucket.length !== points) {
        throw new Error(`bench: track needs one bucket per [lon, lat] point: ${lonLat.length} doubles, ${bucket.length} buckets`);
    }
    const runs = [];
    let start = 0;
    for (let i = 1; i < points; i++) {
        // Segment i-1 -> i has bucket[i-1]; a run closes when the next
        // segment's bucket differs, or at the last point.
        if (i === points - 1 || bucket[i] !== bucket[start]) {
            const latLngs = [];
            for (let k = start; k <= i; k++) latLngs.push([lonLat[k * 2 + 1], lonLat[k * 2]]);
            runs.push({ bucket: bucket[start], latLngs });
            start = i;
        }
    }
    return runs;
}

/**
 * The bench's tiles-outstanding reader for a Leaflet map (bench.js
 * setPendingTilesProvider): tiles of the current view, on every tile
 * layer, that are not yet drawn in full. Leaflet creates a view's tiles
 * synchronously with the camera change, marks one `loaded` when its image
 * arrives (or fails) and `active` once its 200 ms fade-in has finished,
 * so "loaded and active" is a tile on screen at full opacity; `current`
 * marks the tiles of the view's level. The tile layers are tracked as
 * they are added and removed, so a read walks the tile layers only (not
 * the hundreds of markers) and allocates nothing.
 * Reads Leaflet 1.9.4's GridLayer._tiles, the vendored version.
 * Example: two tile layers, one with 6 current tiles of which 2 are still
 * fading in, one with 4 drawn -> 2.
 */
export function leafletPendingTiles(map) {
    const grids = [];
    const isGrid = (layer) => typeof layer.isLoading === 'function' && layer._tiles !== undefined;
    const add = (layer) => { if (isGrid(layer) && !grids.includes(layer)) grids.push(layer); };
    map.eachLayer(add);
    map.on('layeradd', (e) => add(e.layer));
    map.on('layerremove', (e) => {
        const i = grids.indexOf(e.layer);
        if (i >= 0) grids.splice(i, 1);
    });
    return () => {
        let pending = 0;
        for (let g = 0; g < grids.length; g++) {
            const tiles = grids[g]._tiles;
            for (const key in tiles) {
                const t = tiles[key];
                if (t.current && !(t.loaded && t.active)) pending++;
            }
        }
        return pending;
    };
}

/** The bench scene on `map`. Every call replaces what it sets
 *  (IBenchApi semantics); clear() removes the whole scene. */
export function createLeafletBenchScene(map) {
    if (!map.getPane(BENCH_PANE)) {
        const pane = map.createPane(BENCH_PANE);
        pane.style.zIndex = BENCH_PANE_Z;
        pane.style.pointerEvents = 'none';
    }
    const icon = L.divIcon({
        className: 'bench-icon',
        html: ICON_HTML,
        iconSize: [ICON_SIZE, ICON_SIZE],
        iconAnchor: [ICON_SIZE / 2, ICON_SIZE / 2],
    });

    let labels = [];
    // Per marker: the marker, its turning element and the label index
    // its tooltip shows.
    const markers = [];
    let track = [];

    function labelOf(idx) {
        return labels[idx] ?? '';
    }

    function addMarker(lat, lon, labelIdx) {
        const marker = L.marker([lat, lon], {
            icon, pane: BENCH_PANE, interactive: false, keyboard: false,
        }).bindTooltip(labelOf(labelIdx), {
            permanent: true, direction: 'right', offset: [ICON_SIZE / 2, 0],
            className: 'bench-label', interactive: false,
        }).addTo(map);
        const rot = marker.getElement()?.firstChild ?? null;
        const entry = { marker, rot, labelIdx, heading: NaN };
        markers.push(entry);
        return entry;
    }

    return {
        setLabels(next) {
            labels = Array.isArray(next) ? next : [];
            for (const m of markers) m.marker.setTooltipContent(labelOf(m.labelIdx));
        },

        setIcons(packed) {
            const n = packed.length / ICON_STRIDE;
            if (!Number.isInteger(n)) throw new Error(`bench: icons come in ${ICON_STRIDE}s: ${packed.length} doubles`);
            while (markers.length > n) markers.pop().marker.remove();
            for (let i = 0; i < n; i++) {
                const o = i * ICON_STRIDE;
                const lat = packed[o];
                const lon = packed[o + 1];
                const heading = packed[o + 2];
                const labelIdx = packed[o + 3];
                const m = i < markers.length ? markers[i] : addMarker(lat, lon, labelIdx);
                m.marker.setLatLng([lat, lon]);
                if (m.labelIdx !== labelIdx) {
                    m.labelIdx = labelIdx;
                    m.marker.setTooltipContent(labelOf(labelIdx));
                }
                if (m.rot !== null && m.heading !== heading) {
                    m.heading = heading;
                    m.rot.style.transform = `rotate(${heading}deg)`;
                }
            }
        },

        // `palette` is the colour per speed bucket.
        setTrack(lonLat, bucket, palette) {
            for (const line of track) line.remove();
            track = trackRuns(lonLat, bucket).map((run) => L.polyline(run.latLngs, {
                color: palette[run.bucket] ?? palette[palette.length - 1],
                weight: 3, opacity: 0.9, interactive: false,
            }).addTo(map));
        },

        clear() {
            while (markers.length > 0) markers.pop().marker.remove();
            for (const line of track) line.remove();
            track = [];
            labels = [];
        },
    };
}
