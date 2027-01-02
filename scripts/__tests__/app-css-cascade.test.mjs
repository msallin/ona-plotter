// Cascade guard for app.css and its parts. Run via:
//   node --test scripts/__tests__/app-css-cascade.test.mjs
//
// A rule inside a size tier (`@container map (max-width: 719px)`, the
// compact-device @media, `(pointer: coarse)`, ...) adds no specificity,
// so a base rule that comes later, in the same part or a later one, and
// sets the same property at the same or higher specificity silently wins
// on the very screens the override is for: a phone card in its desktop
// layout. The fix convention: put the override behind its base rule, as
// specific as it is, or let the base rule read a token the tier
// redefines. scripts/css-cascade.mjs finds violations; this test runs
// it over all parts with a short allowlist of later rules that are meant
// to win.
//
// Limits: the detector pairs selectors by the classes of their last
// compound, so it cannot see two different classes on one element
// (`.route-info-item .hud-value` vs `.route-value`); the computed-style
// assertions in OnaPlotter.UiTests/phone-hud.spec.js cover that kind.
// It only weighs later rules outside every size tier, so a later tablet
// rule (`@media (max-width: 1023px)`, which also matches a phone) that
// beats a compact override goes unreported. And a state tier is exempt
// only as an ANCESTOR state (`.map-container.big-type .x`); a state class
// on the element itself (`.route-edit-list.collapsed`) is exempt only for
// the properties named in ALLOWED_PAIRS, or where a size-tier rule
// re-asserts the property for exactly that state, in a context that
// applies wherever the override does, and outranks it.

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { appCssParts } from '../app-css.mjs';
import {
    parseRules, findCascadeLosses, specificity, compareSpecificity, propertiesOverlap, lastCompound,
} from '../css-cascade.mjs';

// The rules of all parts as one sheet; `line` names the part: "parts/hud.css:42".
const appCssRules = () => appCssParts()
    .flatMap(({ name, text }) => parseRules(text).map(r => ({ ...r, line: `${name}:${r.line}` })))
    .map((r, order) => ({ ...r, order }));

// State tiers that must outrank a size tier when they sit on an ancestor
// of the element: Big HUD / big type keep helm-size type and targets on a
// compact map, the editing overlay moves cards, an expanded card shows
// its extras, fullscreen uses the whole screen.
const STATE_TIERS = /\.(big-type|page-big-type|editing|collapsed|hud-panel-expanded)\b|:fullscreen/;

/** True when a state class sits on an ancestor compound of `selector`. */
function hasAncestorState(selector) {
    const last = lastCompound(selector);
    const ancestors = selector.slice(0, selector.lastIndexOf(last));
    return STATE_TIERS.test(ancestors);
}

// Later rules that win on purpose or never meet the override's element,
// as "override selector => later selector", for these properties only.
const ALLOWED_PAIRS = new Map([
    // The confirmation's answers are in no panel of the chart.
    ['.confirm-actions .map-btn => .route-points-foot .map-btn', ['min-height']],
    ['.confirm-actions .map-btn => .route-edit-bar > .map-btn', ['flex']],
]);

// Later rules for one component that keep their own size on purpose, or
// share only a common class with the override's element. An override that
// names the component itself must still win.
const COMPONENT_RULES = new Map([
    ['.polar-plot svg', 'a drawing, not an icon'],
    ['.sailsteer-container svg', 'a drawing, not an icon'],
]);

function allow(later, override, property) {
    if (hasAncestorState(later.selector)) return true;
    if (COMPONENT_RULES.has(later.selector) && !override.selector.includes(later.selector.match(/^\.[-\w]+/)[0])) return true;
    if (later.context.some(c => c.includes('prefers-reduced-motion'))) return true;
    return ALLOWED_PAIRS.get(`${override.selector} => ${later.selector}`)?.includes(property) ?? false;
}

const describe = f => `${f.override.line} ${f.override.selector} { ${f.property}: ${f.override.value} } `
    + `loses to ${f.beatenBy.line} ${f.beatenBy.selector} { ${f.beatenBy.value} }`;

