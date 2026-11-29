import { DestroyRef, Injectable, Injector, effect, inject, runInInjectionContext, untracked } from '@angular/core';
import { MenuBadgeService } from '@juice-js/layout';
import { Subscription } from 'rxjs';
import { InstalledModules, OBSERVABILITY_MODULES } from './installed-modules';

/**
 * The count badges of the modules' menu entries (core 2.0 M5): for each library in the build whose module is installed on the server (the core always is), what
 * its `menuExtras[key].badge` says is shown on the entry with that key. A library whose module isn't installed is never asked, and a module that goes away
 * (a later `/modules`) is stopped and its badge taken off. A badge that fails is taken off; the menu never waits for one.
 */
@Injectable({ providedIn: 'root' })
export class ModuleMenuBadges {
  private readonly installed = inject(InstalledModules);
  private readonly libraries = inject(OBSERVABILITY_MODULES, { optional: true }) ?? [];
  private readonly badges = inject(MenuBadgeService);
  private readonly injector = inject(Injector);
  private readonly running = new Map<string, Subscription>();

  constructor() {
    effect(() => {
      const names = this.installed.names();
      untracked(() => this.sync(names));
    });
    inject(DestroyRef).onDestroy(() => {
      for (const [key, subscription] of this.running) { subscription.unsubscribe(); this.badges.clear(key); }
      this.running.clear();
    });
  }

  private sync(names: ReadonlySet<string>) {
    const wanted = new Map<string, () => Subscription>();
    for (const library of this.libraries) {
      if (library.name !== 'core' && !names.has(library.name)) continue;
      for (const [key, extra] of Object.entries(library.menuExtras ?? {})) {
        if (!extra.badge || wanted.has(key)) continue;
        const badge = extra.badge, hint = extra.badgeHint;
        wanted.set(key, () => runInInjectionContext(this.injector, badge).subscribe({
          next: count => this.badges.set(key, count > 0 ? { count, ...(hint ? { hint: hint(count) } : {}) } : null),
          error: () => this.badges.clear(key),
        }));
      }
    }
    for (const [key, subscription] of this.running) {
      if (!wanted.has(key)) { subscription.unsubscribe(); this.badges.clear(key); this.running.delete(key); }
    }
    for (const [key, start] of wanted) if (!this.running.has(key)) this.running.set(key, start());
  }
}
