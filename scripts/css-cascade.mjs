// Finds size-tier overrides in a stylesheet that a later rule silently
// beats. A rule inside `@container map (max-width: 719px)` (or any other
// max-width / max-height or coarse-pointer query) adds no specificity,
// so a base rule that comes later in the file and sets the same property
// at the same or a higher specificity, or with !important, wins on the
// very screens the override is for. app.css's convention is to put such
// overrides behind the base rule, to prefix them with .map-container, or
// to let the base rule read a token the tier redefines;
// scripts/__tests__/app-css-cascade.test.mjs runs this over app.css.
//
// A heuristic, not a cascade engine: two selectors "plausibly match the
// same element" when the last compounds share a class (or, without
// classes, are the same compound). It cannot see a conflict between
// different classes on one element (`.route-info-item .hud-value` vs
// `.route-value` on the same div); the Playwright computed-style checks
// in OnaPlotter.UiTests/phone-hud.spec.js cover those. Later rules inside
// another size tier are not candidates either: a tablet
// `@media (max-width: 1023px)` rule that also matches a phone and beats a
// compact override goes unreported (none exists today). A
// rescuing rule's ancestor coverage is compared as a set of classes, so
// a rescuer with the override's ancestors in another order (`.q .p .x`
// for `.p .q .x`) is accepted although it matches other elements (none
// exists today).
//
// Example finding:
//   @container map (max-width: 719px) { .route-info-row { flex-wrap: wrap } }   (line 10, 0,1,0)
//   .route-info-row { flex-wrap: nowrap }                                       (line 90, 0,1,0)
//   -> { property: 'flex-wrap', override: line 10, beatenBy: line 90 }

/**
 * Parses CSS into flat style rules, one per comma-separated selector.
 * Conditional group rules (@media / @container / @supports / @layer)
 * nest into `context`; other at-rules (@font-face, @keyframes,
 * @property) are skipped. Comments and quoted strings are honoured.
 * @param {string} src
 * @returns {{ line: number, order: number, selector: string, context: string[],
 *            decls: { prop: string, value: string, important: boolean }[] }[]}
 */
export function parseRules(src) {
    const rules = [];
    const context = [];
    let i = 0;
    let line = 1;
    const n = src.length;

    const skipComment = () => {
        const end = src.indexOf('*/', i + 2);
        const stop = end < 0 ? n : end + 2;
        for (let k = i; k < stop; k++) if (src[k] === '\n') line++;
        i = stop;
    };
    const skipString = quote => {
        i++;
        while (i < n && src[i] !== quote) {
            if (src[i] === '\\') i++;
            else if (src[i] === '\n') line++;
            i++;
        }
        i++;
    };
    const skipWhitespace = () => {
        while (i < n) {
            if (src.startsWith('/*', i)) skipComment();
            else if (/\s/.test(src[i])) { if (src[i] === '\n') line++; i++; }
            else break;
        }
    };
    // Reads up to (not including) the first of `stops` outside parens,
    // comments and strings.
    const readUntil = stops => {
        let out = '';
        let depth = 0;
        while (i < n) {
            if (src.startsWith('/*', i)) { skipComment(); continue; }
            const c = src[i];
            if (c === '"' || c === "'") { const from = i; skipString(c); out += src.slice(from, i); continue; }
            if (c === '(') depth++;
            else if (c === ')') depth--;
            else if (depth === 0 && stops.includes(c)) return out;
            if (c === '\n') line++;
            out += c;
            i++;
        }
        return out;
    };
    const skipBlock = () => {
        let depth = 1;
        while (i < n && depth > 0) {
            if (src.startsWith('/*', i)) { skipComment(); continue; }
            const c = src[i];
            if (c === '"' || c === "'") { skipString(c); continue; }
            if (c === '{') depth++;
            else if (c === '}') depth--;
            else if (c === '\n') line++;
            i++;
        }
    };
    const parseBlock = () => {
        while (i < n) {
            skipWhitespace();
            if (i >= n) return;
            if (src[i] === '}') { i++; return; }
            const startLine = line;
            const prelude = readUntil('{;').trim();
            if (src[i] === ';') { i++; continue; }
            i++;
            if (prelude.startsWith('@')) {
                if (/^@(media|container|supports|layer)\b/.test(prelude)) {
                    context.push(prelude.replace(/\s+/g, ' '));
                    parseBlock();
                    context.pop();
                } else {
                    skipBlock();
                }
                continue;
            }
            const decls = [];
            while (i < n) {
                skipWhitespace();
                if (src[i] === '}') { i++; break; }
                const text = readUntil(';}').trim();
                if (src[i] === ';') i++;
                const m = text.match(/^([-\w]+)\s*:\s*([\s\S]*)$/);
                if (!m) continue;
                const important = /!\s*important\s*$/i.test(m[2]);
                decls.push({
                    prop: m[1].toLowerCase(),
                    value: m[2].replace(/!\s*important\s*$/i, '').trim(),
                    important,
                });
            }
            for (const selector of splitSelectors(prelude)) {
                rules.push({ line: startLine, order: rules.length, selector, context: [...context], decls });
            }
        }
    };
    parseBlock();
    return rules;
}

