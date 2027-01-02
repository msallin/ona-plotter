// The class names themeApply.js puts on <html> for the palette, for whoever
// reads or watches them. tokens.css and map.css key --sk-bg and the
// chart's background on these (PALETTE_CLASSES); a future rule keyed on another class would be
// missed by glRenderer.js, which re-reads the background when one of them
// changes. index.html's boot script (a classic script, which cannot import)
// keeps its own copy of the names.

export const NIGHT_CLASS = 'night-mode-global';
export const EFFECTIVE_LIGHT_CLASS = 'theme-effective-light';
export const THEMES = Object.freeze(['light', 'dark', 'system', 'high-contrast']);
export const themeClass = (theme) => 'theme-' + theme;
export const PALETTE_CLASSES = Object.freeze([NIGHT_CLASS, EFFECTIVE_LIGHT_CLASS, ...THEMES.map(themeClass)]);
