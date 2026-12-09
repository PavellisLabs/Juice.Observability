import { Alert, Health, HealthState, OpenIncident, Release } from '../../core/models';
import { ReasonPipe, formatTime, plural, subjectLabel } from '../format';

/**
 * The Overview's sentences (docs/overview.md, spec "overview-2.2" §3): every one from a fixed template over the page's data, nothing generated.
 * Names come from telemetry: these return plain strings, which the templates only ever interpolate.
 */

export type Tone = 'ok' | 'warn' | 'bad';
/** A Console route (for `jcLink`) and its query. */
export interface Target { route: string[]; query?: Record<string, string | null> }
export interface OverviewStatus { tone: Tone; title: string; body: string; action: (Target & { label: string }) | null }
export interface AttentionRow extends Target { key: string; state: HealthState; title: string; detail: string }
export interface Attention { rows: AttentionRow[]; more: number }

/** Not healthy and evaluated, worst first. */
const WORST: readonly HealthState[] = ['Critical', 'Unhealthy', 'Degraded', 'Offline'];
const WORDS: Partial<Record<HealthState, string>> = { Critical: 'critical', Unhealthy: 'unhealthy', Degraded: 'degraded', Offline: 'not reporting' };

const reasonPipe = new ReasonPipe();
const reason = (code: string) => reasonPipe.transform(code);
const time = (iso: string | null | undefined) => (iso ? Date.parse(iso) : 0);
const text = (a: string, b: string) => (a < b ? -1 : a > b ? 1 : 0);

/** How long from `iso` to `now`: "40 s", "42 min", "3 h", "2 d". */
export function span(iso: string, now: number): string {
  const s = Math.max(0, Math.round((now - Date.parse(iso)) / 1000));
  if (s < 60) return `${s} s`;
  if (s < 3600) return `${Math.round(s / 60)} min`;
  if (s < 86_400) return `${Math.round(s / 3600)} h`;
  return `${Math.round(s / 86_400)} d`;
}

/** Ties go by `since` (oldest first), then name, then id, so the same data always reads the same. */
function byAge(a: Health, b: Health) { return time(a.since) - time(b.since) || text(a.subjectName, b.subjectName) || text(a.subjectId, b.subjectId); }
function worstFirst(health: readonly Health[]) {
  return health.filter(h => WORST.includes(h.state)).sort((a, b) => WORST.indexOf(a.state) - WORST.indexOf(b.state) || byAge(a, b));
}
/** Critical first, then unacknowledged, then the oldest. */
function alertOrder(a: Alert, b: Alert) {
  return Number(b.severity === 'Critical') - Number(a.severity === 'Critical') || Number(!!a.acknowledgedBy) - Number(!!b.acknowledgedBy)
    || time(a.firedAt) - time(b.firedAt) || text(a.rule, b.rule) || text(a.id, b.id);
}

function phrase(h: Health) { return `${h.subjectName} is ${WORDS[h.state]}${h.reasons[0] ? ` (${reason(h.reasons[0])})` : ''}`; }

export interface StatusInput {
  health: readonly Health[];
  /** Null when the firing alerts couldn't be read: nothing is said about them. */
  alerts: readonly Alert[] | null;
  incidents: readonly OpenIncident[];
  environment: string | null;
}

/** The status line; null on a first run (no service seen in any environment), which keeps its own card. */
export function overviewStatus({ health, alerts, incidents, environment }: StatusInput): OverviewStatus | null {
  if (!health.length && !environment) return null;
  const firing = [...(alerts ?? [])].sort(alertOrder);
  const bad = worstFirst(health);
  const [t, n, h] = [health.length, bad.length, health.filter(x => x.state === 'Healthy').length];
  const criticalAlert = firing.some(a => a.severity === 'Critical');
  const action = actionOf(bad, firing, incidents);

  if (t && health.every(x => x.stale)) {
    const newest = health.reduce((m, x) => (time(x.evaluatedAt) > time(m) ? x.evaluatedAt : m), health[0].evaluatedAt);
    return { tone: 'warn', title: 'Health data is stale', body: `Last evaluated ${formatTime(newest, 'minute')}. Counts may be out of date.`, action };
  }
  // Firing alerts unknown: no all-clear, only what the health says.
  if (!n && !alerts) return { tone: 'warn', title: 'No service needs attention', body: 'Firing alerts couldn\'t be read.', action };
  if (!n && !firing.length) {
    const title = !t ? 'No services in this environment yet' : t === 1 ? 'The only service is healthy' : `All ${t} services are healthy`;
    return { tone: 'ok', title, body: 'No alerts are firing.', action };
  }
  if (!n) {
    const a = firing.length;
    return {
      tone: criticalAlert ? 'bad' : 'warn', title: `Services are healthy; ${a} ${plural(a, 'alert')} firing`,
      body: `${firing[0].rule} on ${subjectLabel(firing[0].subjectKey)}${a > 1 ? `, and ${a - 1} more` : ''}.`, action,
    };
  }
  const worst = bad.some(x => x.state === 'Critical' || x.state === 'Unhealthy') || criticalAlert;
  const closing = h + n === t
    ? (h ? `Everything else (${h} of ${t} services) is healthy.` : '')
    : `${h} of ${t} services are healthy; ${t - h - n} not evaluated yet.`;
  const body = `${bad.slice(0, 2).map(phrase).join(', and ')}${n > 2 ? `, and ${n - 2} more.` : '.'} ${closing}`.trim();
  return { tone: worst ? 'bad' : 'warn', title: `${n} ${n === 1 ? 'service needs' : 'services need'} attention`, body, action };
}