/** Splits a selector list on top-level commas (not inside :is(...)). */
function splitSelectors(prelude) {
    const out = [];
    let depth = 0;
    let start = 0;
    for (let k = 0; k < prelude.length; k++) {
        const c = prelude[k];
        if (c === '(') depth++;
        else if (c === ')') depth--;
        else if (c === ',' && depth === 0) { out.push(prelude.slice(start, k)); start = k + 1; }
    }
    out.push(prelude.slice(start));
    return out.map(s => s.trim().replace(/\s+/g, ' ')).filter(Boolean);
}

/**
 * Selector specificity [ids, classes/attributes/pseudo-classes, types].
 * :is / :not / :has count their most specific argument, :where nothing;
 * each function's argument is scored within that function, so whatever
 * sits inside a :where() counts nothing either.
 * <code>
 * ".map-container .route-info-row" -> [0, 2, 0]
 * "div.collision-quiet-chip"       -> [0, 1, 1]
 * ".a:not(.b, #c)"                 -> [1, 1, 0]
 * ".a:where(:not(.b))"             -> [0, 1, 0]
 * </code>
 * @param {string} selector
 * @returns {[number, number, number]}
 */
export function specificity(selector) {
    let a = 0, b = 0, c = 0;
    // Outermost functional pseudo-classes, each with its balanced
    // argument: scored recursively, then cut out of what is counted below.
    let s = '';
    const fn = /:(is|not|has|matches|where)\(/g;
    let at = 0;
    for (let m; (m = fn.exec(selector)) !== null;) {
        if (m.index < at) continue;
        const open = m.index + m[0].length;
        let close = open;
        for (let depth = 1; close < selector.length; close++) {
            if (selector[close] === '(') depth++;
            else if (selector[close] === ')' && --depth === 0) break;
        }
        s += selector.slice(at, m.index) + ' ';
        if (m[1] !== 'where') {
            const best = splitSelectors(selector.slice(open, close)).map(specificity).sort(compareSpecificity).pop() ?? [0, 0, 0];
            a += best[0]; b += best[1]; c += best[2];
        }
        at = close + 1;
        fn.lastIndex = at;
    }
    s += selector.slice(at);
    s = s.replace(/\[[^\]]*\]/g, () => { b++; return ' '; });
    s = s.replace(/#[-\w]+/g, () => { a++; return ' '; });
    s = s.replace(/\.[-\w]+/g, () => { b++; return ' '; });
    s = s.replace(/::[-\w]+(\([^)]*\))?/g, () => { c++; return ' '; });
    s = s.replace(/:[-\w]+(\([^)]*\))?/g, () => { b++; return ' '; });
    for (const token of s.split(/[\s>+~*]+/)) if (/^[a-zA-Z][-\w]*$/.test(token)) c++;
    return [a, b, c];
}

/** Orders specificities; negative when p is less specific than q. */
export function compareSpecificity(p, q) {
    return (p[0] - q[0]) || (p[1] - q[1]) || (p[2] - q[2]);
}

// Shorthand -> the longhands it sets (the ones app.css uses).
const SHORTHANDS = {
    padding: ['padding-top', 'padding-right', 'padding-bottom', 'padding-left', 'padding-inline', 'padding-block'],
    margin: ['margin-top', 'margin-right', 'margin-bottom', 'margin-left', 'margin-inline', 'margin-block'],
    inset: ['top', 'right', 'bottom', 'left'],
    flex: ['flex-grow', 'flex-shrink', 'flex-basis'],
    'flex-flow': ['flex-direction', 'flex-wrap'],
    gap: ['row-gap', 'column-gap'],
    overflow: ['overflow-x', 'overflow-y'],
    font: ['font-size', 'font-weight', 'font-family', 'font-style', 'line-height'],
    background: ['background-color', 'background-image'],
    border: ['border-width', 'border-style', 'border-color'],
};