test('app.css: imports every part once, before any rule', () => {
    const imported = appCssParts().map(p => p.name).slice(0, -1);
    const files = readdirSync(new URL('../../OnaPlotter/wwwroot/css/parts/', import.meta.url)).map(f => `parts/${f}`);
    assert.deepEqual([...imported].sort(), files.sort());
    // A browser ignores an @import that follows a rule.
    assert.doesNotMatch(appCssParts().at(-1).text, /\}[\s\S]*@import/);
});

test('app.css: no size-tier override loses to a later base rule', () => {
    const rules = appCssRules();
    assert.ok(rules.length > 1000, `parsed ${rules.length} rules; the parser lost track of the file`);
    const findings = findCascadeLosses(rules, { allow });
    assert.deepEqual(findings.map(describe), [],
        'Move the override behind its base rule (or use a token the tier redefines), '
        + 'or add the pair to ALLOWED_PAIRS with its reason.');
});

test('app.css: every allowlisted pair is still a loss', () => {
    // A stale entry would hide a future, real loss under the same names.
    const losses = findCascadeLosses(appCssRules());
    const pairs = new Set(losses.map(f => `${f.override.selector} => ${f.beatenBy.selector}`));
    const winners = new Set(losses.map(f => f.beatenBy.selector));
    assert.deepEqual([...ALLOWED_PAIRS.keys()].filter(pair => !pairs.has(pair)), []);
    assert.deepEqual([...COMPONENT_RULES.keys()].filter(later => !winners.has(later)), []);
});

test('app.css: a focused name input shows its accent border in every theme', () => {
    // The input has no outline, so the border is the only sign of focus.
    const rules = appCssRules();
    const focus = rules.find(r => r.selector === '.route-name-input:focus');
    assert.ok(focus.decls.some(d => d.prop === 'border-color' && d.value === 'var(--sk-accent)'));
    const beatsFocus = rules.filter(r => lastCompound(r.selector) === '.route-name-input'
        && r.decls.some(d => propertiesOverlap(d.prop, 'border-color'))
        && (compareSpecificity(specificity(r.selector), specificity(focus.selector)) || r.order - focus.order) > 0);
    assert.deepEqual(beatsFocus.map(r => r.selector), []);
});

test('app.css: Delete keeps its danger colours while it is hovered', () => {
    // The kind sets the tokens the hover rule reads; a rule that painted it
    // directly would win or lose against that rule by chance.
    const danger = appCssRules().filter(r => lastCompound(r.selector).includes('.map-btn-danger'));
    assert.ok(danger.length > 0);
    const painting = danger.filter(r => r.decls.some(d => /^(color|background|border)/.test(d.prop)));
    assert.deepEqual(painting.map(r => `${r.line} ${r.selector}`), []);
    const kind = danger.find(r => r.selector === '.map-btn-danger');
    for (const token of ['--btn-hover-bg', '--btn-hover-border', '--btn-hover-ink'])
        assert.ok(kind.decls.some(d => d.prop === token), token);
});

// The stylesheets of components, which Blazor bundles beside app.css.
function scopedRules() {
    const components = new URL('../../OnaPlotter/Components/', import.meta.url);
    return readdirSync(components, { recursive: true }).filter(f => f.endsWith('.razor.css'))
        .flatMap(f => parseRules(readFileSync(new URL(f, components), 'utf8')).map(r => ({ ...r, line: `${f}:${r.line}` })));
}

test('app.css: a hover look is only for a device that can hover', () => {
    // A touch screen keeps :hover on what was tapped last.
    const unguarded = [...appCssRules(), ...scopedRules()].filter(r => r.selector.includes(':hover')
        // An armed button keeps its armed colours: its state, not a hover look.
        && !r.selector.includes('-confirming')
        && !r.context.includes('@media (hover: hover)'));
    assert.deepEqual(unguarded.map(r => `${r.line} ${r.selector}`), []);
});

