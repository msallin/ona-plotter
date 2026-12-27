// Apply theme + night-mode classes to <html> instead of just .page.
// The problem: html/body reads `background-color: var(--sk-bg)` at the
// root's inherited scope, so a .page-level override doesn't reach
// them. Everything inside .page shifts to the new palette, but the
// body backdrop and any chrome outside .page stay default-coloured.
// Putting the classes on <html> lets every descendant (including
// body) see the redefined CSS tokens, which is the difference
// between a usable light theme and one where every page-level h1/h2
// renders dark-on-dark because the body never repainted.
//
// setTheme / setNightMode are called from MainLayout whenever the
// palette changes: a theme or night-mode setting, or an OS dark / light
// flip that observeSystemScheme reports (the theme "system" follows it).
// MainLayout gates all three in one place, so the map palette refreshes
// once per real change.

import { EFFECTIVE_LIGHT_CLASS, NIGHT_CLASS, THEMES, themeClass } from '../themeClasses.js';

// The one OS colour-scheme query: data-bs-theme, theme-effective-light
// and the scheme listener all read it, so they never disagree (a browser
// reporting no preference is light for all three).
export const DARK_SCHEME_QUERY = '(prefers-color-scheme: dark)';

function osIsDark() {
    return typeof window !== 'undefined' && !!window.matchMedia
        && window.matchMedia(DARK_SCHEME_QUERY).matches;
}

export function setNightMode(enabled) {
    document.documentElement.classList.toggle(NIGHT_CLASS, !!enabled);
}

export function setTheme(theme) {
    const html = document.documentElement;
    // Whitelist mirrors IAppSettings.Theme normalisation. Dropping any
    // unknown value to "system" keeps storage corruption from putting
    // the document into a class-injection state.
    for (const t of THEMES) html.classList.remove(themeClass(t));
    const safe = THEMES.includes(theme) ? theme : 'system';
    html.classList.add(themeClass(safe));
    // Keep Bootstrap's data-bs-theme in lockstep so .form-check / .btn /
    // .form-control pick the right token set instead of staying in the
    // index.html bootstrap value while our --sk-* palette flipped. We
    // collapse high-contrast to "light" because Bootstrap only ships
    // two palettes; our high-contrast is a light variant with thicker
    // chrome, not a third Bootstrap palette. System resolves through
    // prefers-color-scheme so iOS dark-at-night flows match.
    const bs = safe === 'dark' || (safe === 'system' && osIsDark()) ? 'dark' : 'light';
    html.setAttribute('data-bs-theme', bs);
    // True for every light palette, whichever theme name led to it: CSS
    // rules use one `:where(.theme-effective-light) X` selector instead of
    // one per theme name plus a media query for the system theme, which
    // keeps app.css overrides single-source and their specificity calm.
    //
    // An OS flip is not handled here: MainLayout hears it through
    // observeSystemScheme and calls setTheme again.
    html.classList.toggle(EFFECTIVE_LIGHT_CLASS, bs === 'light');
}

// The one OS colour-scheme listener: reports every prefers-color-scheme
// flip (sunset, manual switch, schedule) to `dotNetRef.method(isDark)`
// and returns whether the OS is dark now. A second call replaces the
// first listener. False, and no listener, without matchMedia.
let _schemeMql = null;
let _schemeListener = null;

export function observeSystemScheme(dotNetRef, method) {
    unobserveSystemScheme();
    if (typeof window === 'undefined' || !window.matchMedia) return false;
    _schemeMql = window.matchMedia(DARK_SCHEME_QUERY);
    // A rejected upcall (the layout gone mid-teardown, a circuit drop) is
    // noise, as in deadman.js: swallow it.
    _schemeListener = (e) => { dotNetRef.invokeMethodAsync(method, !!e.matches).catch(() => {}); };
    _schemeMql.addEventListener('change', _schemeListener);
    return !!_schemeMql.matches;
}

export function unobserveSystemScheme() {
    if (_schemeMql && _schemeListener) _schemeMql.removeEventListener('change', _schemeListener);
    _schemeMql = null;
    _schemeListener = null;
}