/**
 * The declaration that sets `prop` in a rule's declaration list: the
 * last !important one that overlaps it, else the last one (shorthands
 * included). Null when the rule doesn't set it.
 * <code>
 * color: red; color: blue                 -> blue
 * color: blue !important; color: red      -> blue !important
 * padding: 4px; padding-left: 2px  (padding-left) -> padding-left: 2px
 * </code>
 */
export function winningDeclaration(decls, prop) {
    let win = null;
    for (const d of decls) {
        if (!propertiesOverlap(d.prop, prop)) continue;
        if (win === null || d.important || !win.important) win = d;
    }
    return win;
}

/** True when setting `p` and `q` can override one another. */
export function propertiesOverlap(p, q) {
    return p === q || (SHORTHANDS[p]?.includes(q) ?? false) || (SHORTHANDS[q]?.includes(p) ?? false);
}

/** A size tier: a max-width / max-height query, or one for touch screens. */
const isSizeOverrideContext = ctx => /^@(media|container)\b/.test(ctx) && /max-(width|height)|pointer:\s*coarse/.test(ctx);
/** A tier that never applies together with a max-* one in practice. */
const isMinSizeContext = ctx => /^@(media|container)\b/.test(ctx) && /min-(width|height)/.test(ctx);

const classesOf = compound => [...compound.matchAll(/\.([-\w]+)/g)].map(m => m[1]);

/**
 * Splits a selector into its ancestor part and its last compound at the
 * last top-level combinator (outside parentheses and brackets).
 * <code>
 * ".map-container.big-type > .x.collapsed" -> [".map-container.big-type >", ".x.collapsed"]
 * ".x:not(.a .b)"                          -> ["", ".x:not(.a .b)"]
 * </code>
 */
function splitLastCompound(selector) {
    const sel = selector.trim();
    let depth = 0;
    for (let i = sel.length - 1; i >= 0; i--) {
        const ch = sel[i];
        if (ch === ')' || ch === ']') depth++;
        else if (ch === '(' || ch === '[') depth--;
        else if (depth === 0 && /[\s>+~]/.test(ch)) {
            return [sel.slice(0, i + 1).trim(), sel.slice(i + 1)];
        }
    }
    return ['', sel];
}

/** The simple selectors of a selector part, combinators dropped:
 * ".a.b > div[x]:not(.c)" -> [".a", ".b", "div", "[x]", ":not(.c)"]. */
