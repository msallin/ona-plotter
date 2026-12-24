// The DOM around the chart's canvas: zoom buttons, attribution and the
// hover tooltip. C# decides content and state; this module only builds
// the elements and places the tooltip at the pointer. app.css styles them
// (.ona-map-tooltip, .ona-map-attribution, .ona-map-zoom).
//
// The elements carry the data-ona-* chrome hooks of the DOM hook contract
// (OnaPlotter.UiTests/README.md, "DOM hooks"; names from domHookKinds.js):
// the attribution with the map, the zoom buttons where the map draws its
// own. The zoom bar is built when C# first sets the buttons' state
// (setZoomButtons): the History map does at mount, the chart
// page never does (its zoom buttons are the topbar's, outside the map).
//
// The tooltip follows the pointer on every hover move, so placing it
// writes no string where the browser has CSS Typed OM: one translate
// whose two lengths are rewritten in place. Elsewhere (Firefox) it writes
// the transform string.

import { ATTR } from '../domHookKinds.js';

/** A reusable Typed OM translate, or null when `css` (the globals) has
 *  no Typed OM. */
export function createTranslate(css) {
    if (typeof css?.CSS?.px !== 'function' || typeof css.CSSTranslate !== 'function'
        || typeof css.CSSTransformValue !== 'function') return null;
    const x = css.CSS.px(0);
    const y = css.CSS.px(0);
    const value = new css.CSSTransformValue([new css.CSSTranslate(x, y, css.CSS.px(0))]);
    return { x, y, value };
}

/** `css` defaults to the browser globals; tests pass their own. */
export function createChrome(container, doc, onZoom, css = globalThis) {
    const controls = doc.createElement('div');
    controls.className = 'ona-map-controls';
    const attribution = doc.createElement('div');
    attribution.className = 'ona-map-attribution';
    attribution.setAttribute(ATTR.attribution, '');
    controls.append(attribution);

    const tooltip = doc.createElement('div');
    tooltip.className = 'ona-map-tooltip';
    tooltip.setAttribute('role', 'tooltip');
    tooltip.style.display = 'none';
    container.append(tooltip, controls);

    // The zoom bar, once C# sets its state.
    let zoomIn = null;
    let zoomOut = null;
    let canZoomIn = false;
    let canZoomOut = false;
    const onIn = (e) => { e.preventDefault(); e.stopPropagation(); if (canZoomIn) onZoom(1); };
    const onOut = (e) => { e.preventDefault(); e.stopPropagation(); if (canZoomOut) onZoom(-1); };
    function addZoomBar() {
        const bar = doc.createElement('div');
        bar.className = 'ona-map-zoom';
        zoomIn = button(doc, 'Zoom in', '+');
        zoomOut = button(doc, 'Zoom out', '−');
        zoomIn.setAttribute(ATTR.zoomIn, '');
        zoomOut.setAttribute(ATTR.zoomOut, '');
        zoomIn.addEventListener('click', onIn);
        zoomOut.addEventListener('click', onOut);
        bar.append(zoomIn, zoomOut);
        controls.append(bar);
    }
    // Keeps a press on a control from reaching the canvas as a pan.
    const stop = (e) => e.stopPropagation();
    controls.addEventListener('pointerdown', stop);

    let shown = false;
    let width = 0;
    let height = 0;
    let placedX = NaN;
    let placedY = NaN;
    const translate = typeof tooltip.attributeStyleMap?.set === 'function' ? createTranslate(css) : null;

    return {
        setTooltip(html) {
            if (html === null || html === undefined) {
                tooltip.style.display = 'none';
                shown = false;
                return;
            }
            tooltip.innerHTML = html;
            tooltip.style.display = '';
            width = tooltip.offsetWidth;
            height = tooltip.offsetHeight;
            shown = true;
            placedX = NaN;
        },
        /** Centres the tooltip above the point (container CSS px). */
        placeTooltip(x, y) {
            if (!shown || (x === placedX && y === placedY)) return;
            placedX = x;
            placedY = y;
            const left = Math.round(x - width / 2);
            const top = Math.round(y - height);
            if (translate !== null) {
                translate.x.value = left;
                translate.y.value = top;
                tooltip.attributeStyleMap.set('transform', translate.value);
            } else {
                tooltip.style.transform = `translate3d(${left}px, ${top}px, 0)`;
            }
        },
        setAttribution(html) { attribution.innerHTML = html; },
        /** Shows the zoom buttons (built on the first call), enabled per
         *  direction. */
        setZoomButtons(canIn, canOut) {
            if (zoomIn === null) addZoomBar();
            canZoomIn = canIn;
            canZoomOut = canOut;
            zoomIn.setAttribute('aria-disabled', String(!canIn));
            zoomOut.setAttribute('aria-disabled', String(!canOut));
        },
        destroy() {
            zoomIn?.removeEventListener('click', onIn);
            zoomOut?.removeEventListener('click', onOut);
            controls.removeEventListener('pointerdown', stop);
            tooltip.remove();
            controls.remove();
        },
    };
}

function button(doc, title, text) {
    const a = doc.createElement('a');
    a.href = '#';
    a.title = title;
    a.setAttribute('role', 'button');
    a.setAttribute('aria-label', title);
    const span = doc.createElement('span');
    span.setAttribute('aria-hidden', 'true');
    span.textContent = text;
    a.append(span);
    return a;
}