test('app.css: a touch size follows any pointer, not the primary one', () => {
    // A helm touchscreen with a mouse reports a fine primary pointer. The
    // coachmark explains the long press to someone without a mouse.
    const rules = appCssRules();
    const primaryOnly = rules.filter(r => r.context.includes('@media (pointer: coarse)')).map(r => r.selector);
    assert.deepEqual(primaryOnly, ['.touch-coachmark']);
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

test('detector: a more specific override wins', () => {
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
    const findings = findCascadeLosses(parseRules(css.replace('}\n.b', '}\n.a:where(.c) { color: brown }\n.b')));
    assert.deepEqual(findings.map(f => [f.override.value, f.beatenBy.selector]), [['red !important', '.b .a']]);
    const weaker = css.replace('.a { color: red', '#p .a { color: red');
    assert.deepEqual(findCascadeLosses(parseRules(weaker)), []);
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

test('detector: a touch override beaten by a later base rule is one finding', () => {
    for (const query of ['(pointer: coarse)', '(any-pointer:coarse)']) {
        const css = `@media ${query} { .a { padding: 12px; } }\n.a { padding: 5px; }`;
        assert.deepEqual(findCascadeLosses(parseRules(css)).map(f => f.property), ['padding'], query);
    }
});

test('allow: a component rule beats a generic override, not one for the component itself', () => {
    const css = `
@media (pointer: coarse) {
    .ctrl-btn svg { padding: 10px; }
    .polar-plot svg { padding: 12px; }
}
.polar-plot svg { padding: 6px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }).map(f => f.override.value), ['12px']);
});

test('detector: a later rule under a condition that is no size still wins', () => {
    for (const group of ['@media (prefers-contrast: more)', '@supports (min-width: 0)']) {
        const css = `@media (max-width: 600px) { .a { color: red; } }\n${group} { .a { color: blue; } }`;
        assert.deepEqual(findCascadeLosses(parseRules(css)).map(f => f.beatenBy.value), ['blue'], group);
    }
});

test('detector: allow() exempts a later rule', () => {
    const css = `@media (max-width: 600px) { .a { color: red; } }\n.big-type .a { color: blue; }`;
    assert.equal(findCascadeLosses(parseRules(css)).length, 1);
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }), []);
});

test('allow: a state class on the element itself is no blanket exemption', () => {
    // A compact right edge beaten by the collapsed list's is a real loss.
    const css = `
@container map (max-width: 719px) {
    .route-edit-list { right: 12px; }
}
.route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }).map(f => f.property), ['right']);
});

test('allow: a listed pair is exempt for its properties only', () => {
    const css = `
@container map (max-width: 719px) {
    .confirm-actions .map-btn { padding: 0 9px; min-height: 44px; }
}
.route-points-foot .map-btn { padding: 4px 10px; min-height: 40px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }).map(f => f.property), ['padding']);
});

test('detector: a size-tier rule for the same state rescues the override', () => {
    // The compact block re-asserts the right edge for the collapsed list
    // itself, at a higher specificity: no loss. Without it, the loss
    // above is reported.
    const css = `
@container map (max-width: 719px) {
    .map-container .route-edit-list { right: 12px; }
    .map-container .route-edit-list.collapsed { right: 12px; }
}
.route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }), []);
    const weaker = css.replace('.map-container .route-edit-list.collapsed { right: 12px; }', '.route-edit-list { right: 12px; }');
    assert.deepEqual(findCascadeLosses(parseRules(weaker), { allow }).map(f => f.property), ['right', 'right']);
});

test('detector: a rescuer in a tier that does not apply with the override rescues nothing', () => {
    // A tablet-only rule cannot keep a phone override's right edge.
    const css = `
@container map (max-width: 719px) {
    .map-container .route-edit-list { right: 12px; }
}
@container map (min-width: 720px) and (max-width: 1023px) {
    .map-container .route-edit-list.collapsed { right: 12px; }
}
.route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }).map(f => f.property), ['right']);
    // An enclosing condition the override shares still counts.
    const nested = `
@media (pointer: coarse) {
    @container map (max-width: 719px) {
        .map-container .route-edit-list { right: 12px; }
    }
}
@container map (max-width: 719px) {
    .map-container .route-edit-list.collapsed { right: 12px; }
}
.route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(nested), { allow }), []);
});

