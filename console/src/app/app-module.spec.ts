import { TestBed } from '@angular/core/testing';
import { MenuService } from '@juice-js/core';
import { firstValueFrom } from 'rxjs';
import { AppModule } from './app.module';

/**
 * The real application configuration, with the real providers: the shell's menu is built from it the way juice-layout's nav menu builds it, at start-up.
 * A menu item juice-core cannot evaluate (a `canDisplay` function: core 2.4.1 takes every function for a class to inject) stops the whole Console with
 * NG0201 at runtime, which no build or page spec shows (core 2.0 M5, D3: `@juice-js/notifications-admin` 0.2 items carry function guards).
 */
describe('Console application configuration (NG0201 guard)', () => {
  it('builds the shell menu from the real providers, notification pages included, without a missing-provider error', async () => {
    TestBed.configureTestingModule({ imports: [AppModule] });
    const items = await firstValueFrom(TestBed.inject(MenuService).getMenu(), { defaultValue: [] as never[] });
    const flat = (menus: readonly { id?: string; children?: readonly unknown[] }[]): string[] =>
      menus.flatMap(m => [m.id ?? '', ...flat((m.children ?? []) as never)]);
    const ids = flat(items as never);
    expect(ids).toContain('observability-alert-notifications');
    expect(ids).toContain('notifications-admin-deliveries');
    expect(ids).not.toContain('notifications-admin-escalation-policies');
  });
});
