// The bench's engine providers: the readers an engine registers so the
// bench (bench.js) can ask it for texture bytes, frame cost and tiles in
// flight. Engines import this module, not bench.js.
//
// The registry lives on globalThis, not in this module's scope: the
// Release bundle inlines this module into leafletInterop's hashed bundle,
// while the History map (historyMapLayer.js) and the bench runner
// (bench.js, imported by C#) load js/benchProviders.js on their own, so
// the module runs as more than one copy and every copy must reach the one
// registry. That is also why it holds no state of its own
// (scripts/__tests__/bundleInterop.test.mjs checks it).
//
// An engine registers its readers when its map comes up and releases them
// with the map (release clears a slot only if it still holds the same
// reader, so a map torn down after the next map registered cannot remove
// the new map's reader: the rule of mapTestHandle.removeTestHandle). An
// engine without a reader registers null, so a reader of an engine that
// went away is never read.

/** The registry; each slot holds a function or null. */
export const providers = (globalThis.__onaBenchProviders ??= {
    textureBytes: null,
    frameCost: null,
    pendingTiles: null,
});

// `() => bytes` of textures the engine holds on the GPU.
export function setTextureBytesProvider(fn) {
    providers.textureBytes = typeof fn === 'function' ? fn : null;
}

export function releaseTextureBytesProvider(fn) {
    if (providers.textureBytes === fn) providers.textureBytes = null;
}

// `() => ms` of the work the engine's last frame took (its own render,
// not the browser's composite). Read once per sampled frame, so it must
// be cheap and must not allocate.
export function setFrameCostProvider(fn) {
    providers.frameCost = typeof fn === 'function' ? fn : null;
}

export function releaseFrameCostProvider(fn) {
    if (providers.frameCost === fn) providers.frameCost = null;
}

// `() => count` of tiles the current view needs that are not yet drawn
// in full: not yet requested, in flight, decoding or uploading (also
// re-uploading after a context restore), or still fading in; a tile that
// failed for good is not outstanding. It must count from the moment the
// camera or the context changes, so an engine that selects its tiles on
// its next frame reports them (or a non-zero placeholder) from the change
// on. Read once per frame while a full-frame wait runs, so it must be
// cheap and must not allocate. Without one, every frame counts as full.
export function setPendingTilesProvider(fn) {
    providers.pendingTiles = typeof fn === 'function' ? fn : null;
}

export function releasePendingTilesProvider(fn) {
    if (providers.pendingTiles === fn) providers.pendingTiles = null;
}