test('detector: a rescuer for a narrower state (extra class) rescues nothing', () => {
    const css = `
@container map (max-width: 719px) {
    .map-container .route-edit-list { right: 12px; }
    .map-container .route-edit-list.collapsed.other { right: 12px; }
}
.route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }).map(f => f.property), ['right']);
});

test('detector: a rescuer restricted by an ancestor the override lacks rescues nothing', () => {
    // The rescuer only matches inside Big HUD; outside it the later
    // collapsed rule still beats the compact right edge.
    const css = `
@media (max-width: 600px) {
    .map-container .route-edit-list { right: 12px; }
    .map-container.big-type .route-edit-list.collapsed { right: 12px; }
}
.route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css), { allow }).map(f => f.property), ['right']);
    // An ancestor the override (or the later rule) also requires counts.
    const covered = css.replace('.map-container.big-type .route-edit-list.collapsed', '.map-container .route-edit-list.collapsed');
    assert.deepEqual(findCascadeLosses(parseRules(covered), { allow }), []);
    // A child combinator the override doesn't have can't be established.
    const child = css.replace('.map-container.big-type .route-edit-list.collapsed', '.map-container > .route-edit-list.collapsed');
    assert.deepEqual(findCascadeLosses(parseRules(child), { allow }).map(f => f.property), ['right']);
});

// A compact right edge, the later rule that beats it, and the size-tier
// rule that may put it back.
const lossesWith = ({ override = '.m .x', rescuer, later = '#z .x.open', context = '@media (max-width: 600px)' }) =>
    findCascadeLosses(parseRules(`
${context} { ${rescuer} { right: 1px !important; } }
@media (max-width: 600px) { ${override} { right: 1px; } }
${later} { right: 2px; }`)).length;

test('detector: a rescuer asks for nothing that the override and the later rule do not', () => {
    for (const extra of ['.big', '#helm', '[open]', ':hover', ':not(.p)', ':not(.p:is(.q, .r))', ' *', ' main']) {
        assert.equal(lossesWith({ rescuer: `.m${extra} .x.open` }), 1, extra);
        assert.equal(lossesWith({ rescuer: `.m${extra} .x.open`, override: `.m${extra} .x` }), 0, extra);
    }
    // Names that only begin alike are different names.
    for (const kind of ['.', '#', ':', '']) {
        assert.equal(lossesWith({ rescuer: `${kind}ab .x.open`, override: `${kind}ac .x` }), 1, `${kind}ab`);
    }
    assert.equal(lossesWith({ rescuer: '.m1 .x.open', override: '.m2 .x' }), 1);
    assert.equal(lossesWith({ rescuer: '[a] .x.open', override: '[b] .x' }), 1);
    for (const [asked, held] of [
        ['#ab', '.ab'], ['.aba', '.aab'], ['[main]', 'main'], [':not(.p)', '.p:not(.q)'],
        [':not(:is(.p))', ':not(:is(.q)):is(.p)'],
    ]) assert.equal(lossesWith({ rescuer: `${asked} .x.open`, override: `${held} .x` }), 1, asked);
    // It may ask for less.
    assert.equal(lossesWith({ rescuer: '.x.open' }), 0);
    assert.equal(lossesWith({ rescuer: '.m .x', override: '.m.n .x' }), 0);
});

test('detector: a rescuer with a child combinator needs the same ancestors as one of the two rules', () => {
    assert.equal(lossesWith({ rescuer: '.m > .x.open', override: '.m > .x' }), 0);
    assert.equal(lossesWith({ rescuer: '.m > .x.open', later: '.m > .x.open' }), 0);
    assert.equal(lossesWith({ rescuer: '.m > .x.open' }), 1);
    // A combinator within :not() is no ancestor.
    const state = '.x.open:not(.p > .q)';
    assert.equal(lossesWith({ rescuer: `.m ${state}`, later: state }), 0);
});

test('detector: a rescuer needs all its conditions to hold where the override does', () => {
    const coarse = '@media (max-width: 600px) { @media (pointer: coarse)';
    assert.equal(findCascadeLosses(parseRules(`
${coarse} { .m .x.open { right: 1px !important; } } }
@media (max-width: 600px) { .m .x { right: 1px; } }
.x.open { right: 2px; }`)).length, 1);
    // A condition that both share need not be a size.
    assert.deepEqual(findCascadeLosses(parseRules(`
@supports (display: grid) { @media (max-width: 600px) {
    .m .x.open { right: 1px; }
    .m .x { right: 1px; }
} }
.x.open { right: 2px; }`)), []);
});

