import { BUILTIN_MODULES, CORE_CONSOLE_MODULES, ServerModule, menusFromManifests } from '@juice-js/observability';
import { RUM_CONSOLE_MODULE } from '../../../projects/juice-js/observability/src/lib/modules/core-modules';
import sdk from '../../../../sdk/browser-rum/package.json';
import { entry, flat, server } from './testing';

// RUM-0 C: the Browser area is a module of its own, shown only when the server lists `rum`, and its page is a lazy chunk.

const RUM_SERVER = server('rum', [entry('browser', 'browser', 80)], ['browser', 'browser/:view', 'browser/:view/:id']);
const build = (servers: readonly ServerModule[] = [...BUILTIN_MODULES, RUM_SERVER]) => flat(menusFromManifests({ servers, libraries: CORE_CONSOLE_MODULES })).map(m => m.id);

describe('Browser RUM area (RUM-0 C)', () => {
  it('pagesOf_rum_is_browser_only', () => {
    expect(RUM_CONSOLE_MODULE.name).toBe('rum');
    expect(RUM_CONSOLE_MODULE.routes.map(r => r.path)).toEqual(['browser']);
  });

  it('browser_route_is_lazy', () => {
    const [route] = RUM_CONSOLE_MODULE.routes;
    expect(typeof route.loadChildren).toBe('function');
    expect(route.component).toBeUndefined();
    expect(route.loadComponent).toBeUndefined();
  });

  it('menu_hides_browser_without_rum_module', () => {
    expect(build(BUILTIN_MODULES)).not.toContain('browser');
    expect(build()).toContain('browser');
  });

  it('sdk_package_is_public_and_mit', () => {
    expect(sdk.name).toBe('@juice-js/observability-rum');
    expect(sdk.license).toBe('MIT');
    expect('private' in sdk).toBe(false);
  });
});
