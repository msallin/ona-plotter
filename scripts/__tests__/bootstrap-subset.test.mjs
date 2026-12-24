/**
 * The committed Bootstrap subset must hold every Bootstrap class the markup
 * uses. Bootstrap comes purged (scripts/purge-bootstrap.config.mjs), so a
 * class added to a .razor file stays unstyled until someone regenerates it.
 */
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import purge from '../purge-bootstrap.config.mjs';

const root = fileURLToPath(new URL('../../', import.meta.url));
const read = path => readFileSync(join(root, path), 'utf8');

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
    const vendor = classesOf(read('scripts/vendor/bootstrap/bootstrap.min.css'));
    const committed = classesOf(read('OnaPlotter/wwwroot/css/bootstrap/bootstrap.min.css'));
    const markup = readdirSync(join(root, 'OnaPlotter/Components'), { recursive: true })
        .filter(name => name.endsWith('.razor'))
        .map(name => `OnaPlotter/Components/${name}`)
        .concat('OnaPlotter/wwwroot/index.html');

    const used = new Set(markup.flatMap(path => usedClasses(read(path))).filter(name => vendor.has(name)));

    assert.ok(used.has('btn-primary'), 'the scan finds classes at all');
    assert.deepEqual([...used].filter(name => !committed.has(name)), [],
        'regenerate the subset with the command in scripts/purge-bootstrap.config.mjs');
});
