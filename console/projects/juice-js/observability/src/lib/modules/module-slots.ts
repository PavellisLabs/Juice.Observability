import { NgComponentOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, Type, computed, effect, inject, input, signal } from '@angular/core';
import { ContextService } from '../core/context.service';
import { ConsoleSlot, SlotKind, effectivePlacement, slotsOf } from './console-module';
import { InstalledModules, OBSERVABILITY_MODULES } from './installed-modules';

/** `note` is set when the slot's capability is enabled but not available: the quiet line shows instead of the component. */
interface Loaded { key: string; component: Type<unknown> | null; note: string | null; inputs: Record<string, unknown> }

/**
 * The slots of one kind on a page, from the modules installed on the server and compiled into this build: Overview panels, service sections or alert
 * sections. Each is a component its module's library loads lazily; a failing one is left out, and never takes the page with it.
 */
@Component({
  selector: 'jc-module-slots',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [NgComponentOutlet],
  template: `
    @for (slot of loaded(); track slot.key) {
      <div class="jc-module-slot" [attr.data-slot]="slot.key">
        @if (slot.component) { <ng-container *ngComponentOutlet="slot.component; inputs: slot.inputs" /> }
        @else { <p class="jc-muted" data-testid="slot-note">{{ slot.note }}</p> }
      </div>
    }`,
})
export class ModuleSlots {
  private readonly installed = inject(InstalledModules);
  private readonly libraries = inject(OBSERVABILITY_MODULES, { optional: true }) ?? [];
  private readonly ctx = inject(ContextService);

  readonly kind = input.required<SlotKind>();
  /** The service or alert the page shows (`serviceId` or `alertId` of the slot's inputs); none on the Overview. */
  readonly subjectId = input<string | null>(null);
  /** Which outlet of the page this is: the slots whose effective placement equals it show here (each slot in exactly one outlet). */
  readonly placement = input<string>('end');

  /** Which slots show: the module is installed and, for a slot that names a capability, the server reports it enabled; in `order` then `key`. The core is always installed. */
  protected readonly wanted = computed(() => {
    const names = this.installed.names();
    const capabilities = this.installed.modules().flatMap(m => m.capabilities ?? []);
    const slots: { module: string; slot: ConsoleSlot; note: string | null }[] = [];
    for (const library of this.libraries) {
      if (library.name !== 'core' && !names.has(library.name)) continue;
      for (const slot of slotsOf(library, this.kind())) {
        if (effectivePlacement(this.kind(), slot) !== this.placement()) continue;
        const capability = slot.capability ? capabilities.find(c => c.key === slot.capability) : null;
        if (slot.capability && !capability?.enabled) continue;
        slots.push({ module: library.name, slot, note: capability && capability.state !== 'available' ? `${slot.key} is ${capability.state}${capability.reason ? ` (${capability.reason})` : ''}.` : null });
      }
    }
    return slots.sort((a, b) => a.slot.order - b.slot.order || a.slot.key.localeCompare(b.slot.key));
  });

  private readonly inputs = computed<Record<string, unknown>>(() => {
    const common = { environment: this.ctx.environment(), range: this.ctx.range() };
    const id = this.subjectId();
    switch (this.kind()) {
      case 'service': return { serviceId: id, ...common };
      case 'alert': return { alertId: id, ...common };
      case 'incident': return { incidentId: id, ...common };
      default: return common;
    }
  });

  private readonly requested = new Set<string>();
  private readonly components = signal(new Map<string, Type<unknown>>());
  protected readonly loaded = computed<Loaded[]>(() => this.wanted()
    .map(w => ({ key: `${w.module}.${w.slot.key}`, component: this.components().get(`${w.module}.${w.slot.key}`) ?? null, note: w.note, inputs: this.inputs() }))
    .filter(l => l.note || l.component));

  constructor() {
    effect(() => {
      for (const { module, slot, note } of this.wanted()) {
        const key = `${module}.${slot.key}`;
        if (note || this.requested.has(key)) continue;
        this.requested.add(key);
        slot.component().then(
          component => this.components.update(map => new Map(map).set(key, component)),
          () => console.warn(`[observability] slot '${key}' failed to load and is left out`));
      }
    });
  }
}
