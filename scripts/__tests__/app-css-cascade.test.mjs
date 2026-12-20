// Cascade guard for app.css. Run via:
//   node --test scripts/__tests__/app-css-cascade.test.mjs
//
// A rule inside a size tier (`@container map (max-width: 719px)`, the
// compact-device @media, ...) adds no specificity, so a base rule later
// in the file that sets the same property at the same or higher
// specificity silently wins on the very screens the override is for.
// That is how the phone route card kept its desktop layout. The fix
// convention: prefix the override with .map-container, or let the base
// rule read a token the tier redefines. scripts/css-cascade.mjs finds
// violations; this test runs it over app.css with a short allowlist of
// later rules that are meant to win.
//
// Limits: the detector pairs selectors by the classes of their last
// compound, so it cannot see two different classes on one element
// (`.route-info-item .hud-value` vs `.route-value`). The computed-style
// assertions in OnaPlotter.UiTests/phone-hud.spec.js cover that kind.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import {
    parseRules, findCascadeLosses, specificity, compareSpecificity, propertiesOverlap,
} from '../css-cascade.mjs';

const APP_CSS = fileURLToPath(new URL('../../OnaPlotter/wwwroot/css/app.css', import.meta.url));

// State tiers that must outrank a size tier: Big HUD / big type keep
// helm-size type and targets on a compact map, the editing overlay moves
// cards, a collapsed waypoint list drops its height cap, an expanded
// card shows its extras, fullscreen uses the whole screen.
const STATE_TIERS = /\.(big-type|page-big-type|editing|collapsed|hud-panel-expanded)\b|:fullscreen/;

// Later rules that win on purpose or never meet the override's element,
// as "override selector => later selector", each with its reason.
const ALLOWED_PAIRS = new Map([
    // Different components that both use Bootstrap's .btn.
    ['.active-route-pin-actions .btn => .history-controls .btn-group-sm > .btn', 'History page buttons, not the route pin'],
    ['.active-route-pin-actions .btn => .segmented .btn', 'segmented controls, not the route pin'],
    ['.active-route-pin-actions .btn => .segmented label.btn', 'segmented controls, not the route pin'],
    // Different svgs.
    ['.alarm-log-icon svg => .polar-plot svg', 'polar plot, not the alarm-log icon'],
    ['.alarm-log-icon svg => .sailsteer-container svg', 'SailSteer, not the alarm-log icon'],
    // The same @container hud block sizes primary values with its own
    // `.hud-card .hud-value.hud-primary` rule, which outranks this pair.
    ['.hud-card .hud-value => .hud-value.hud-primary', 'primary values sized by the tier\'s own .hud-primary rule'],
    // The menu button is hidden on wide screens; the compact-device block
    // shows it again with its own !important rule.
    ['.top-row .topbar-icon-btn => .page .top-row .topbar-menu-btn.topbar-icon-btn', 'menu button re-shown by the compact !important rule'],
    ['.topbar-search .topbar-icon-btn => .page .top-row .topbar-menu-btn.topbar-icon-btn', 'different button (search, not menu)'],
]);

function allow(later, override) {
    if (STATE_TIERS.test(later.selector)) return true;
    if (later.context.some(c => c.includes('prefers-reduced-motion'))) return true;
    return ALLOWED_PAIRS.has(`${override.selector} => ${later.selector}`);
}

const describe = f => `line ${f.override.line} ${f.override.selector} { ${f.property}: ${f.override.value} } `
    + `loses to line ${f.beatenBy.line} ${f.beatenBy.selector} { ${f.beatenBy.value} }`;

test('app.css: no size-tier override loses to a later base rule', () => {
    const rules = parseRules(readFileSync(APP_CSS, 'utf8'));
    assert.ok(rules.length > 1000, `parsed ${rules.length} rules; the parser lost track of the file`);
    const findings = findCascadeLosses(rules, { allow });
    assert.deepEqual(findings.map(describe), [],
        'Prefix the override with .map-container (or use a token the tier redefines), '
        + 'or add the pair to ALLOWED_PAIRS with its reason.');
});

test('app.css: every allowlisted pair still exists', () => {
    // A stale entry would hide a future, real loss under the same names.
    const rules = parseRules(readFileSync(APP_CSS, 'utf8'));
    const selectors = new Set(rules.map(r => r.selector));
    for (const pair of ALLOWED_PAIRS.keys()) {
        const [override, later] = pair.split(' => ');
        assert.ok(selectors.has(override) && selectors.has(later), `stale allowlist entry: ${pair}`);
    }
});

// --- the detector itself ----------------------------------------------

const LOSING = `
@container map (max-width: 719px) {
    .route-info-row { flex-wrap: wrap; }
}
.route-info-row { display: flex; flex-wrap: nowrap; }
`;