function actionOf(bad: Health[], firing: Alert[], incidents: readonly OpenIncident[]): OverviewStatus['action'] {
  // The API lists open incidents most severe first, then oldest.
  if (incidents[0]) return { label: 'Open the incident', route: ['incidents', incidents[0].id] };
  if (bad[0]) return { label: `Open ${bad[0].subjectName}`, route: ['services', bad[0].subjectId], query: { env: bad[0].environment } };
  if (firing.length) return { label: 'See firing alerts', route: ['alerts'], query: { state: 'firing' } };
  return null;
}

/**
 * What needs someone, the most urgent first, at most `max` rows: Critical or Unhealthy services and then Critical alerts on anything else; Degraded
 * services; the other firing alerts, unacknowledged first; services that stopped reporting. An alert on a listed service is counted on its row.
 */
export function attentionRows(health: readonly Health[], alerts: readonly Alert[], incidents: readonly OpenIncident[], now: number, max = 5): Attention {
  const listed = worstFirst(health);
  const keyOf = (id: string | null, env: string | null) => `${id}\u0000${env ?? ''}`;
  const onService = new Map<string, number>();
  const own: Alert[] = [];
  const rowKeys = new Set(listed.map(h => keyOf(h.subjectId, h.environment)));
  for (const a of alerts) {
    const key = keyOf(a.subjectId, a.environment);
    if (a.subjectType === 'service' && rowKeys.has(key)) onService.set(key, (onService.get(key) ?? 0) + 1);
    else own.push(a);
  }
  const withIncident = new Set(incidents.flatMap(i => i.serviceIds));

  const service = (h: Health): AttentionRow => {
    const firing = onService.get(keyOf(h.subjectId, h.environment)) ?? 0;
    const route = { key: `s:${keyOf(h.subjectId, h.environment)}`, state: h.state, route: ['services', h.subjectId], query: { env: h.environment } };
    if (h.state === 'Offline') {
      return { ...route, title: `${h.subjectName} stopped reporting`, detail: `No data for ${span(h.lastEvidenceAt ?? h.since, now)} · may be stopped or misconfigured` };
    }
    const detail = [h.state, ...h.reasons.slice(0, 2).map(reason), `since ${span(h.since, now)}`,
      ...(withIncident.has(h.subjectId) ? ['incident open'] : []), ...(firing ? [`${firing} ${plural(firing, 'alert')} firing`] : [])];
    return { ...route, title: `${h.subjectName} · ${h.reasons[0] ? reason(h.reasons[0]) : WORDS[h.state]}`, detail: detail.join(' · ') };
  };
  const alert = (a: Alert): AttentionRow => ({
    key: `a:${a.id}`, state: a.severity === 'Critical' ? 'Critical' : 'Degraded', route: ['alerts', a.id],
    title: `Alert: ${a.rule} on ${subjectLabel(a.subjectKey)}`,
    detail: `${a.severity}${a.acknowledgedBy ? ` · acknowledged by ${a.acknowledgedBy}` : ''}${a.firedAt ? ` · ${span(a.firedAt, now)} ago` : ''}`,
  });

  const sortedAlerts = own.sort(alertOrder);
  const all = [
    ...listed.filter(h => h.state === 'Critical' || h.state === 'Unhealthy').map(service),
    ...sortedAlerts.filter(a => a.severity === 'Critical').map(alert),
    ...listed.filter(h => h.state === 'Degraded').map(service),
    ...sortedAlerts.filter(a => a.severity !== 'Critical').map(alert),
    ...listed.filter(h => h.state === 'Offline').map(service),
  ];
  return { rows: all.slice(0, max), more: Math.max(0, all.length - max) };
}

/** The 24-hour chart's caption: how many alerts fired and when the latest did, and the latest release. */
export function chartCaption(hours: readonly { hour: string; fired: number }[], firing: readonly Alert[], releases: readonly Release[], truncated: boolean,
  serviceName: (id: string) => string | undefined, now: number): string {
  const fired = hours.reduce((n, h) => n + h.fired, 0);
  let caption = '';
  if (!fired) caption += 'No alerts fired in the last 24 hours.';
  else {
    const hour = [...hours].reverse().find(h => h.fired)!.hour;
    // The buckets know the hour only: a firing alert in that hour gives the exact time.
    const latest = firing.map(a => a.firedAt).filter((at): at is string => !!at && time(at) >= time(hour)).sort((a, b) => time(a) - time(b)).at(-1) ?? hour;
    caption += `${fired} ${plural(fired, 'alert')} fired, the latest ${span(latest, now)} ago.`;
  }
  const latestRelease = [...releases].sort((a, b) => time(a.startedAt) - time(b.startedAt)).at(-1);
  if (latestRelease) {
    caption += ` Release ${latestRelease.toVersion} of ${serviceName(latestRelease.serviceId) ?? 'a service'} went out ${span(latestRelease.startedAt, now)} ago.`;
    if (releases.length > 1 || truncated) caption += ` (${truncated ? 'more than ' : ''}${releases.length} releases in all).`;
  }
  return caption.trim();
}
