import { NgComponentOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, Type, computed, effect, inject, signal } from '@angular/core';
import { ContextService } from '../../core/context.service';
import { slotsOf } from '../../modules/console-module';
import { InstalledModules, OBSERVABILITY_MODULES } from '../../modules/installed-modules';

/**
 * The Overview's fourth number: the first installed `overview-number` slot (a Pro SLO card, say) by `order` then `key`, or the core's own card (the
 * projected content) while there is none, while it loads, and when it fails to load.
 */
@Component({
  selector: 'jc-overview-number',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NgComponentOutlet],
  styles: `:host { display: contents; }`,
  template: `@if (component(); as c) { <div class="jc-module-slot" [attr.data-slot]="key()"><ng-container *ngComponentOutlet="c; inputs: inputs()" /></div> } @else { <ng-content /> }`,
})
export class OverviewNumber {
  private readonly installed = inject(InstalledModules);
  private readonly libraries = inject(OBSERVABILITY_MODULES, { optional: true }) ?? [];
  private readonly ctx = inject(ContextService);

  protected readonly inputs = computed(() => ({ environment: this.ctx.environment(), range: this.ctx.range() }));
  private readonly slot = computed(() => {
    const names = this.installed.names();
    const capabilities = this.installed.modules().flatMap(m => m.capabilities ?? []);
    const available = (key?: string) => !key || capabilities.some(c => c.key === key && c.enabled && c.state === 'available');
    return this.libraries
      .filter(l => l.name === 'core' || names.has(l.name))
      .flatMap(l => slotsOf(l, 'overview-number').filter(s => available(s.capability)).map(slot => ({ key: `${l.name}.${slot.key}`, slot })))
      .sort((a, b) => a.slot.order - b.slot.order || a.slot.key.localeCompare(b.slot.key))[0] ?? null;
  });
  protected readonly key = computed(() => this.slot()?.key ?? null);
  protected readonly component = signal<Type<unknown> | null>(null);

  constructor() {
    effect(() => {
      const wanted = this.slot();
      this.component.set(null);
      wanted?.slot.component().then(
        c => { if (this.slot() === wanted) this.component.set(c); },
        () => console.warn(`[observability] slot '${wanted.key}' failed to load; the core card shows`));
    });
  }
}
