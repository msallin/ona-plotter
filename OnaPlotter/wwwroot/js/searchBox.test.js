// Tests for searchBox.js, the writes to the search field's uncontrolled input.
// Run with: node --test OnaPlotter/wwwroot/js/searchBox.test.js

import { test } from 'node:test';
import assert from 'node:assert/strict';
import { setValue } from './searchBox.js';

test('the field takes the text, and nothing as an empty one', () => {
    const input = { value: 'old' };
    setValue(input, 'Belle-Ile');
    assert.equal(input.value, 'Belle-Ile');
    setValue(input, null);
    assert.equal(input.value, '');
});

test('a field that is not there is left alone', () => {
    assert.doesNotThrow(() => setValue(null, 'Belle-Ile'));
});
