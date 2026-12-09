import { Type } from '@angular/core';
import { Routes } from '@angular/router';
import { Observable } from 'rxjs';

/**
 * A module's part of the Console (core 2.0 M3, E7): compiled into the Console's build, never fetched at runtime (W-11). The server's module
 * manifest (`GET /api/v1/modules`) is data that shows, hides, labels and orders what the library defines; it never names code to load.
 *
 * The server owns the menu entries (key, label, route, icon, order, policy and group). The library owns the routes, the components and
 * `menuExtras`, by menu key. An entry shows only when its module is installed, this library defines its route, and the core policy allows it.
 */
export interface ObservabilityConsoleModule {
  /** The module's name on the server (`/modules`). `core` is the platform itself. */
  readonly name: string;
  /** Routes relative to the Console's base path. Their first segment can't be the core's, another module's, or `auth`. */
  readonly routes: Routes;
  /** Panels on the Overview page. Inputs: `environment`, `range`. */
  readonly overviewPanels?: readonly ConsoleSlot[];
  /**
   * The Overview's fourth key number (2.2): the first installed one, by `order` then `key`, takes the place of the core's "Service uptime, 30 days"
   * card, which comes back when it fails to load. Inputs: `environment`, `range`. `placement` is not used.
   */
  readonly overviewNumbers?: readonly ConsoleSlot[];
  /** Sections on the service page. Inputs: `serviceId`, `environment`, `range`. */
  readonly serviceSections?: readonly ConsoleSlot[];
  /** Sections on the alert page. Inputs: `alertId`, `environment`, `range`. */
  readonly alertSections?: readonly ConsoleSlot[];
  /** Sections on the incident page (core 2.0 M5). Inputs: `incidentId`, `environment`, `range`. */
  readonly incidentSections?: readonly ConsoleSlot[];
  /**
   * Go-to shortcuts (`g x`) and count badges for menu entries, by the entry's key. `badge` is asked only while the module is installed on the server, and
   * the menu shows its latest count on the entry (nothing at 0); it runs in the Console's injection context, so it may `inject` what it reads. `badgeHint`
   * says what the count means (the entry's tooltip).
   */
  readonly menuExtras?: Readonly<Record<string, ConsoleMenuExtra>>;
}

/** What a library adds to one menu entry of its module. */
export interface ConsoleMenuExtra {
  readonly shortcut?: string;
  readonly badge?: () => Observable<number>;
  readonly badgeHint?: (count: number) => string;
}

/** One slot's content, lazily loaded. Shown in `order`, then `key`, when its module is installed. */
export interface ConsoleSlot {
  readonly key: string;
  readonly order: number;
  readonly component: () => Promise<Type<unknown>>;
  /** Where on the page it shows. Alert pages know 'related' (right after "Around this alert"); an absent or unknown value means the end of the page. Optional: an older module has none. */
  readonly placement?: string;
  /**
   * A capability key (`/modules`, core 2.1). The slot is created only while that capability is enabled: when it is also available the component shows, when it
   * is degraded or unavailable one quiet line does, and when it is off or the server doesn't report it, nothing (no request of the component is made). Optional: an older module has none.
   */
  readonly capability?: string;
}

/** The slot kinds a page hosts. */
export type SlotKind = 'overview' | 'overview-number' | 'service' | 'alert' | 'incident';

/** The placements each page kind knows besides 'end' (the end of the page, where a slot with no placement, or one the page doesn't know, shows). */
export const SLOT_PLACEMENTS: Readonly<Record<SlotKind, readonly string[]>> = { alert: ['related'], overview: [], 'overview-number': [], service: [], incident: [] };

/** Where a slot shows on a page of this kind: its placement when the page knows it, otherwise 'end'. */
export function effectivePlacement(kind: SlotKind, slot: ConsoleSlot): string {
  const placement = slot.placement;
  return placement && placement !== 'end' && SLOT_PLACEMENTS[kind].includes(placement) ? placement : 'end';
}

export function slotsOf(module: ObservabilityConsoleModule, kind: SlotKind): readonly ConsoleSlot[] {
  switch (kind) {
    case 'overview': return module.overviewPanels ?? [];
    case 'overview-number': return module.overviewNumbers ?? [];
    case 'service': return module.serviceSections ?? [];
    case 'alert': return module.alertSections ?? [];
    case 'incident': return module.incidentSections ?? [];
  }
}
