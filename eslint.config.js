// Repo-root ESLint config. Lints the hand-written JS interop layer
// under OnaPlotter/wwwroot so runtime-only crashes (a TDZ
// ReferenceError on a `const` read before its declaration, an
// undefined global) are caught at review time, not on a freshly
// loaded helm tablet.
//
// Scope: OnaPlotter/wwwroot/js, the service worker, the deploy/ plugin shim, the
// scripts/ build helpers, the docker/fake-radar dev radar, the
// docker/fake-data delta pump and the OnaPlotter.UiTests Playwright
// specs. The Razor-managed WASM runtime and node_modules are outside
// this config.
//
// Rule philosophy: tight runtime-correctness rules, no stylistic
// rules. The codebase is hand-formatted and consistent; `semi`,
// `quotes`, `indent` etc. would generate a large cosmetic diff that
// buries the actual signal. Likely bugs (use-before-define, no-undef,
// dupe-keys) are errors; taste calls (arrow style, comma dangle) stay
// off.

import js from '@eslint/js';
import globals from 'globals';

// The runtime-correctness rules, shared by the browser modules and the
// Playwright specs.
const runtimeRules = {
    // Catches the TDZ bug class: a `const X` used at
    // module-init time before its declaration line. Tuning:
    //   functions:false - function declarations hoist, so
    //     forward refs to `function foo()` are legitimate at
    //     runtime. Only `let`/`const`/`class` are in TDZ.
    //   classes:false - an exported factory may construct a
    //     class declared further down its module: it is called
    //     only after module init completes, so TDZ can't trip.
    //   variables:true - the actual signal.
    'no-use-before-define': ['error', {
        functions: false,
        classes: false,
        variables: true,
    }],
    // ESLint recommended already enables most of these;
    // explicit listing makes the intent visible at config-
    // review time rather than buried in a preset.
    'no-undef': 'error',
    'no-redeclare': 'error',
    'no-const-assign': 'error',
    'no-dupe-keys': 'error',
    'no-dupe-args': 'error',
    'no-unreachable': 'error',
    // Unused vars are warnings, not errors: the JS interop
    // code takes options bags from C# whose shape may carry
    // fields a given renderer ignores. A `_` prefix opts a
    // parameter or binding out explicitly.
    'no-unused-vars': ['warn', {
        argsIgnorePattern: '^_',
        varsIgnorePattern: '^_',
        // Destructuring-into-discard is the common
        // `const [_, num] = match.split(...)` shape; without
        // this the discarded slot lights up the lint and
        // hides the real signal.
        destructuredArrayIgnorePattern: '^_',
        caughtErrorsIgnorePattern: '^_',
    }],
    // Empty `catch {}` blocks are an accepted idiom here
    // (`catch { /* ignore */ }`); the real signal of no-empty
    // (an empty try or if block) still fires.
    'no-empty': ['error', { allowEmptyCatch: true }],
};

export default [
    js.configs.recommended,
    {
        files: ['OnaPlotter/wwwroot/js/**/*.js'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'module',
            globals: {
                ...globals.browser,
            },
        },
        rules: runtimeRules,
    },
    {
        files: ['OnaPlotter/wwwroot/service-worker.js'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'script',
            globals: {
                ...globals.serviceworker,
                AbortController: 'readonly',
            },
        },
        rules: {
            ...runtimeRules,
            // One file, read top down: its functions name constants of a
            // later section. They run in events, long after the whole script
            // did; a use at load time is still an error.
            'no-use-before-define': ['error', { functions: false, classes: false, variables: false }],
        },
    },
    {
        // Test files get the same rules but Node-runner globals.
        files: ['OnaPlotter/wwwroot/js/**/*.test.js', 'OnaPlotter/wwwroot/js/**/*.test.mjs',
            'OnaPlotter/wwwroot/js/__tests__/**/*.mjs'],
        languageOptions: {
            globals: {
                ...globals.node,
            },
        },
    },
    {
        // The SignalK plugin shim runs in Node as CommonJS (loaded by
        // signalk-server), not in the browser.
        files: ['deploy/**/*.js'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'commonjs',
            globals: {
                ...globals.node,
            },
        },
    },
    {
        // Build helpers invoked by MSBuild targets in
        // OnaPlotter.PublishAssets.targets (interop bundle, CACHE_NAME stamp,
        // precompression) plus their node:test suites. Node ESM.
        files: ['scripts/**/*.mjs'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'module',
            globals: {
                ...globals.node,
            },
        },
    },
    {
        // The fake radar (docker/fake-radar): Node ESM modules and
        // tests, plus the CommonJS shim signalk-server requires.
        files: ['docker/fake-radar/**/*.mjs'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'module',
            globals: {
                ...globals.node,
            },
        },
    },
    {
        files: ['docker/fake-radar/**/*.js'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'commonjs',
            globals: {
                ...globals.node,
            },
        },
    },
    {
        // The fake-data delta pump (docker/fake-data): Node ESM
        // ("type": "module" in its package.json), .js and .mjs alike.
        files: ['docker/fake-data/**/*.js', 'docker/fake-data/**/*.mjs'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'module',
            globals: {
                ...globals.node,
            },
        },
    },
    {
        // The Playwright specs and their helpers (OnaPlotter.UiTests):
        // Node ESM, plus browser globals for the functions they hand to
        // page.evaluate / waitForFunction, which run in the page (window,
        // document).
        files: ['OnaPlotter.UiTests/**/*.js', 'OnaPlotter.UiTests/**/*.mjs'],
        languageOptions: {
            ecmaVersion: 2022,
            sourceType: 'module',
            globals: {
                ...globals.node,
                ...globals.browser,
            },
        },
        rules: runtimeRules,
    },
    {
        // Files we don't write but are still inside the lint root.
        // version.g.js is generated by an MSBuild target; its
        // shape is dictated by the writer, not by hand-authored
        // discipline.
        ignores: [
            'OnaPlotter/wwwroot/js/version.g.js',
            // Playwright's own output and the UI tests' dependencies.
            'OnaPlotter.UiTests/node_modules/**',
            'OnaPlotter.UiTests/test-results/**',
            'OnaPlotter.UiTests/playwright-report/**',
            'OnaPlotter.UiTests/.auth/**',
        ],
    },
];
