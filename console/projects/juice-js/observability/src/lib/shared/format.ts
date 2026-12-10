import { ChangeDetectionStrategy, Component, Pipe, PipeTransform, computed, input } from '@angular/core';

/** Milliseconds since the epoch of an ISO 8601 time, keeping the sub-millisecond digits that Date.parse drops. */
export function preciseTime(iso: string): number {
  const fraction = /\.\d{3}(\d+)/.exec(iso)?.[1];
  return Date.parse(iso) + (fraction ? Number(`0.${fraction}`) : 0);
}

/** The 32-hex trace id of a W3C traceparent ("00-<trace id>-<span id>-01"); any other text unchanged but trimmed and lower-cased. */
export function plainTraceId(text: string): string {
  const lower = text.trim().toLowerCase();
  return /^[0-9a-f]{2}-([0-9a-f]{32})-[0-9a-f]{16}-[0-9a-f]{2}$/.exec(lower)?.[1] ?? lower;
}

/** 0.8 ms, 120 ms, 1.42 s, 2 m 05 s. */
export function formatDuration(ms: number | null | undefined): string {
  if (ms === null || ms === undefined || Number.isNaN(ms)) return '—';
  if (ms === 0) return '0 s';
  if (ms < 0) return `-${formatDuration(-ms)}`;
  if (ms < 1) return `${ms.toFixed(2)} ms`;
  if (ms < 1000) return `${Math.round(ms * 10) / 10} ms`;
  if (ms < 60_000) return `${(ms / 1000).toFixed(2)} s`;
  const s = Math.round(ms / 1000);
  return `${Math.floor(s / 60)} m ${String(s % 60).padStart(2, '0')} s`;
}

export function formatBytes(bytes: number | null | undefined): string {
  if (bytes === null || bytes === undefined) return '—';
  if (bytes < 0) return `-${formatBytes(-bytes)}`;
  const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB'];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) { value /= 1024; unit++; }
  return `${value < 10 && unit > 0 ? value.toFixed(1) : Math.round(value)} ${units[unit]}`;
}

export function formatPercent(rate: number | null | undefined): string {
  if (rate === null || rate === undefined) return '—';
  const p = rate * 100;
  return `${p === 0 ? '0' : p < 0.1 ? '<0.1' : p.toFixed(p < 10 ? 1 : 0)} %`;
}

export function formatAgo(iso: string | null | undefined): string {
  if (!iso) return '—';
  const s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (s < 60) return `${Math.max(s, 0)} s ago`;
  if (s < 3600) return `${Math.round(s / 60)} min ago`;
  if (s < 86_400) return `${Math.round(s / 3600)} h ago`;
  return `${Math.round(s / 86_400)} d ago`;
}

/**
 * Copies text to the clipboard. Over plain HTTP at an address the browser has no clipboard API: the element showing the text is selected instead,
 * ready for Ctrl+C / ⌘C. Says which happened.
 */
export async function copyText(text: string, shownIn: Element | null): Promise<'copied' | 'selected'> {
  try {
    if (navigator.clipboard) { await navigator.clipboard.writeText(text); return 'copied'; }
  } catch { /* refused: select it instead */ }
  if (shownIn) window.getSelection()?.selectAllChildren(shownIn);
  return 'selected';
}

/** The English word for a count: `one` for exactly 1, else `other` (`one` + "s" by default). The nouns are English, so the rule is too, whatever the locale. */
export function plural(n: number | null | undefined, one: string, other = one + 's'): string { return n === 1 ? one : other; }

/** `{{ n }} {{ n | jcPlural: 'service' }}`, by {@link plural}. */
@Pipe({ name: 'jcPlural' })
export class PluralPipe implements PipeTransform {
  transform(n: number | null | undefined, one: string, other?: string) { return plural(n, one, other); }
}

@Pipe({ name: 'duration' })
export class DurationPipe implements PipeTransform {
  transform(ms: number | null | undefined) { return formatDuration(ms); }
}

@Pipe({ name: 'percent2' })
export class PercentPipe implements PipeTransform {
  transform(rate: number | null | undefined) { return formatPercent(rate); }
}

@Pipe({ name: 'ago' })
export class AgoPipe implements PipeTransform {
  transform(iso: string | null | undefined) { return formatAgo(iso); }
}

/** A reason code such as `dependency_failed:shop/payments` as words. */
@Pipe({ name: 'reason' })
export class ReasonPipe implements PipeTransform {
  transform(code: string) {
    const [what, subject] = code.split(/:(.*)/s);
    const text = reasonWords(what);
    return subject ? `${text}: ${subject}` : text;
  }
}

// ─── UX1: times with their zone, values with their unit ───

