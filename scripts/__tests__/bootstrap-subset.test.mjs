/**
 * The committed Bootstrap subset must hold every Bootstrap class the markup
 * uses, and be what scripts/purge-bootstrap.config.mjs makes of the
 * bootstrap devDependency: a class added to a .razor file stays unstyled
 * until someone regenerates it (npm run bootstrap:subset).
 * Run via: node --test scripts/__tests__/bootstrap-subset.test.mjs
 */
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { PurgeCSS } from 'purgecss';
import purge, { codeWords } from '../purge-bootstrap.config.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));
const read = path => readFileSync(join(root, path), 'utf8');
const SUBSET = 'OnaPlotter/wwwroot/css/bootstrap/bootstrap.min.css';

/** Classes a stylesheet has rules for, the blocked components left out. */
const classesOf = css => new Set([...css.matchAll(/([^{}]+)\{/g)]
    .flatMap(m => m[1].split(','))
    .map(selector => [...selector.matchAll(/\.([a-z_][\w-]*)/gi)].map(m => m[1]))
    .filter(names => !names.some(name => purge.blocklist.some(word => word.test(name))))
    .flat());

/** Class names in the `class` attributes, those inside `@(...)` included. */
function usedClasses(markup) {
    const attribute = /\bclass="((?:@\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)|[^"])*)"/gi;
    return [...markup.matchAll(attribute)].flatMap(m => m[1].match(/[a-z][\w-]*/gi) ?? []);
}

test('the committed Bootstrap subset holds every Bootstrap class the markup uses', () => {
    const bootstrap = classesOf(read('node_modules/bootstrap/dist/css/bootstrap.min.css'));
    const committed = classesOf(read(SUBSET));
    const markup = readdirSync(join(root, 'OnaPlotter/Components'), { recursive: true })
        .filter(name => name.endsWith('.razor'))
        .map(name => `OnaPlotter/Components/${name}`)
        .concat('OnaPlotter/wwwroot/index.html');

    const used = new Set(markup.flatMap(path => usedClasses(read(path))).filter(name => bootstrap.has(name)));

    assert.ok(used.has('table-responsive'), 'the scan finds classes at all');
    assert.deepEqual([...used].filter(name => !committed.has(name)), [],
        'regenerate the subset: npm run bootstrap:subset');
});

test('the committed Bootstrap subset is what the config makes of the bootstrap package', async () => {
    const [{ css }] = await new PurgeCSS().purge(purge);
    assert.ok(css === read(SUBSET), 'regenerate the subset: npm run bootstrap:subset');
});

test('words in comments keep no rule; words in code and strings do', () => {
    const source = [
        '/* a row of cards */ <div class="card">',
        '@* the table view *@ <span class="badge">',
        '<!-- a modal --> <p class="small">',
        '/// <summary>The active tab.</summary>',
        'var url = "https://boat.local/x"; // the spinner shows',
        "const k = 'text-end'; // a fade",
    ].join('\n');
    const words = new Set(codeWords(source));

    for (const word of ['card', 'badge', 'small', 'https', 'boat', 'text-end']) assert.ok(words.has(word), word);
    for (const word of ['row', 'table', 'modal', 'active', 'spinner', 'fade']) assert.ok(!words.has(word), word);
    assert.deepEqual(codeWords('/* row */\n'), []);
});
