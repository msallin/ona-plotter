// Alarm banner height measurement.
//
// Under the topbar the alarm banner shares its band with the snooze chips
// and the toast stack, which start below it (on a phone only while a bottom
// edit panel or the anchor alarm card moves the banner up there). Its
// height varies (one alarm or more, a wrapped message, the "+N more" row,
// Big screen mode), so this module publishes the stack's live height as
// --alarm-banner-h on the document root, writing only when the whole-px
// height changes. AlarmBanner.razor keeps the (possibly empty) stack in the DOM
// and attaches once. Every layout decision stays in the CSS.

const PROP = '--alarm-banner-h';

let _observer = null;
// The px currently on the root, null while none is: a resize that rounds to
// the same height writes nothing.
let _published = null;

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
        // Rounded up, so that a fractional height leaves no overlap of 1 px.
        const px = Math.ceil(stack.getBoundingClientRect().height);
        if (px === _published) return;
        _published = px;
        root.style.setProperty(PROP, `${px}px`);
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
    _published = null;
    document.documentElement.style.removeProperty(PROP);
}