test('detector: only a rule for a size rescues, and only one that wins', () => {
    const css = `
@media (max-width: 600px) { .x { right: 1px; } }
.x { right: 2px; }
.x { right: 1px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css)).map(f => f.beatenBy.value), ['2px']);
    const behind = `
@media (max-width: 600px) { .x { right: 1px; } }
.m .x { right: 2px; }
@media (max-width: 600px) { .x { right: 3px; } }`;
    assert.deepEqual(findCascadeLosses(parseRules(behind)).map(f => f.override.value), ['1px']);
    // As specific as the later rule, source order decides.
    assert.deepEqual(findCascadeLosses(parseRules(behind.replace('.m .x', '.x'))), []);
});

test('detector: the winning declaration of the later rule is compared, by importance then order', () => {
    // The later rule's second color wins: a loss against the red override.
    const repeated = `@media (max-width: 600px) { .a { color: red; } }\n.a { color: red; color: blue; }`;
    assert.deepEqual(findCascadeLosses(parseRules(repeated)).map(f => f.beatenBy.value), ['blue']);
    // An earlier !important beats a later normal declaration in the same rule.
    const important = `@media (max-width: 600px) { .a { color: red; } }\n.a { color: blue !important; color: red; }`;
    assert.deepEqual(findCascadeLosses(parseRules(important)).map(f => f.beatenBy.value), ['blue !important']);
    // The winner equal to the override is no loss.
    const same = `@media (max-width: 600px) { .a { color: red; } }\n.a { color: blue; color: red; }`;
    assert.deepEqual(findCascadeLosses(parseRules(same)), []);
});

test('lastCompound strips functional pseudo-classes and ancestors', () => {
    assert.equal(lastCompound('.map-container.big-type > .hud-stack .hud-value:not(.x)'), '.hud-value');
    assert.equal(lastCompound('.route-edit-list.collapsed'), '.route-edit-list.collapsed');
    assert.equal(lastCompound(':is(.a, .b) .c'), '.c');
    // What is left of it names no class, not that of the ancestor.
    assert.equal(lastCompound('.a :is(.b, .c)'), '');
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
    // :where() contributes nothing, nested functions inside it included.
    assert.deepEqual(specificity('.a:where(:not(.b))'), [0, 1, 0]);
    assert.deepEqual(specificity('.a:where(:is(#x, .y))'), [0, 1, 0]);
    // A function's argument counts within its own function.
    assert.deepEqual(specificity('.a:not(:where(#x))'), [0, 1, 0]);
    assert.deepEqual(specificity(':is(.a:not(#b), .c)'), [1, 1, 0]);
    assert.deepEqual(specificity('.m:has(> .x:is(.y, .z.w))'), [0, 4, 0]);
    assert.deepEqual(specificity('*'), [0, 0, 0]);
    assert.deepEqual(specificity('.a:not(.b) .c'), [0, 3, 0]);
    assert.deepEqual(specificity(':is(.a:not(#b), .c) p'), [1, 1, 1]);
    assert.deepEqual(specificity(':is(ul, li) p'), [0, 0, 2]);
    assert.deepEqual(specificity(':is()'), [0, 0, 0]);
    assert.deepEqual(specificity('li:nth-child(2n+1)::part(knob)'), [0, 1, 2]);
    assert.deepEqual(specificity('main > h2 + x-card'), [0, 0, 3]);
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

test('propertiesOverlap: a shorthand with each property it sets', () => {
    const sets = `
        padding: padding-top padding-right padding-bottom padding-left padding-inline padding-block
        margin: margin-top margin-right margin-bottom margin-left margin-inline margin-block
        inset: top right bottom left
        flex: flex-grow flex-shrink flex-basis
        flex-flow: flex-direction flex-wrap
        gap: row-gap column-gap
        overflow: overflow-x overflow-y
        font: font-size font-weight font-family font-style line-height
        background: background-color background-image
        border: border-width border-style border-color`;
    for (const [, shorthand, longhands] of sets.matchAll(/([\w-]+):(.*)/g)) {
        for (const longhand of longhands.trim().split(' ')) assert.ok(propertiesOverlap(shorthand, longhand), longhand);
    }
});

test('detector: a rescuer in a state of its own (a pseudo-class more) rescues nothing', () => {
    const css = `
@container map (max-width: 719px) {
    .map-container .route-edit-list { right: 12px; }
    .map-container .route-edit-list.collapsed:hover { right: 12px; }
}
.route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css)).map(f => f.property), ['right']);
});

