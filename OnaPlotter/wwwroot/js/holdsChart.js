// Tells C# HoldsChart whether the overlay it stands in is shown. CSS hides some
// overlays without closing them, when the window or the map changes its layout
// tier (the navigation drawer, the Add menu, the place search): what the helm
// no longer sees must not hold the chart.

/**
 * Reports to `listener` each time `marker` (HoldsChart's element, 1 px wide
 * while shown) is hidden by CSS or shown again:
 * `listener.invokeMethodAsync('OnShown', shown)`. Hidden from the start is
 * reported at once. Ends when the marker leaves the page.
 *
 * @param {HTMLElement} marker
 * @param {{ invokeMethodAsync: Function }} listener
 */
export function watchShown(marker, listener) {
    let told = true;
    const report = (_, sizes) => {
        if (!marker.isConnected) {
            sizes?.disconnect();
            return;
        }
        const shown = marker.offsetWidth > 0;
        if (shown === told) return;
        told = shown;
        // The overlay may have closed meanwhile: nobody is there to tell.
        listener.invokeMethodAsync('OnShown', shown).catch(() => {});
    };
    new ResizeObserver(report).observe(marker);
    // The observer says nothing of an element that is hidden when it starts.
    report();
}
