// Theme colour specs as C# sends them: a plain CSS colour ("#a78bfa") or a
// theme token with a fallback ("var(--map-own, #ec4899)"), resolved
// against the live :root custom properties so a theme flip recolours on
// the next render. Shared by the Leaflet History map and the GL renderer.

// Matches "var(--map-own, #ec4899)" -> name "--map-own", fallback "#ec4899".
// Matches "var(--map-own)"          -> name "--map-own", fallback undefined.
const CSS_VAR_PATTERN = /^var\(\s*(--[\w-]+)\s*(?:,\s*(.+?))?\s*\)$/;

/**
 * Resolve a colour spec to a concrete colour string. Pure: the custom
 * property lookup is injected so node:test can exercise it.
 * @param {string} spec plain colour or "var(--token, fallback)".
 * @param {(name: string) => string} readVar returns the token's value or "".
 * @returns {string}
 */
export function resolveColor(spec, readVar) {
    if (typeof spec !== 'string') return '';
    const m = CSS_VAR_PATTERN.exec(spec.trim());
    if (!m) return spec;
    const value = (readVar(m[1]) || '').trim();
    return value || (m[2] ?? '').trim();
}