test('detector: an !important rescuer outranks a more specific later rule', () => {
    const css = `
@container map (max-width: 719px) {
    .map-container .route-edit-list { right: 12px; }
    .map-container .route-edit-list.collapsed { right: 12px !important; }
}
#app .route-edit-list.collapsed { right: 10px; }`;
    assert.deepEqual(findCascadeLosses(parseRules(css)), []);
    assert.deepEqual(findCascadeLosses(parseRules(css.replace(' !important', ''))).map(f => f.beatenBy.value), ['10px', '10px']);
});

test('parser: a comment inside a value or a skipped at-rule, and a stray semicolon', () => {
    const rules = parseRules('@keyframes spin { /* } */ from { opacity: 0; } }\n.a { margin: 1px /* ; } */ 2px;; color: red }');
    assert.deepEqual(rules.map(r => [r.selector, r.line]), [['.a', 2]]);
    assert.deepEqual(rules[0].decls.map(d => d.value), ['1px  2px', 'red']);
});

test('parser: the line of a rule behind text over several lines', () => {
    const before = [
        '/* one\ntwo */',
        '@keyframes a {\n/*}*/ from { opacity: 0 }\n}',
        '/* one *//* two\n*/',
        '.b,\n.c { margin:\n0 }',
        '/*}*/ /* two\nlines */',
    ];
    for (const text of before) {
        const rule = parseRules(`${text}\n.a { color: red }`).at(-1);
        assert.deepEqual([rule.selector, rule.line], ['.a', text.split('\n').length + 1], text);
    }
});

test('parser: braces and semicolons in strings and url() end nothing', () => {
    const rules = parseRules(`
@font-face { src: url("a}b"); }
@font-face { src: url('a}b'); }
.a { content: "\\"}"; }
.b { content: '}'; }
.c { mask: url(data:image/png;base64,AA); color: red }`);
    assert.deepEqual(rules.map(r => [r.selector, ...r.decls.map(d => d.value)]), [
        ['.a', '"\\"}"'], ['.b', "'}'"], ['.c', 'url(data:image/png;base64,AA)', 'red'],
    ]);
});

test('parser: statements without a block, and spaces where CSS allows them', () => {
    const rules = parseRules(`
@layer base, parts;
@media  (max-width: 600px)
    and (pointer:  coarse) {
    .a  >
    .b { COLOR : red; content: "!important"; margin: 0 ! IMPORTANT ; *zoom: 1 }
}`);
    assert.deepEqual(rules.map(r => [r.selector, r.context]), [['.a > .b', ['@media (max-width: 600px) and (pointer: coarse)']]]);
    assert.deepEqual(rules[0].decls, [
        { prop: 'color', value: 'red', important: false },
        { prop: 'content', value: '"!important"', important: false },
        { prop: 'margin', value: '0', important: true },
    ]);
});

test('parser: a truncated sheet keeps the rules it has', () => {
    assert.deepEqual(parseRules('.a { color: red }\n.b { color: blue').map(r => [r.selector, r.decls[0].value]),
        [['.a', 'red'], ['.b', 'blue']]);
    for (const rest of ['/* .b { color: blue }', '@keyframes b { from {', '@font-face { src: "b']) {
        assert.deepEqual(parseRules(`.a { color: red }\n${rest}`).map(r => r.selector), ['.a'], rest);
    }
});

test('parser: a string continued on the next line counts its line', () => {
    const rules = parseRules('.a { content: "x\\\ny"; }\n.b { color: red }');
    assert.deepEqual(rules.map(r => r.line), [1, 3]);
});

test('a space or ~ inside an attribute selector does not end the compound', () => {
    assert.equal(lastCompound('.x .a[data-side="port side"]'), '.a[data-side="port side"]');
    assert.equal(lastCompound('.x > .a[class~="b"]'), '.a[class~="b"]');
});
