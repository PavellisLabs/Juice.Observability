import { Alert, Health, OpenIncident, Release } from '@juice-js/observability';
import { attentionRows, chartCaption, overviewStatus } from '../../projects/juice-js/observability/src/lib/shared/overview/overview-text';

// Overview 2.2 slice B: the status line, the attention list and the chart caption are fixed templates over the data (spec overview-2.2 §3).

const NOW = Date.parse('2026-12-09T10:00:00Z');
const ago = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString();

const svc = (name: string, state: Health['state'], extra: Partial<Health> = {}): Health => ({
  subjectType: 'service', subjectId: `id-${name}`, subjectName: name, environment: 'production', state, reasons: [], policyVersion: '1',
  evaluatedAt: ago(1), evidenceFrom: ago(6), evidenceTo: ago(1), lastEvidenceAt: ago(1), since: ago(60), stale: false, ...extra,
});
const alert = (id: string, extra: Partial<Alert> = {}): Alert => ({
  id, rule: `rule-${id}`, subjectKey: `host:db-${id}`, subjectType: 'host', subjectId: `h-${id}`, environment: 'production', severity: 'Warning', state: 'Firing',
  breachStartedAt: null, firedAt: ago(30), resolvedAt: null, lastEvaluatedAt: ago(1), lastValue: null, noData: false, acknowledgedAt: null, acknowledgedBy: null, ...extra,
});
const incident = (id: string, extra: Partial<OpenIncident> = {}): OpenIncident =>
  ({ id, title: id, severity: 'Critical', state: 'Open', createdAt: ago(42), assigneeName: null, serviceIds: [], ...extra });
const status = (health: Health[], alerts: Alert[] | null = [], incidents: OpenIncident[] = [], environment: string | null = null) =>
  overviewStatus({ health, alerts, incidents, environment });

