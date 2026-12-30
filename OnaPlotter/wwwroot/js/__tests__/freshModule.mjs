// An instance of a module of its own, for one that keeps state: run as a
// classic script, so it must import nothing. Coverage counts every instance
// as the file: the run has its URL, and `export` is blanked, not cut.

import { readFileSync } from 'node:fs';
import vm from 'node:vm';

/** The module at `url` on a page of `globals`; its functions are on the
 *  answer. What it returns comes from another realm: copy before comparing. */
export function freshModule(url, globals) {
    const context = vm.createContext({ ...globals });
    const source = readFileSync(url, 'utf8').replace(/^export /gm, '       ');
    vm.runInContext(source, context, { filename: url.href });
    return context;
}
