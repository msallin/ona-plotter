// The bench on a Leaflet map (IBenchApi and the tiles-in-flight reader).
// The code behind both, leafletBench.js, loads when the bench first asks
// for either, so a chart without a bench never fetches it. Used by the
// chart page (leafletInterop.js) and the History page (historyMapLayer.js).
//
// The Release bundle keeps this import a separate file
// (scripts/bundle-interop.mjs, LAZY), found next to the bundle in js/.

import {
    setPendingTilesProvider, releasePendingTilesProvider, setTextureBytesProvider, setFrameCostProvider,
} from './benchProviders.js';

const load = () => import('./leafletBench.js');

/**
 * Registers `map` with the bench. Returns
 *   call(method, ...args) -> Promise   one call on the map's bench scene
 *                                      (createLeafletBenchScene), created on
 *                                      the first; nothing after dispose()
 *   dispose()                          before the map is removed
 * Example: call('setLabels', ['A']) loads leafletBench.js, creates the
 * scene and labels it.
 */
export function attachLeafletBench(map) {
    let scene = null;
    let readTiles = null;
    let readerAsked = false;
    let disposed = false;

    // Until the reader is there a tile counts as outstanding, so no frame
    // passes as full unread; the reader counts the layers it finds.
    function pendingTiles() {
        if (readTiles !== null) return readTiles();
        if (!readerAsked) {
            readerAsked = true;
            load().then(
                (m) => { if (!disposed) readTiles = m.leafletPendingTiles(map); },
                (err) => console.warn('[bench] the tile reader did not load', err));
        }
        return 1;
    }

    setPendingTilesProvider(pendingTiles);
    // Leaflet holds no GPU textures and reports no frame cost: clear what
    // an engine before it may have left registered.
    setTextureBytesProvider(null);
    setFrameCostProvider(null);

    return {
        async call(method, ...args) {
            if (disposed) return;
            const { createLeafletBenchScene } = await load();
            if (disposed) return;
            scene ??= createLeafletBenchScene(map);
            scene[method](...args);
        },
        dispose() {
            disposed = true;
            releasePendingTilesProvider(pendingTiles);
            scene?.clear();
        },
    };
}