describe('overviewStatus', () => {
  it('rule 1: a first run (no service, no environment) is null, the first-run card', () => {
    expect(status([])).toBeNull();
    expect(status([], [], [], 'staging')?.title).toBe('No services in this environment yet');
  });

  it('rule 2: every row stale says so, warn, with the newest evaluation', () => {
    const s = status([svc('a', 'Healthy', { stale: true, evaluatedAt: '2026-12-09T08:00:00Z' }), svc('b', 'Critical', { stale: true, evaluatedAt: '2026-12-09T09:00:00Z' })])!;
    expect(s.tone).toBe('warn');
    expect(s.title).toBe('Health data is stale');
    expect(s.body).toMatch(/^Last evaluated .+\. Counts may be out of date\.$/);
  });

  it('rule 3: all healthy, nothing firing, ok; singular and plural', () => {
    expect(status([svc('a', 'Healthy'), svc('b', 'Healthy')])).toEqual({ tone: 'ok', title: 'All 2 services are healthy', body: 'No alerts are firing.', action: null });
    expect(status([svc('a', 'Healthy')])!.title).toBe('The only service is healthy');
  });

  it('rule 3 with the firing alerts unknown (their read failed) makes no all-clear', () => {
    const s = status([svc('a', 'Healthy'), svc('b', 'Healthy')], null)!;
    expect(s).toEqual({ tone: 'warn', title: 'No service needs attention', body: "Firing alerts couldn't be read.", action: null });
    expect(s.title).not.toContain('healthy');
  });

  it('rule 4: healthy services with alerts firing; bad when one is Critical; "and n more"', () => {
    const one = status([svc('a', 'Healthy')], [alert('1')])!;
    expect(one).toEqual({ tone: 'warn', title: 'Services are healthy; 1 alert firing', body: 'rule-1 on host db-1.',
      action: { label: 'See firing alerts', route: ['alerts'], query: { state: 'firing' } } });
    const two = status([svc('a', 'Healthy')], [alert('1'), alert('2', { severity: 'Critical' })])!;
    expect(two.tone).toBe('bad');
    expect(two.title).toBe('Services are healthy; 2 alerts firing');
    expect(two.body).toBe('rule-2 on host db-2, and 1 more.');
  });

  it('rule 5: services needing attention, worst first, with the reason and the closing sentence', () => {
    const s = status([svc('checkout', 'Critical', { reasons: ['error_rate_high'] }), svc('db', 'Degraded'), svc('c', 'Healthy'), svc('d', 'Healthy')])!;
    expect(s.tone).toBe('bad');
    expect(s.title).toBe('2 services need attention');
    expect(s.body).toBe('checkout is critical (error rate high), and db is degraded. Everything else (2 of 4 services) is healthy.');
    expect(status([svc('db', 'Degraded'), svc('c', 'Healthy')])!).toEqual(expect.objectContaining({ tone: 'warn', title: '1 service needs attention' }));
  });

  it('rule 5: a Critical alert makes a degraded page bad; more than two reads "and n more"', () => {
    expect(status([svc('db', 'Degraded')], [alert('1', { severity: 'Critical' })])!.tone).toBe('bad');
    const s = status([svc('a', 'Offline'), svc('b', 'Degraded'), svc('c', 'Unhealthy'), svc('d', 'Degraded'), svc('e', 'Healthy')])!;
    expect(s.body).toBe('c is unhealthy, and b is degraded, and 2 more. Everything else (1 of 5 services) is healthy.');
  });

  it('rule 5: the Unknown variant names the services not evaluated yet', () => {
    const s = status([svc('a', 'Offline'), svc('b', 'Healthy'), svc('c', 'Unknown'), svc('d', 'Unknown')])!;
    expect(s.body).toBe('a is not reporting. 1 of 4 services are healthy; 2 not evaluated yet.');
  });

  it('rule 5: ties are deterministic (since, then name, then id)', () => {
    const rows = [svc('b', 'Degraded', { since: ago(10) }), svc('a', 'Degraded', { since: ago(10) }), svc('z', 'Degraded', { since: ago(90) })];
    expect(status(rows)!.body).toContain('z is degraded, and a is degraded, and 1 more.');
    expect(status([...rows].reverse())!.body).toBe(status(rows)!.body);
  });

  it('rule 6: the action is the incident, else the worst service, else the firing alerts, else none', () => {
    const health = [svc('db', 'Degraded'), svc('api', 'Critical')];
    expect(status(health, [alert('1')], [incident('i1'), incident('i2')])!.action).toEqual({ label: 'Open the incident', route: ['incidents', 'i1'] });
    expect(status(health, [alert('1')])!.action).toEqual({ label: 'Open api', route: ['services', 'id-api'], query: { env: 'production' } });
    expect(status([svc('a', 'Healthy')], [alert('1')])!.action!.label).toBe('See firing alerts');
    expect(status([svc('a', 'Healthy')])!.action).toBeNull();
  });
});