/** A whole ISO 8601 timestamp with an offset: `2026-11-30T13:48:50.0000000+00:00`, `…Z`, 0 to 9 fraction digits, seconds optional. */
const ISO_TIMESTAMP = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,9}))?)?(Z|[+-]\d{2}:?\d{2})$/;

/** Whether the text is a whole ISO 8601 timestamp with a zone (a date alone or a clock time alone is not). */
export function isIsoTimestamp(text: unknown): text is string {
  return typeof text === 'string' && ISO_TIMESTAMP.test(text) && !Number.isNaN(parseIso(text));
}

/** Epoch milliseconds of an ISO timestamp (the fraction cut to what Date.parse reads everywhere), or NaN. */
function parseIso(iso: string): number {
  const m = ISO_TIMESTAMP.exec(iso);
  if (!m) return Number.NaN;
  const [, y, mo, d, h, mi, s, f, z] = m;
  const offset = z === 'Z' ? 'Z' : z.includes(':') ? z : `${z.slice(0, 3)}:${z.slice(3)}`;
  return Date.parse(`${y}-${mo}-${d}T${h}:${mi}:${s ?? '00'}.${(f ?? '').padEnd(3, '0').slice(0, 3)}${offset}`);
}

/**
 * "Nov 30, 20:50 GMT+7": en-US, 24 hours, the zone always shown, the year only when it isn't this year ("Dec 31 2025, 23:59:59 UTC"). Empty is '—'; text
 * that isn't a whole ISO timestamp is returned unchanged (the page renders it as text). `timeZone` is an IANA name; the browser's zone by default.
 */
export function formatTime(iso: string | null | undefined, precision: 'minute' | 'second' | 'millisecond' = 'minute', timeZone?: string): string {
  if (iso === null || iso === undefined || iso === '') return '—';
  if (!isIsoTimestamp(iso)) return iso;
  const at = new Date(parseIso(iso));
  const options: Intl.DateTimeFormatOptions = {
    month: 'short', day: 'numeric', year: 'numeric', hour: '2-digit', minute: '2-digit', second: '2-digit', fractionalSecondDigits: 3, hourCycle: 'h23', timeZoneName: 'short', timeZone,
  };
  let parts: Record<string, string>;
  let thisYear: string;
  try {
    const read = (d: Date) => Object.fromEntries(new Intl.DateTimeFormat('en-US', options).formatToParts(d).map(p => [p.type, p.value]));
    parts = read(at);
    thisYear = read(new Date())['year'];
  } catch {
    return iso;   // an unknown time zone name
  }
  const year = parts['year'] === thisYear ? '' : ` ${parts['year']}`;
  const clock = `${parts['hour']}:${parts['minute']}${precision === 'minute' ? '' : `:${parts['second']}`}${precision === 'millisecond' ? `.${parts['fractionalSecond']}` : ''}`;
  return `${parts['month']} ${parts['day']}${year}, ${clock} ${parts['timeZoneName']}`;
}

@Pipe({ name: 'jcTime' })
export class TimePipe implements PipeTransform {
  transform(iso: string | null | undefined, precision: 'minute' | 'second' | 'millisecond' = 'minute') { return formatTime(iso, precision); }
}

/** How long ago a time was, or `in 5 min` when it is still to come. */
export function formatRelative(iso: string): string {
  const s = Math.round((parseIso(iso) - Date.now()) / 1000);
  if (s <= 0) return formatAgo(iso);
  if (s < 60) return `in ${s} s`;
  if (s < 3600) return `in ${Math.round(s / 60)} min`;
  if (s < 86_400) return `in ${Math.round(s / 3600)} h`;
  return `in ${Math.round(s / 86_400)} d`;
}

/**
 * A time as a `<time>` element: the absolute time with its zone, or how long ago (`mode="relative"`), with the exact time in the title.
 * It reads the clock when it renders, so a relative text is as old as the page's last render.
 */
