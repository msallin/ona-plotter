// The clipboard module as the waypoint dialog uses it.

import test from 'node:test';
import assert from 'node:assert/strict';
import { canReadText, readText, replaceOnPaste, focusUnlessMovedOn } from './platform/clipboard.js';

function withClipboard(t, clipboard) {
    const before = Object.getOwnPropertyDescriptor(globalThis, 'navigator');
    Object.defineProperty(globalThis, 'navigator', { configurable: true, value: { clipboard } });
    t.after(() => (before ? Object.defineProperty(globalThis, 'navigator', before) : delete globalThis.navigator));
}

test('the text on the clipboard is read', async t => {
    withClipboard(t, { readText: async () => '47.6, -3.5' });
    assert.equal(canReadText(), true);
    assert.equal(await readText(), '47.6, -3.5');
});

test('a page without https has no clipboard to read', t => {
    withClipboard(t, undefined);
    assert.equal(canReadText(), false);
});

test('a refusal reads as nothing', async t => {
    withClipboard(t, { readText: async () => { throw new Error('NotAllowedError'); } });
    assert.equal(await readText(), null);
});

test('a paste replaces the whole field', () => {
    const input = Object.assign(new EventTarget(), { selected: false, select() { this.selected = true; } });
    replaceOnPaste(input);
    input.dispatchEvent(new Event('paste'));
    assert.equal(input.selected, true);
    // A dialog closed meanwhile has no field any more.
    assert.doesNotThrow(() => replaceOnPaste(null));
});

test('the field gets the focus unless the helm has gone on to another control', t => {
    const button = {};
    const body = {};
    let focused = 0;
    const input = { focus: () => focused++ };
    const before = globalThis.document;
    t.after(() => { globalThis.document = before; });
    for (const [active, expected] of [[button, 1], [body, 2], [{}, 2]]) {
        globalThis.document = { activeElement: active, body };
        focusUnlessMovedOn(input, button);
        assert.equal(focused, expected);
    }
    // A dialog closed meanwhile has no field any more.
    globalThis.document = { activeElement: button, body };
    assert.doesNotThrow(() => focusUnlessMovedOn(null, button));
});
