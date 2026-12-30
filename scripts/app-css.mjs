// The app's stylesheet as the browser reads it, for the tests: css/app.css
// is a list of `@import './parts/<name>.css';`, one part per surface.

import { readFileSync } from 'node:fs';

const APP_CSS = new URL('../OnaPlotter/wwwroot/css/app.css', import.meta.url);

/**
 * The parts in the order of their imports, app.css's own rules last.
 * @returns {{ name: string, text: string }[]} name: "parts/tokens.css"
 */
export function appCssParts() {
    const entry = readFileSync(APP_CSS, 'utf8');
    const parts = [...entry.matchAll(/^@import '\.\/(parts\/[\w-]+\.css)';$/gm)]
        .map(([, name]) => ({ name, text: readFileSync(new URL(name, APP_CSS), 'utf8') }));
    return [...parts, { name: 'app.css', text: entry }];
}

export const appCssText = () => appCssParts().map((part) => part.text).join('\n');