function simpleSelectors(part) {
    return [...part.matchAll(/::?[-\w]+(\((?:[^()]|\([^()]*\))*\))?|\.[-\w]+|#[-\w]+|\[[^\]]*\]|\*|[a-zA-Z][-\w]*/g)].map(m => m[0]);
}
/**
 * The compound a declaration lands on: functional pseudo-classes (and
 * what they wrap) stripped, the last part after a combinator.
 * <code>
 * ".map-container.big-type > .hud-stack .hud-value:not(.x)" -> ".hud-value"
 * </code>
 * @param {string} selector
 */
export function lastCompound(selector) {
    let s = selector;
    for (;;) {
        const next = s.replace(/:(is|not|has|where|matches)\([^()]*\)/g, '');
        if (next === s) break;
        s = next;
    }
    return s.trim().split(/\s*[>+~]\s*|\s+/).pop() ?? '';
}

/**
 * Size-tier declarations beaten by a later rule outside any size tier,
 * unless another size-tier rule that applies wherever the override does
 * re-asserts the property for exactly that later rule's state and
 * outranks it.
 * @param {ReturnType<typeof parseRules>} rules
 * @param {{ allow?: (later: ReturnType<typeof parseRules>[number],
 *                     override: ReturnType<typeof parseRules>[number],
 *                     property: string) => boolean }} [options]
 *   `allow` exempts a later rule that is meant to win over that override
 *   for that property (a state tier such as Big HUD) or cannot match the
 *   same element.
 * @returns {{ property: string, override: { line: number, selector: string, value: string },
 *            beatenBy: { line: number, selector: string, value: string } }[]}
 */
export function findCascadeLosses(rules, { allow = () => false } = {}) {
    // Specificity and last compound once per rule; later rules indexed by
    // last-compound class (or, without classes, by the compound itself),
    // so each override only meets plausible candidates.
    const info = new Map(rules.map(r => {
        const last = lastCompound(r.selector);
        return [r, { spec: specificity(r.selector), last, classes: classesOf(last) }];
    }));
    const byKey = new Map();
    const index = (key, r) => {
        const list = byKey.get(key);
        if (list) list.push(r); else byKey.set(key, [r]);
    };
    for (const r of rules) {
        if (r.context.some(isSizeOverrideContext) || r.context.some(isMinSizeContext)) continue;
        const { classes, last } = info.get(r);
        if (classes.length === 0) index(`=${last}`, r);
        for (const c of classes) index(`.${c}`, r);
    }
    // Size-tier rules indexed by declared property, for the rescue check.
    const tierByProp = new Map();
    for (const t of rules) {
        if (!t.context.some(isSizeOverrideContext)) continue;
        for (const td of t.decls) {
            const list = tierByProp.get(td.prop);
            if (list) list.push({ rule: t, decl: td }); else tierByProp.set(td.prop, [{ rule: t, decl: td }]);
        }
    }
    // A later rule's win over override `o` is undone when another
    // size-tier rule re-asserts the property for exactly that state and
    // outranks the later rule (!important first, then specificity, then
    // source order). "Exactly that state": the rescuer's last compound
    // names the same classes as the later rule's, no more (a rescuer for
    // `.x.collapsed.other` does not cover `.x.collapsed`), or for a
    // compound without classes is the same compound. It must also apply
    // wherever the override applies: each of its conditional contexts is
    // one of the override's (same block, or an enclosing one), so a
    // tablet-only rule never rescues a phone override.
    // Its own conditions must hold too wherever the override and the
    // later rule both match: every simple selector of the rescuer's last
    // compound is in one of theirs, and every one of its ancestor
    // requirements is one of theirs (a `.map-container.big-type` rescuer
    // does not cover `.map-container .x` outside Big HUD). An ancestor
    // part with a child or sibling combinator counts only when it is the
    // override's or the later rule's own; anything not established keeps
    // the finding.
    const sameClasses = (a, b) => a.length === b.length && a.every(c => b.includes(c));
    const covers = (t, o, r) => {
        const [tAnc, tLast] = splitLastCompound(t.selector);
        const [oAnc, oLast] = splitLastCompound(o.selector);
        const [rAnc, rLast] = splitLastCompound(r.selector);
        const lastAllowed = new Set([...simpleSelectors(oLast), ...simpleSelectors(rLast)]);
        if (!simpleSelectors(tLast).every(x => lastAllowed.has(x))) return false;
        if (/[>+~]/.test(tAnc)) return tAnc === oAnc || tAnc === rAnc;
        const ancAllowed = new Set([...simpleSelectors(oAnc), ...simpleSelectors(rAnc)]);
        return simpleSelectors(tAnc).every(x => ancAllowed.has(x));
    };
    const rescued = (o, r, rd, prop) => {
        const rInfo = info.get(r);
        for (const [p, list] of tierByProp) {
            if (!propertiesOverlap(p, prop)) continue;
            for (const { rule: t } of list) {
                const tInfo = info.get(t);
                if (!t.context.every(c => o.context.includes(c))) continue;
                if (!sameClasses(rInfo.classes, tInfo.classes)) continue;
                if (rInfo.classes.length === 0 && tInfo.last !== rInfo.last) continue;
                if (!covers(t, o, r)) continue;
                const td = winningDeclaration(t.decls, prop);
                if (rd.important && !td.important) continue;
                if (td.important && !rd.important) return true;
                const cmp = compareSpecificity(tInfo.spec, rInfo.spec);
                if (cmp > 0 || (cmp === 0 && t.order > r.order)) return true;
            }
        }
        return false;
    };
    const findings = [];
    for (const o of rules) {
        if (!o.context.some(isSizeOverrideContext)) continue;
        const { spec: oSpec, last: oLast, classes: oClasses } = info.get(o);
        const candidates = new Set(oClasses.length > 0
            ? oClasses.flatMap(c => byKey.get(`.${c}`) ?? [])
            : byKey.get(`=${oLast}`) ?? []);
        const ordered = [...candidates].filter(r => r.order > o.order).sort((p, q) => p.order - q.order);
        for (const d of o.decls) {
            if (d.prop.startsWith('--')) continue;
            for (const r of ordered) {
                if (allow(r, o, d.prop)) continue;
                const rd = winningDeclaration(r.decls, d.prop);
                if (!rd || rd.value === d.value) continue;
                const higherOrEqual = compareSpecificity(info.get(r).spec, oSpec) >= 0;
                const wins = d.important ? rd.important && higherOrEqual : rd.important || higherOrEqual;
                if (!wins || rescued(o, r, rd, d.prop)) continue;
                findings.push({
                    property: d.prop,
                    override: { line: o.line, selector: o.selector, value: d.value + (d.important ? ' !important' : '') },
                    beatenBy: { line: r.line, selector: r.selector, value: rd.value + (rd.important ? ' !important' : '') },
                });
            }
        }
    }
    return findings;
}
