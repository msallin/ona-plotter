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

// The one OS colour-scheme query: data-bs-theme, theme-effective-light
// and the scheme listener all read it, so they never disagree (a browser
// reporting no preference is light for all three).
export const DARK_SCHEME_QUERY = '(prefers-color-scheme: dark)';

function osIsDark() {
    return typeof window !== 'undefined' && !!window.matchMedia
        && window.matchMedia(DARK_SCHEME_QUERY).matches;
}

export function setNightMode(enabled) {
    const html = document.documentElement;
    // Single binary class: one red-shift on/off matches the helm's
    // binary mental model better than a multi-preset cycle. Defensive
    // teardown of the per-preset night-mode-* classes so a stale one
    // left on <html> by an older build can't linger.
    for (const p of ['soft', 'amber', 'red', 'dusk']) {
        html.classList.remove('night-mode-' + p);
    }
    html.classList.toggle('night-mode-global', !!enabled);
}

export function setTheme(theme) {
    const html = document.documentElement;
    // Whitelist mirrors IAppSettings.Theme normalisation. Dropping any
    // unknown value to "system" keeps storage corruption from putting
    // the document into a class-injection state.
    const known = ['light', 'dark', 'system', 'high-contrast'];
    for (const t of known) html.classList.remove('theme-' + t);
    const safe = known.includes(theme) ? theme : 'system';
    html.classList.add('theme-' + safe);
    // Keep Bootstrap's data-bs-theme in lockstep so .form-check / .btn /
    // .form-control pick the right token set instead of staying in the
    // index.html bootstrap value while our --sk-* palette flipped. We
    // collapse high-contrast to "light" because Bootstrap only ships
    // two palettes; our high-contrast is a light variant with thicker
    // chrome, not a third Bootstrap palette. System resolves through
    // prefers-color-scheme so iOS dark-at-night flows match.
    const systemDark = safe === 'system' && osIsDark();
    let bs;
    if (safe === 'dark') bs = 'dark';
    else if (safe === 'system') bs = systemDark ? 'dark' : 'light';
    else bs = 'light';   // light + high-contrast
    html.setAttribute('data-bs-theme', bs);
    applyEffectiveLight(safe, systemDark);
}

// Synthetic class that's true when the page should render in a light
// palette: explicit theme-light, theme-high-contrast, OR theme-system
// resolved against a light OS via prefers-color-scheme. CSS rules use
// a single `:where(.theme-effective-light) X` selector instead of three
// hand-rolled ones (one per theme name + a media-query-wrapped system
// mirror), which keeps app.css overrides single-source and the cascade
// and specificity calm.
//
// An OS flip is not handled here: MainLayout hears it through
// observeSystemScheme and calls setTheme again.
function applyEffectiveLight(safeTheme, systemDark) {
    const isLightExplicit = safeTheme === 'light' || safeTheme === 'high-contrast';
    document.documentElement.classList.toggle('theme-effective-light',
        isLightExplicit || (safeTheme === 'system' && !systemDark));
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
    // noise, as in visibility.js and deadman.js: swallow it.
    _schemeListener = (e) => { dotNetRef.invokeMethodAsync(method, !!e.matches).catch(() => {}); };
    _schemeMql.addEventListener('change', _schemeListener);
    return !!_schemeMql.matches;
}

export function unobserveSystemScheme() {
    if (_schemeMql && _schemeListener) _schemeMql.removeEventListener('change', _schemeListener);
    _schemeMql = null;
    _schemeListener = null;
}
