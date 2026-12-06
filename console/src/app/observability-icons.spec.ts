import { TestBed } from '@angular/core/testing';
import { JUICE_ICONS } from '@juice-js/icons';
import { observabilityMenus, provideJuiceObservability } from '@juice-js/observability';

// Layout 3 draws a menu icon only when its name is registered; an unknown name is the fallback circle (#170 review, HIGH 1).
describe('menu icons', () => {
  it('provideJuiceObservability registers every icon the menu names', () => {
    TestBed.configureTestingModule({ providers: [provideJuiceObservability()] });
    const registered = new Set(TestBed.inject(JUICE_ICONS).flatMap((set) => Object.keys(set)));
    const names = (menus: ReturnType<typeof observabilityMenus>): string[] =>
      menus.flatMap((m) => [m.icon as string, ...names((m.children ?? []) as ReturnType<typeof observabilityMenus>)]).filter(Boolean);
    const missing = names(observabilityMenus('/')).filter((n) => !registered.has(n));
    expect(missing).toEqual([]);
  });
});
