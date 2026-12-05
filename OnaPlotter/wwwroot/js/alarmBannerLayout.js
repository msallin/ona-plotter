// Alarm banner height measurement.
//
// On a phone the alarm banner moves under the topbar while a bottom edit
// panel or the anchor alarm card is up, where the toast stack also
// drops in. The toasts start below it, but the banner's height varies
// (one alarm or two, a wrapped message, the "+N more" row), so this
// module publishes the stack's live height as --alarm-banner-h on the
// document root. MainLayout keeps the (possibly empty) stack in the DOM
// and attaches once. Every layout decision stays in app.css.

const PROP = '--alarm-banner-h';

let _observer = null;

/**
 * Height to publish for the banner stack: whole px, rounded up so a
 * fractional layout height never leaves a 1 px overlap; 0 for an empty
 * stack or a bad reading.
 *
 * Example: 167.4 -> 168; 0 -> 0; NaN -> 0.
 *
 * @param {number} height  rendered height of the stack in px
 * @returns {number}
 */
export function bannerHeight(height) {
    return height > 0 ? Math.ceil(height) : 0;
}

/**
 * Start publishing the banner stack's height. Re-attaching (the layout
 * re-initialised) replaces the previous observer.
 *
 * @param {HTMLElement} stack  the .alarm-banner-stack element
 */
export function observeAlarmBanner(stack) {
    detachAlarmBanner();
    if (!stack) return;
    const root = document.documentElement;
    const publish = () => {
        root.style.setProperty(PROP, `${bannerHeight(stack.getBoundingClientRect().height)}px`);
    };
    _observer = new ResizeObserver(publish);
    _observer.observe(stack);
    publish();
}

/** Stop observing and drop the published height. */
export function detachAlarmBanner() {
    if (!_observer) return;
    _observer.disconnect();
    _observer = null;
    document.documentElement.style.removeProperty(PROP);
}