@Component({
  selector: 'jc-time',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<time [attr.datetime]="iso()" [attr.title]="title()">{{ text() }}</time>`,
})
export class TimeText {
  readonly at = input<string | null | undefined>();
  readonly mode = input<'absolute' | 'relative'>('absolute');
  readonly precision = input<'minute' | 'second' | 'millisecond'>('minute');
  protected readonly iso = computed(() => (isIsoTimestamp(this.at()) ? this.at()! : null));
  protected readonly title = computed(() => (this.iso() ? formatTime(this.iso(), this.precision() === 'millisecond' ? 'millisecond' : 'second') : null));
  protected readonly text = computed(() =>
    this.mode() === 'relative' && this.iso() ? formatRelative(this.iso()!) : formatTime(this.at(), this.precision()));
}

/** What a value measures: a ratio (0.05 is 5 %), a duration, a size, a count, an SLO burn rate, or a UCUM unit such as `By` or `{charge}/s`. */
export type ValueUnit = 'ratio' | 'ms' | 's' | 'By' | 'count' | 'burn' | string | null;

const TEMPLATE_UNITS: Record<string, ValueUnit> = {
  ErrorRate: 'ratio', DeliveryFailureRate: 'ratio', HostMemory: 'ratio', HostCpu: 'ratio', HostDisk: 'ratio',
  LatencyP95: 'ms',
  ThroughputAbsent: 'count', MediatorErrors: 'count', ConsumerFailures: 'count', IntegrationHealth: 'count',
  SloBurn: 'burn', HealthStalled: 'min',
};

/** The unit a rule template's threshold and values are in; MetricThreshold's is the metric's own (null when the catalog has none). */
export function templateUnit(template: string, metricUnit?: string | null): ValueUnit {
  if (template === 'MetricThreshold') return metricUnit ? metricUnit : null;
  return Object.prototype.hasOwnProperty.call(TEMPLATE_UNITS, template) ? TEMPLATE_UNITS[template] : null;
}

/** Three significant digits, no exponent: 49.910873 is "49.9", 1234.5 is "1,230", 0.00012345 is "0.000123". */
function significant(v: number): string {
  if (v === 0) return '0';   // also -0
  return v.toLocaleString('en-US', { maximumSignificantDigits: 3, maximumFractionDigits: 20 });
}

/** A number with its unit, the way a person reads it: "5 %", "1.00 s", "14.4×", "12,345", "3.5 charge/s". Missing or non-finite is '—'. */
export function formatValue(v: number | null | undefined, unit: ValueUnit): string {
  if (v === null || v === undefined || typeof v !== 'number' || !Number.isFinite(v)) return '—';
  switch (unit) {
    case 'ratio': return `${significant(v * 100)} %`;
    case 'ms': return formatDuration(v);
    case 's': return formatDuration(v * 1000);
    case 'By': return formatBytes(v);
    case 'count': return Number.isInteger(v) ? v.toLocaleString('en-US') : significant(v);
    case 'burn': return `${significant(v)}×`;
    case null: case undefined: case '': case '1': return significant(v);   // "1" is UCUM's dimensionless unit
    default: return `${significant(v)} ${unit.replace(/[{}]/g, '')}`;
  }
}

/** A .NET TimeSpan ("1.02:03:04", "00:02:00", "00:00:00.5000000") as a duration ("2 m 00 s"). Anything else, an ISO duration such as "P2M" included, is '—'. */
export function formatSpan(span: unknown): string {
  if (typeof span !== 'string') return '—';
  const m = /^(?:(\d+)\.)?(\d{1,2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?$/.exec(span.trim());
  if (!m) return '—';
  const seconds = Number(m[1] ?? 0) * 86_400 + Number(m[2]) * 3600 + Number(m[3]) * 60 + Number(m[4]) + (m[5] ? Number(`0.${m[5]}`) : 0);
  return formatDuration(seconds * 1000);
}

@Pipe({ name: 'jcValue' })
export class ValuePipe implements PipeTransform {
  transform(v: number | null | undefined, unit: ValueUnit) { return formatValue(v, unit); }
}

// ─── UX2: plain labels for units, templates and keys ───

/** A text without control characters (a bell, a NUL), which have no place in a label. */
function printable(text: string): string {
  return text.replace(/[\u0000-\u001f\u007f]/g, '');
}

const UNIT_NAMES: Record<string, string> = { By: 'B' };

/**
 * A UCUM unit as a person reads it. The braces of an annotation go: "{charge}/s" is "charge/s", and a lone "{request}" is "requests". "1" (UCUM's
 * dimensionless unit) is empty, "By/s" is "B/s". Markup is not interpreted: it comes back as text, with only its braces gone.
 */
export function formatUnit(unit: string | null | undefined): string {
  if (unit === null || unit === undefined) return '';
  const text = printable(String(unit)).trim();
  if (text === '' || text === '1') return '';
  const lone = /^\{([^{}]*)\}$/.exec(text);
  if (lone) return lone[1] === '' ? '' : lone[1].endsWith('s') ? lone[1] : `${lone[1]}s`;
  return text.split('/').map(part => (Object.hasOwn(UNIT_NAMES, part) ? UNIT_NAMES[part] : part.replace(/[{}]/g, ''))).join('/');
}

const TEMPLATE_LABELS: Record<string, string> = {
  ErrorRate: 'Error rate', LatencyP95: 'Latency (p95)', ThroughputAbsent: 'Traffic stopped', DeliveryFailureRate: 'Delivery failure rate',
  HostMemory: 'Host memory', HostCpu: 'Host CPU', HostDisk: 'Host disk', MediatorErrors: 'Mediator errors', ConsumerFailures: 'Consumer failures',
  MetricThreshold: 'Metric threshold', SloBurn: 'SLO burn rate', IntegrationHealth: 'Integration health',
  ServiceDown: 'Service down', ScrapeTargetDown: 'Scrape target down', HealthStalled: 'Platform health stalled',
};

/** A rule template's name for people ("ErrorRate" is "Error rate"); one this list doesn't know is {@link humanise}d. */
export function templateLabel(template: string): string {
  return Object.hasOwn(TEMPLATE_LABELS, template) ? TEMPLATE_LABELS[template] : humanise(template);
}

/**
 * A key as words: "recoveryThreshold" is "Recovery threshold", "p95Latency" "P95 latency", "uses_queue" "Uses queue". A run of capitals ("ABC", "HTTP") stays
 * as it is. Empty is '—'. Control characters are dropped and markup is left as text.
 */
export function humanise(key: string): string {
  const spaced = printable(String(key ?? ''))
    .replace(/[_\-\s]+/g, ' ')
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .replace(/([A-Z]+)([A-Z][a-z])/g, '$1 $2')
    .trim();
  if (spaced === '') return '—';
  const words = spaced.split(' ').map(w => (w.length > 1 && w === w.toUpperCase() && /[A-Z]/.test(w) ? w : w.toLowerCase()));
  return words.join(' ').replace(/^./u, c => c.toUpperCase());
}

/**
 * A subject key as people name it: `service:demo-shop/payments@production` is "demo-shop/payments · production"; another type keeps its type
 * ("host web-1 · production"). Text that isn't such a key is returned unchanged.
 */
export function subjectLabel(key: string | null | undefined): string {
  if (key === null || key === undefined) return '';
  const m = /^([a-z][a-z-]*):(.+?)(?:@([^@\s]+))?$/i.exec(key.trim());
  if (!m || /\s/.test(m[2])) return key;
  const [, type, name, environment] = m;
  const base = type.toLowerCase() === 'service' ? name : `${type.toLowerCase()} ${name}`;
  return environment ? `${base} · ${environment}` : base;
}

/** Text with the subject keys in it in words (`service:a/b@prod` is "a/b · prod"). Everything else, snake_case words a person typed included, is left exactly as it is. */
export function plainKeys(text: string | null | undefined): string {
  if (!text) return text ?? '';
  return text.replace(/\b(?:service|host|integration|resource):[^\s,;()]*[^\s,;().]/gi, key => subjectLabel(key));
}

/** The machine reason codes the health and correlation evaluators write: only these are turned into words. */
const REASON_CODES = new Set([
  'error_rate_high', 'error_rate_elevated', 'error_rate_ok', 'instance_quorum_unhealthy', 'no_telemetry_within_grace', 'no_active_instances',
  'insufficient_coverage', 'insufficient_evidence', 'services_unhealthy', 'memory_high', 'no_data',
]);

/** A code's words: its own phrase where the code's words are jargon (#218: "instance quorum" read oddly for a one-instance service), else the code with spaces. */
const REASON_PHRASES: Record<string, string> = { instance_quorum_unhealthy: 'too many unhealthy instances' };
function reasonWords(code: string): string { return REASON_PHRASES[code] ?? code.replace(/_/g, ' '); }

/** The explainer's own times (`since 2026-12-04 22:44 UTC`, always that shape) in the viewer's zone, like every other time on the page. */
function localTimes(text: string): string {
  return text.replace(/\b(\d{4}-\d{2}-\d{2}) (\d{2}:\d{2}) UTC\b/g, (_, day: string, clock: string) => formatTime(`${day}T${clock}:00Z`, 'minute'));
}

/** Server-written reason text: subject keys as {@link plainKeys}, times in the viewer's zone, and the known reason codes (`instance_quorum_unhealthy`) with spaces. Never for text a person typed. */
export function reasonText(text: string | null | undefined): string {
  return localTimes(plainKeys(text)).replace(/\b[a-z]+(?:_[a-z]+)+\b/g, code => (REASON_CODES.has(code) ? reasonWords(code) : code));
}

@Pipe({ name: 'jcSubject' })
export class SubjectPipe implements PipeTransform {
  transform(key: string | null | undefined) { return subjectLabel(key); }
}

@Pipe({ name: 'jcPlain' })
export class PlainTextPipe implements PipeTransform {
  transform(text: string | null | undefined) { return plainKeys(text); }
}

@Pipe({ name: 'jcReasonText' })
export class ReasonTextPipe implements PipeTransform {
  transform(text: string | null | undefined) { return reasonText(text); }
}
