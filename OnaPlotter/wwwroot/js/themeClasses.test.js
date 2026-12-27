// Tests for themeClasses.js: app.css keys the chart's background and --sk-bg
// on no class that PALETTE_CLASSES lacks.
// Run with: node --test OnaPlotter/wwwroot/js/themeClasses.test.js

import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { PALETTE_CLASSES } from './themeClasses.js';

const CHART = 'ona-gl-map';

/** The classes in the selectors of `css` that set --sk-bg, or the chart
 *  element's background (the chart's own class aside). */
function backgroundClasses(css) {
    const classes = new Set();
    const rules = css.replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/([^{}]*)\{([^{}]*)\}/g);
    for (const [, prelude, body] of rules) {
        const setsVariable = /(?:^|;)\s*--sk-bg\s*:/.test(body);
        const setsBackground = /(?:^|;)\s*background(?:-color)?\s*:/.test(body);
        const selectors = prelude.slice(prelude.lastIndexOf(';') + 1).split(/,(?![^(]*\))/);
        for (const selector of selectors) {
            const subject = selector.trim().split(/[\s>+~]+/).at(-1);
            const onChart = /\.ona-gl-map(?![\w-])/.test(subject) && !subject.includes('::');
            if (!setsVariable && !(setsBackground && onChart)) continue;
            for (const [, name] of selector.matchAll(/\.([A-Za-z_][\w-]*)/g)) {
                if (name !== CHART) classes.add(name);
            }
        }
    }
    return [...classes];
}

describe('PALETTE_CLASSES', () => {
    it('holds every class app.css keys the chart background or --sk-bg on', () => {
        const css = readFileSync(new URL('../css/app.css', import.meta.url), 'utf8');

        const classes = backgroundClasses(css);

        // Not vacuous: one that only sets --sk-bg's value, one on the chart.
        assert.ok(classes.includes('theme-high-contrast'));
        assert.ok(classes.includes('night-mode-global'));
        assert.deepEqual(classes.filter((name) => !PALETTE_CLASSES.includes(name)), []);
    });
});
