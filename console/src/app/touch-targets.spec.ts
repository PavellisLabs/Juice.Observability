import { beforeAll } from 'vitest';
import { compile } from 'sass';

/**
 * Touch targets (WCAG 2.5.8, and 44 px on a phone): the library's styles are compiled for real and the rules are read back, because a jsdom
 * run has no layout to measure. The live pixel heights are measured in a browser.
 */
declare const process: { cwd(): string };   // the specs have no node types; vitest runs in node, from the console/ folder
const lib = (p: string) => `${process.cwd()}/projects/juice-js/observability/${p}`;

let compact = '';
let services = '';
beforeAll(async () => {
  const fs = (await import('node:fs' as string)) as { readFileSync(p: string, enc: string): string };
  // the app build resolves a package's "sass" export; sass alone doesn't, so the one such import the styles have is mapped by hand
  const layoutStyles = { canonicalize: (url: string) => (url === '@juice-js/layout/page-header' ? new URL(`file:///${process.cwd().replace(/\\/g, '/')}/node_modules/@juice-js/layout/styles/_page-header.scss`) : null), load: (url: URL) => ({ contents: fs.readFileSync(decodeURIComponent(url.pathname.slice(1)), 'utf8'), syntax: 'scss' as const }) };
  compact = compile(lib('styles/_observability.scss'), { importers: [layoutStyles], loadPaths: [`${process.cwd()}/node_modules`], quietDeps: true, silenceDeprecations: ['import', 'global-builtin', 'color-functions', 'mixed-decls'] }).css.replace(/\s+/g, ' ');
  services = fs.readFileSync(lib('src/lib/pages/services.page.ts'), 'utf8');
});

describe('touch targets', () => {
  it('breadcrumbs, state chips, the chip close link and the Show retired link are 24 px at least', () => {
    expect(compact).toMatch(/\.jc-crumb, a\.jc-chip, \.jc-chip > a, a\.jc-touch \{[^}]*display: inline-flex[^}]*min-height: 24px/);
  });

  it('on a phone they are 44 px, and so are the page buttons in the pages\' own bars', () => {
    const phone = compact.slice(compact.indexOf('@media (max-width: 600px) { .jc-crumb'));
    expect(phone).toMatch(/^@media \(max-width: 600px\) \{ \.jc-crumb, a\.jc-chip, \.jc-chip > a, a\.jc-touch \{ min-height: 44px/);
    expect(phone).toMatch(/\.jc-context, \.jc-page-header, \.jc-actions[^{]*\.mat-mdc-button-base \{ min-height: 44px/);
  });

  it('the Show retired link carries the class', () => {
    expect(services).toMatch(/class="jc-small jc-touch" data-testid="services-retired"/);
  });
});
