import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, Observable, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_OPERATE, OBSERVABILITY_OPTIONS } from '@juice-js/observability';
import { AlertPage } from '../../projects/juice-js/observability/src/lib/pages/alert.page';
import { IncidentPage } from '../../projects/juice-js/observability/src/lib/pages/incident.page';
import { ServicePage } from '../../projects/juice-js/observability/src/lib/pages/service.page';

// Core 2.0 M5, D1 (W-29): correlation and capacity left the core. With no module installed the alert, incident and service pages carry none of their sections
// (no suggestions card, no Capacity tab), and the pages still render everything else, including the related changes list that stays public.

type Handlers = Record<string, (...args: never[]) => Observable<unknown>>;

/** An ApiService whose named calls answer and whose others never emit. */
function fake(handlers: Handlers) {
  return new Proxy({}, { get: (_, name: string) => (name === 'tenant$' ? EMPTY : handlers[name] ?? (() => EMPTY)) });
}

function setup(api: Handlers) {
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake(api) },
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
}

type Fx = { nativeElement: HTMLElement; whenStable(): Promise<unknown>; detectChanges(): void };
const flush = async (f: Fx) => { f.detectChanges(); await f.whenStable(); f.detectChanges(); await f.whenStable(); f.detectChanges(); };

describe('alert_incident_service_pages_without_module_sections', () => {
  it('the alert page of a firing alert has related changes and no suggestions card', async () => {
    setup({
      alert: () => of({ alert: { id: 'a1', rule: 'service-error-rate', severity: 'Warning', state: 'Firing', subjectKey: 'service:shop/orders@production', subjectType: 'service', subjectId: 's1',
        environment: 'production', breachStartedAt: '2026-11-30T10:00:00Z', firedAt: '2026-11-30T10:00:00Z', acknowledgedAt: null, acknowledgedBy: null, resolvedAt: null,
        lastEvaluatedAt: '2026-11-30T10:01:00Z', lastValue: 0.2, noData: false }, evidence: {}, history: [], acknowledgeComment: null, subjectHealth: [], links: [] }),
      relatedToAlert: () => of({ relation: 'correlation', note: 'Not a proven cause.', breachStartedAt: '2026-11-30T10:00:00Z', items: [] }),
      alertNotifications: () => of({ correlationKey: null, deliveries: [] }),
    });
    const fixture = TestBed.createComponent(AlertPage);
    fixture.componentRef.setInput('id', 'a1');
    await flush(fixture);
    const text = fixture.nativeElement.textContent as string;
    expect(fixture.nativeElement.querySelector('[data-testid="alert-related"]')).not.toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="alert-suggestions"]')).toBeNull();
    expect(text).not.toMatch(/Suggested with this alert|jc-suggestions/);
  });

  it('the incident page has no suggested-alerts card', async () => {
    setup({
      incident: () => of({ incident: { id: 'i1', title: 'Checkout is failing', severity: 'Critical', state: 'Investigating', createdBy: 'erin', createdAt: '2026-11-30T10:00:00Z',
        updatedAt: '2026-11-30T10:05:00Z', resolvedAt: null, assignee: null, assignedAt: null }, alerts: [], events: [], openAlerts: 0 }),
    });
    const fixture = TestBed.createComponent(IncidentPage);
    fixture.componentRef.setInput('id', 'i1');
    await flush(fixture);
    expect(fixture.nativeElement.querySelector('[data-testid="incident-events"]')).not.toBeNull();
    expect(fixture.nativeElement.querySelector('[data-testid="incident-suggestions"]')).toBeNull();
    expect(fixture.nativeElement.textContent).not.toContain('Suggested alerts');
  });

  it('the service page has no Capacity tab, and a ?tab=capacity link opens the overview', async () => {
    setup({
      resource: () => of({ id: 's1', key: 'shop/orders', type: 'service', retiredAt: null, lastSeen: '2026-11-30T10:00:00Z', signalPacks: [], links: [], health: [], instances: [] }),
      topology: () => of({ environment: null, truncated: false, nodes: [], edges: [] }),
    });
    const fixture = TestBed.createComponent(ServicePage);
    fixture.componentRef.setInput('id', 's1');
    fixture.componentRef.setInput('tab', 'capacity');
    await flush(fixture);
    const tabs = Array.from(fixture.nativeElement.querySelectorAll('[role="tab"]')).map(t => (t as HTMLElement).textContent!.trim());
    expect(tabs).toEqual(['Overview', 'Operations', 'Dependencies', 'Traces', 'Logs', 'Metrics', 'Releases']);
    expect(fixture.nativeElement.querySelector('jc-service-capacity')).toBeNull();
    expect(fixture.nativeElement.querySelector('[aria-selected="true"]')?.textContent?.trim()).toBe('Overview');
  });
});