describe('attentionRows', () => {
  it('orders the four groups: Critical/Unhealthy then Critical alerts, Degraded, other alerts (unacknowledged first), Offline', () => {
    const { rows, more } = attentionRows(
      [svc('off', 'Offline'), svc('deg', 'Degraded'), svc('unh', 'Unhealthy'), svc('ok', 'Healthy'), svc('unk', 'Unknown')],
      [alert('ack', { acknowledgedBy: 'Minh' }), alert('new'), alert('crit', { severity: 'Critical' })], [], NOW, 10);
    expect(rows.map(r => r.key)).toEqual(['s:id-unh\u0000production', 'a:crit', 's:id-deg\u0000production', 'a:new', 'a:ack', 's:id-off\u0000production']);
    expect(more).toBe(0);
  });

  it('an alert on a listed service folds into its row; one on a healthy service is its own row', () => {
    const { rows } = attentionRows([svc('api', 'Critical'), svc('ok', 'Healthy')], [
      alert('1', { subjectType: 'service', subjectId: 'id-api', subjectKey: 'service:api@production' }),
      alert('2', { subjectType: 'service', subjectId: 'id-api', subjectKey: 'service:api@production' }),
      alert('3', { subjectType: 'service', subjectId: 'id-ok', subjectKey: 'service:ok@production' })], [], NOW);
    expect(rows.length).toBe(2);
    expect(rows[0].detail).toBe('Critical · since 1 h · 2 alerts firing');
    expect(rows[1].title).toBe('Alert: rule-3 on ok · production');
  });

  it('caps at five and counts the rest', () => {
    const { rows, more } = attentionRows(['a', 'b', 'c', 'd', 'e', 'f', 'g'].map(n => svc(n, 'Degraded')), [], [], NOW);
    expect(rows.length).toBe(5);
    expect(more).toBe(2);
  });

  it('writes the service, alert and Offline rows, with "incident open" from the incident\'s services', () => {
    const { rows } = attentionRows(
      [svc('api', 'Critical', { reasons: ['error_rate_high', 'no_data', 'third'], since: ago(42) }), svc('idx', 'Offline', { lastEvidenceAt: ago(20) }), svc('db', 'Degraded')],
      [alert('9', { acknowledgedBy: 'Minh', firedAt: ago(120) })], [incident('i', { serviceIds: ['id-api'] })], NOW);
    expect(rows[0]).toEqual(expect.objectContaining({ title: 'api · error rate high', detail: 'Critical · error rate high · no data · since 42 min · incident open', route: ['services', 'id-api'] }));
    expect(rows[1].title).toBe('db · degraded');
    expect(rows[2]).toEqual(expect.objectContaining({ title: 'Alert: rule-9 on host db-9', detail: 'Warning · acknowledged by Minh · 2 h ago', route: ['alerts', '9'] }));
    expect(rows[3]).toEqual(expect.objectContaining({ title: 'idx stopped reporting', detail: 'No data for 20 min · may be stopped or misconfigured' }));
  });
});

describe('chartCaption', () => {
  const hours = (fired: Record<number, number> = {}) => Array.from({ length: 24 }, (_, i) =>
    ({ hour: new Date(Date.parse('2026-12-08T10:00:00Z') + i * 3_600_000).toISOString(), fired: fired[i] ?? 0 }));
  const release = (version: string, startedAt: string, serviceId = 'id-api'): Release => ({ id: version, serviceId, environment: 'production', fromVersion: null,
    toVersion: version, startedAt, completedAt: null, instancesOnNew: 1, instancesTotal: 1, state: 'complete' });
  const names = (id: string) => (id === 'id-api' ? 'checkout-api' : undefined);

  it('no alerts and no release', () => {
    expect(chartCaption(hours(), [], [], false, names, NOW)).toBe('No alerts fired in the last 24 hours.');
  });

  it('counts the fired alerts and gives the latest from a firing alert in that hour, else the hour', () => {
    expect(chartCaption(hours({ 3: 1, 20: 2 }), [], [], false, names, NOW)).toBe('3 alerts fired, the latest 4 h ago.');
    expect(chartCaption(hours({ 23: 1 }), [alert('1', { firedAt: ago(5) })], [], false, names, NOW)).toBe('1 alert fired, the latest 5 min ago.');
  });

  it('names the latest release, "a service" when unknown, and the count when there were more or the list was cut', () => {
    expect(chartCaption(hours(), [], [release('1.5.0', ago(45))], false, names, NOW))
      .toBe('No alerts fired in the last 24 hours. Release 1.5.0 of checkout-api went out 45 min ago.');
    expect(chartCaption(hours(), [], [release('2.0', ago(10), 'gone'), release('1.0', ago(300))], false, names, NOW))
      .toBe('No alerts fired in the last 24 hours. Release 2.0 of a service went out 10 min ago. (2 releases in all).');
    expect(chartCaption(hours(), [], [release('1.0', ago(300))], true, names, NOW)).toContain('(more than 1 releases in all).');
  });
});
