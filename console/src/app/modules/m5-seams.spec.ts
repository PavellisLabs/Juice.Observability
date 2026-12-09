import { provideHttpClient } from '@angular/common/http';
import { provideHttpClientTesting } from '@angular/common/http/testing';
import { Component, input, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { MenuBadgeService } from '@juice-js/layout';
import {
  CORE_CONSOLE_MODULES, InstalledModules, ModuleMenuBadges, ModuleSlots, OBSERVABILITY_MODULES, ObservabilityConsoleModule, SLOT_PLACEMENTS, ServerModule, provideJuiceObservability, slotsOf,
} from '@juice-js/observability';
import { Observable, of, throwError } from 'rxjs';
import { StubPage, entry, server, settle } from './testing';

/** A slot of the incident page: it writes the inputs the page gives it as text. */
@Component({ selector: 'app-moved-incident-slot', template: '<span data-testid="moved-slot">{{ incidentId() }}|{{ environment() }}|{{ range() }}</span>' })
class IncidentSlot {
  readonly incidentId = input<string>();
  readonly environment = input<string>();
  readonly range = input<string>();
}

const badge = vi.fn((): Observable<number> => of(3));

/** A library of a module that took a moved feature over: an incident section and a count on its menu entry. */
const MOVED_LIBRARY: ObservabilityConsoleModule = {
  name: 'moved',
  routes: [{ path: 'moved', component: StubPage }],
  incidentSections: [{ key: 'suggestions', order: 10, component: async () => IncidentSlot }],
  menuExtras: { moved: { shortcut: 'g m', badge: () => badge(), badgeHint: n => `${n} waiting` } },
};

const MOVED_SERVER: ServerModule = server('moved', [entry('moved', 'moved', 150, 'explore')], ['moved']);
const CORE_SERVER: ServerModule = { name: 'core', displayName: 'core', kind: 'core', console: null };

function setup(modules: readonly ServerModule[]) {
  const installed = { modules: signal(modules), names: signal(new Set(modules.map(m => m.name))) };
  TestBed.configureTestingModule({
    providers: [
      provideRouter([{ path: '**', component: StubPage }]), provideHttpClient(), provideHttpClientTesting(), provideJuiceObservability({ approvalCount: false }),
      { provide: OBSERVABILITY_MODULES, useValue: [...CORE_CONSOLE_MODULES, MOVED_LIBRARY] },
      { provide: InstalledModules, useValue: installed },
    ],
  });
  return installed;
}

describe('Console seams for the moved features (core 2.0 M5)', () => {
  beforeEach(() => badge.mockClear());

  it('incident_slot_renders_installed_module_only', async () => {
    const render = async () => {
      const fixture = TestBed.createComponent(ModuleSlots);
      fixture.componentRef.setInput('kind', 'incident');
      fixture.componentRef.setInput('subjectId', 'i1');
      fixture.detectChanges();
      await settle(3);
      fixture.detectChanges();
      return (fixture.nativeElement as HTMLElement).querySelector('[data-testid="moved-slot"]')?.textContent;
    };
    setup([CORE_SERVER, MOVED_SERVER]);
    // the inputs the incident page gives its slots: the incident's id, the environment and the range
    expect(await render()).toBe('i1||1h');
    TestBed.resetTestingModule();
    // the module isn't installed on the server: its section stays out
    setup([CORE_SERVER]);
    expect(await render()).toBeUndefined();
    expect(slotsOf(MOVED_LIBRARY, 'incident')).toHaveLength(1);
    expect(slotsOf(MOVED_LIBRARY, 'alert')).toHaveLength(0);
  });

  it('menu_badge_only_with_module', async () => {
    // not installed: its badge is never asked for, and nothing is shown
    setup([CORE_SERVER]);
    TestBed.inject(ModuleMenuBadges);
    await settle(3);
    expect(badge).not.toHaveBeenCalled();
    expect(TestBed.inject(MenuBadgeService).get('moved')).toBeNull();
    TestBed.resetTestingModule();

    // installed: the count and what it means are on the entry with that key
    const installed = setup([CORE_SERVER, MOVED_SERVER]);
    TestBed.inject(ModuleMenuBadges);
    await settle(3);
    expect(badge).toHaveBeenCalledTimes(1);
    expect(TestBed.inject(MenuBadgeService).get('moved')).toEqual({ count: 3, hint: '3 waiting' });

    // the module goes away (a later /modules): its badge is taken off, and it isn't asked again
    installed.names.set(new Set(['core']));
    await settle(3);
    expect(TestBed.inject(MenuBadgeService).get('moved')).toBeNull();
    expect(badge).toHaveBeenCalledTimes(1);
  });

  it('a count of zero or a badge that fails shows nothing, and never breaks the menu', async () => {
    badge.mockReturnValueOnce(of(0));
    setup([CORE_SERVER, MOVED_SERVER]);
    TestBed.inject(ModuleMenuBadges);
    await settle(3);
    expect(TestBed.inject(MenuBadgeService).get('moved')).toBeNull();
    TestBed.resetTestingModule();

    badge.mockReturnValueOnce(throwError(() => new Error('down')));
    setup([CORE_SERVER, MOVED_SERVER]);
    TestBed.inject(ModuleMenuBadges);
    await settle(3);
    expect(TestBed.inject(MenuBadgeService).get('moved')).toBeNull();
  });
});

describe('slot placement (UX2 K)', () => {
  @Component({ selector: 'app-tag-slot', template: '<span class="tag">x</span>' })
  class TagSlot { readonly alertId = input<string>(); readonly serviceId = input<string>(); readonly environment = input<string>(); readonly range = input<string>(); }
  const tagged = (_: string) => TagSlot;
  const slot = (key: string, placement?: string) => ({ key, order: 1, component: async () => tagged(key), ...(placement === undefined ? {} : { placement }) });
  const LIB: ObservabilityConsoleModule = {
    name: 'placed', routes: [{ path: 'placed', component: StubPage }],
    alertSections: [slot('rel', 'related'), slot('none'), slot('bogus', 'bogus'), slot('explicit-end', 'end')],
    overviewPanels: [slot('ov', 'related')],
  };
  async function texts(kind: 'alert' | 'overview', placement?: string) {
    TestBed.resetTestingModule();
    setup([CORE_SERVER, server('placed', [entry('placed', 'placed', 150, 'explore')], ['placed'])]);
    TestBed.overrideProvider(OBSERVABILITY_MODULES, { useValue: [...CORE_CONSOLE_MODULES, LIB] });
    const fixture = TestBed.createComponent(ModuleSlots);
    fixture.componentRef.setInput('kind', kind);
    if (placement !== undefined) fixture.componentRef.setInput('placement', placement);
    fixture.detectChanges();
    await settle(4);
    fixture.detectChanges();
    return [...(fixture.nativeElement as HTMLElement).querySelectorAll('[data-slot]')].map(e => e.getAttribute('data-slot')!.replace('placed.', '')).sort();
  }

  it('related shows only in the related outlet; absent and unknown only at the end; never both', async () => {
    expect(await texts('alert', 'related')).toEqual(['rel']);
    expect(await texts('alert')).toEqual(['bogus', 'explicit-end', 'none']);
    expect(await texts('alert', 'end')).toEqual(['bogus', 'explicit-end', 'none']);
    expect(await texts('alert', 'elsewhere')).toEqual([]);
  });

  it('a page kind that knows no placement shows every slot at the end', async () => {
    expect(await texts('overview', 'related')).toEqual([]);
    expect(await texts('overview')).toEqual(['ov']);
    expect(SLOT_PLACEMENTS).toEqual({ alert: ['related'], overview: [], 'overview-number': [], service: [], incident: [] });
  });

  it('an older module without the field is unchanged', async () => {
    const old: ObservabilityConsoleModule = { name: 'placed', routes: [], alertSections: [{ key: 'old', order: 1, component: async () => tagged('old') }] };
    expect(slotsOf(old, 'alert')[0].placement).toBeUndefined();
  });
});
