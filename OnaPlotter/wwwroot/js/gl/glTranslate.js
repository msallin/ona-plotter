// Moves a DOM element by a translate, for what follows the pointer or the
// camera (glChrome.js' tooltip, glPopup.js' boxes). Where the browser has
// CSS Typed OM, a move writes no string: one translate whose two lengths
// are rewritten in place, handed to the element's attributeStyleMap, which
// copies the value, so one translate serves any number of elements.
// Elsewhere (Firefox) the transform string is written.
//
// No module state: the Release bundle inlines this module, and glPopup.js,
// loaded on its own, imports it a second time.

/** A reusable Typed OM translate, or null when `css` (the globals) has
 *  no Typed OM, or only a part of it. */
function createTranslate(css) {
    if (typeof css?.CSS?.px !== 'function' || typeof css.CSSTranslate !== 'function'
        || typeof css.CSSTransformValue !== 'function') return null;
    const x = css.CSS.px(0);
    const y = css.CSS.px(0);
    const value = new css.CSSTransformValue([new css.CSSTranslate(x, y, css.CSS.px(0))]);
    return { x, y, value };
}

/** A function (el, x, y) that moves `el` there, in CSS px, by its
 *  transform, with the globals `css`. */
export function createMover(css) {
    const translate = createTranslate(css);
    return (el, x, y) => {
        // Per element and call: boxes come and go.
        if (translate !== null && typeof el.attributeStyleMap?.set === 'function') {
            translate.x.value = x;
            translate.y.value = y;
            el.attributeStyleMap.set('transform', translate.value);
        } else {
            el.style.transform = `translate3d(${x}px, ${y}px, 0)`;
        }
    };
}
