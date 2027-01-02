/**
 * PurgeCSS config that cuts Bootstrap down to the rules OnaPlotter uses.
 *
 * The full bootstrap.min.css (the bootstrap devDependency, pinned in
 * package.json) is ~230 KB and the app touches a few percent of its
 * classes. The output, OnaPlotter/wwwroot/css/bootstrap/
 * bootstrap.min.css, is committed and loaded by index.html in place of
 * the full one, so the .NET build needs no Node step.
 *
 * Regenerate after adding a Bootstrap class to any .razor / .cs / .js
 * file, or after updating the bootstrap devDependency (from the repo
 * root, after `npm ci`):
 *   npm run bootstrap:subset
 *
 * Only code counts: comments are dropped before the words are read, so a
 * comment that says "row" or "active" keeps no rule. Classes assembled at
 * runtime from fragments (e.g. "alert-" + kind) are invisible to the
 * extractor; add a pattern to `safelist` when you introduce one.
 */

import { fileURLToPath } from 'node:url';

// Comments in C#, Razor, JS and HTML: /* */, Razor @* *@, <!-- --> and a
// line comment (C#'s /// included) that does not follow a ':' or a quote,
// so "https://..." and "//" strings stay.
//   class="btn" // the row's action    -> class="btn"
//   "https://boat.local/"              -> unchanged
const COMMENT = /\/\*[\s\S]*?\*\/|@\*[\s\S]*?\*@|<!--[\s\S]*?-->|(^|[^:"'\\])\/\/.*$/gm;

/** The words of `content` outside its comments. */
export const codeWords = (content) => content.replace(COMMENT, '$1').match(/[\w-]+/g) ?? [];

// Paths from the repo root, wherever PurgeCSS runs.
const root = fileURLToPath(new URL('../', import.meta.url)).replaceAll('\\', '/');

export default {
    css: [`${root}node_modules/bootstrap/dist/css/bootstrap.min.css`],
    content: [
        `${root}OnaPlotter/**/*.razor`,
        `${root}OnaPlotter/**/*.cs`,
        `${root}OnaPlotter/wwwroot/index.html`,
        `${root}OnaPlotter/wwwroot/js/**/*.js`,
    ],
    // Build output and tests: they style nothing the helm sees.
    skippedContentGlobs: [`${root}OnaPlotter/bin/**`, `${root}OnaPlotter/obj/**`,
        `${root}OnaPlotter/wwwroot/js/**/*.test.js`],
    extractors: [{ extractor: codeWords, extensions: ['razor', 'cs', 'html', 'js'] }],
    // Drop the custom properties no kept rule reads. app.css reads
    // --bs-font-monospace itself.
    variables: true,
    keyframes: false,
    fontFace: false,
    safelist: {
        standard: [
            'html', 'body', ':root',
            // Focus / validation / toggle states set at runtime.
            'is-invalid', 'show', 'active', 'disabled',
        ],
        variables: ['--bs-font-monospace'],
    },
    // Component names that are also ordinary words in the code the
    // extractor reads; the app has its own components and buttons.
    blocklist: [/^\.?(accordion|btn|carousel|modal|navbar|popover|toast)/],
};
