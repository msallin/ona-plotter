// The DOM around Engine A's canvas: zoom buttons, attribution, the hover
// tooltip and the cursor. C# decides content and state; this module only
// builds the elements and places the tooltip at the pointer. It reuses
// Leaflet's control and tooltip classes (leaflet.css is loaded app-wide)
// so the History page looks the same on both engines until the
// engine-neutral popup host replaces them.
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
    controls.className = 'leaflet-control-container';
    const topLeft = doc.createElement('div');
    topLeft.className = 'leaflet-top leaflet-left';
    const bottomRight = doc.createElement('div');
    bottomRight.className = 'leaflet-bottom leaflet-right';
    const attribution = doc.createElement('div');
    attribution.className = 'leaflet-control-attribution leaflet-control';
    attribution.setAttribute(ATTR.attribution, '');
    bottomRight.append(attribution);
    controls.append(topLeft, bottomRight);

    const tooltipPane = doc.createElement('div');
    tooltipPane.className = 'leaflet-pane leaflet-tooltip-pane';
    const tooltip = doc.createElement('div');
    tooltip.className = 'leaflet-tooltip leaflet-tooltip-top';
    tooltip.setAttribute('role', 'tooltip');
    tooltip.style.display = 'none';
    tooltipPane.append(tooltip);
    container.append(tooltipPane, controls);

    // The zoom bar, once C# sets its state.
    let zoomIn = null;
    let zoomOut = null;
    const onIn = (e) => { e.preventDefault(); e.stopPropagation(); if (!zoomIn.classList.contains('leaflet-disabled')) onZoom(1); };
    const onOut = (e) => { e.preventDefault(); e.stopPropagation(); if (!zoomOut.classList.contains('leaflet-disabled')) onZoom(-1); };
    function addZoomBar() {
        const bar = doc.createElement('div');
        bar.className = 'leaflet-control-zoom leaflet-bar leaflet-control';
        zoomIn = button(doc, 'leaflet-control-zoom-in', 'Zoom in', '+');
        zoomOut = button(doc, 'leaflet-control-zoom-out', 'Zoom out', '−');
        zoomIn.setAttribute(ATTR.zoomIn, '');
        zoomOut.setAttribute(ATTR.zoomOut, '');
        zoomIn.addEventListener('click', onIn);
        zoomOut.addEventListener('click', onOut);
        bar.append(zoomIn, zoomOut);
        topLeft.append(bar);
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
        get tooltipShown() { return shown; },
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
        /** Leaflet's direction "top": centred above the point. */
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
            zoomIn.classList.toggle('leaflet-disabled', !canIn);
            zoomIn.setAttribute('aria-disabled', String(!canIn));
            zoomOut.classList.toggle('leaflet-disabled', !canOut);
            zoomOut.setAttribute('aria-disabled', String(!canOut));
        },
        destroy() {
            zoomIn?.removeEventListener('click', onIn);
            zoomOut?.removeEventListener('click', onOut);
            controls.removeEventListener('pointerdown', stop);
            tooltipPane.remove();
            controls.remove();
        },
    };
}

function button(doc, className, title, text) {
    const a = doc.createElement('a');
    a.className = className;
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
