// The chart engine a Playwright run tests (MAP_ENGINE), and how it
// reaches the app: the ?mapEngine= one-boot override (the app's
// MapEngine.QueryParameter; it never persists). Pure, so node tests pin
// it without a browser (scripts/__tests__/uiTests.test.mjs).

import { ENGINE } from '../OnaPlotter/wwwroot/js/domHookKinds.js';

const KNOWN = Object.values(ENGINE);

/**
 * MAP_ENGINE checked against the engines the app knows; '' when unset (the
 * app boots the persisted engine, as a helm's would). A misspelt engine
 * throws: the app would ignore it and the run would silently test the
 * persisted engine instead.
 *   resolveMapEngine(undefined) -> ''     resolveMapEngine('gl') -> 'gl'
 *   resolveMapEngine('webgl')   -> throws
 */
export function resolveMapEngine(value) {
    const engine = value ?? '';
    if (engine !== '' && !KNOWN.includes(engine)) {
        throw new Error(`MAP_ENGINE=${engine} is not an engine the app knows (${KNOWN.join(', ')})`);
    }
    return engine;
}

/** The engine the map should report in data-ona-map for `engine`. */
export function expectedEngine(engine) {
    return engine || ENGINE.leaflet;
}

/**
 * `url` resolved against `baseURL` with the engine override added; `url`
 * unchanged when no engine is picked. Engine A also gets glSoftware=1:
 * CI's Chromium draws WebGL with SwiftShader, which the renderer refuses
 * as a software rasteriser unless the page allows it.
 *   ('map', 'http://h:5282/', 'leaflet')     -> 'http://h:5282/map?mapEngine=leaflet'
 *   ('/map?focus=1', 'http://h/app/', 'gl')  -> 'http://h/map?focus=1&mapEngine=gl&glSoftware=1'
 *   ('map', 'http://h/', '')                 -> 'map'
 */
export function withMapEngine(url, baseURL, engine) {
    if (!engine) return url;
    const resolved = new URL(url, baseURL);
    resolved.searchParams.set('mapEngine', engine);
    if (engine === ENGINE.gl) resolved.searchParams.set('glSoftware', '1');
    return resolved.href;
}
