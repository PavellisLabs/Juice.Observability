import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideNoopAnimations } from '@angular/platform-browser/animations';
import { EMPTY, of } from 'rxjs';
import { ApiService, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_OPTIONS, AlertDetail } from '@juice-js/observability';
import { AlertPage } from '../../projects/juice-js/observability/src/lib/pages/alert.page';

const id = '0192f3a54b7c7d3e8a1b2c3d4e5f6071';

function detail(subjectType: string, subjectKey: string): AlertDetail {
  return {
    alert: { id: 'a1', rule: 'integration-health', subjectKey, subjectType, subjectId: null, environment: null, severity: 'Warning', state: 'Firing', breachStartedAt: null,
      firedAt: null, resolvedAt: null, lastEvaluatedAt: '2026-11-29T01:00:00Z', lastValue: null, noData: false, acknowledgedAt: null, acknowledgedBy: null },
    evidence: {}, acknowledgeComment: null, history: [], subjectHealth: [], links: [],
  } as AlertDetail;
}

async function open(d: AlertDetail) {
  const fake = new Proxy({}, {
    get: (_, name: string) => () => name === 'alert' ? of(d) : name === 'alertNotifications' ? of({ correlationKey: 'alert:a1', silences: [], incidents: [] }) : EMPTY,
  });
  TestBed.resetTestingModule();
  TestBed.configureTestingModule({
    providers: [provideRouter([]), provideNoopAnimations(), { provide: ApiService, useValue: fake },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => true },
      { provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink: null } }],
  });
  const fixture = TestBed.createComponent(AlertPage);
  fixture.componentRef.setInput('id', 'a1');
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('Alert page for an integration alert', () => {
  it('links the integration subject to its instance page and offers no subject silence', async () => {
    const page = await open(detail('integration', `integration:${id}`));
    const link = page.querySelector('[data-testid="alert-open-integration"]') as HTMLAnchorElement;
    expect(link.getAttribute('href')).toContain(`/integrations/${id}`);
    expect(page.querySelector('[data-testid="alert-silence"]')).toBeNull();
    expect(page.querySelector('[data-testid="alert-open-incident"]')).not.toBeNull();
  });

  it('gives no link for a subject key that is not an instance id, and keeps the silence for other subjects', async () => {
    const odd = await open(detail('integration', 'integration:../../x'));
    expect(odd.querySelector('[data-testid="alert-open-integration"]')).toBeNull();
    const service = await open(detail('service', 'service:api@prod'));
    expect(service.querySelector('[data-testid="alert-open-integration"]')).toBeNull();
    expect(service.querySelector('[data-testid="alert-silence"]')).not.toBeNull();
  });
});