test('detector: an unprefixed override beaten by a later base rule is one finding', () => {
    const findings = findCascadeLosses(parseRules(LOSING));
    assert.equal(findings.length, 1);
    assert.deepEqual(findings[0], {
        property: 'flex-wrap',
        override: { line: 3, selector: '.route-info-row', value: 'wrap' },
        beatenBy: { line: 5, selector: '.route-info-row', value: 'nowrap' },
    });
});

test('detector: the .map-container prefix resolves it', () => {
    const fixed = LOSING.replace('    .route-info-row { flex-wrap: wrap; }', '    .map-container .route-info-row { flex-wrap: wrap; }');
    assert.deepEqual(findCascadeLosses(parseRules(fixed)), []);
});

test('detector: a base rule BEFORE the override is no finding', () => {
    const css = `.a { color: red; }\n@media (max-width: 600px) { .a { color: blue; } }`;
    assert.deepEqual(findCascadeLosses(parseRules(css)), []);
});

test('detector: a later !important beats even a more specific override', () => {
    const css = `@media (max-width: 600px) { .x .a { padding: 1px; } }\n.a { padding-left: 2px !important; }`;
    const findings = findCascadeLosses(parseRules(css));
    assert.equal(findings.length, 1);
    assert.equal(findings[0].property, 'padding');
    assert.equal(findings[0].beatenBy.value, '2px !important');
});

test('detector: an !important override loses only to a later !important at >= specificity', () => {
    const css = `@media (max-width: 600px) { .a { color: red !important; } }\n.a { color: blue; }\n.b .a { color: green !important; }`;
    const findings = findCascadeLosses(parseRules(css));
    assert.deepEqual(findings.map(f => f.beatenBy.selector), ['.b .a']);
});

test('detector: same value, other class, other tier, min-width tier and custom properties are no findings', () => {
    const css = `
@container map (max-width: 719px) {
    .a { color: red; --tok: 1px; }
    .b { color: red; }
}
.a { color: red; --tok: 2px; }
.c { color: blue; }
@container map (max-height: 440px) { .b { color: blue; } }
@container map (min-width: 720px) { .b { color: green; } }
`;
    assert.deepEqual(findCascadeLosses(parseRules(css)), []);
});

test('detector: allow() exempts a later rule', () => {
    const css = `@media (max-width: 600px) { .a { color: red; } }\n.big-type .a { color: blue; }`;
    assert.equal(findCascadeLosses(parseRules(css)).length, 1);
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow: later => STATE_TIERS.test(later.selector) }), []);
});

test('parser: comments, strings with braces, selector lists, nested groups, skipped at-rules', () => {
    const css = `
/* .ghost { color: red } */
@font-face { font-family: X; src: url("a{b}.woff"); }
@keyframes spin { from { opacity: 0; } to { opacity: 1; } }
.a::before { content: "}{"; }
@media (pointer: coarse) {
    @container map (max-width: 719px) {
        .b, .c:is(.d, .e) { margin: 0 !important; }
    }
}`;
    const rules = parseRules(css);
    assert.deepEqual(rules.map(r => r.selector), ['.a::before', '.b', '.c:is(.d, .e)']);
    assert.equal(rules[0].decls[0].value, '"}{"');
    assert.deepEqual(rules[1].context, ['@media (pointer: coarse)', '@container map (max-width: 719px)']);
    assert.deepEqual(rules[1].decls, [{ prop: 'margin', value: '0', important: true }]);
    assert.equal(rules[1].line, 8);
});

test('specificity: classes, ids, types, attributes, pseudo-classes and elements', () => {
    assert.deepEqual(specificity('.map-container .route-info-row'), [0, 2, 0]);
    assert.deepEqual(specificity('div.collision-quiet-chip'), [0, 1, 1]);
    assert.deepEqual(specificity('#app > main a[href]:hover::after'), [1, 2, 3]);
    assert.deepEqual(specificity('.a:not(.b, #c)'), [1, 1, 0]);
    assert.deepEqual(specificity('.a:where(.b #c)'), [0, 1, 0]);
    assert.deepEqual(specificity('.m:has(> .x:is(.y, .z.w))'), [0, 4, 0]);
    assert.deepEqual(specificity('*'), [0, 0, 0]);
});

test('compareSpecificity and propertiesOverlap', () => {
    assert.ok(compareSpecificity([0, 2, 0], [0, 1, 5]) > 0);
    assert.ok(compareSpecificity([0, 1, 1], [1, 0, 0]) < 0);
    assert.equal(compareSpecificity([0, 1, 0], [0, 1, 0]), 0);
    assert.ok(propertiesOverlap('padding', 'padding-left'));
    assert.ok(propertiesOverlap('flex-shrink', 'flex'));
    assert.ok(propertiesOverlap('gap', 'gap'));
    assert.ok(!propertiesOverlap('padding', 'margin-left'));
    assert.ok(!propertiesOverlap('font-size', 'line-height'));
});
