import { ChangeDetectionStrategy, ChangeDetectorRef, Component, DestroyRef, ElementRef, Injector, afterNextRender, computed, inject, input, output, signal, viewChild } from '@angular/core';
import { JuiceCheckbox, JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceFieldError, JuiceButton, JuiceCard, JuiceSegment, JuiceSegmented } from '@juice-js/ui';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Observable } from 'rxjs';
import { ApiService } from '../core/api.service';
import { MetricInfo, PreviewSubject, Rule, RulePreview, SignalPack } from '../core/models';
import { OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE } from '../core/options';
import { InlineConfirm } from '../shared/confirm';
import { DurationInput, DurationUnit } from '../shared/duration-input';
import { FieldError, ruleFieldErrors } from '../shared/form-errors';
import { TimePipe, ValueUnit, formatDuration, formatValue, plural, templateLabel, templateUnit } from '../shared/format';

/** What a rule can be made from, in the order the picker shows them, and what each does. SloBurn is the platform's own, made for SLOs. */
export const TEMPLATES: Record<string, string> = {
  ErrorRate: 'Ratio of failed requests, 0 to 1. Fires above the threshold.',
  LatencyP95: 'Milliseconds at the 95th percentile. Fires above the threshold.',
  ThroughputAbsent: 'Requests in the window, for a service that had traffic. Fires at or below the threshold.',
  DeliveryFailureRate: 'Ratio of failed deliveries, 0 to 1. Fires above the threshold.',
  HostMemory: 'Ratio of host memory used, 0 to 1. Fires above the threshold.',
  HostCpu: 'Ratio of host CPU used, 0 to 1. Fires above the threshold.',
  HostDisk: 'Ratio of host disk space used, 0 to 1. Fires above the threshold.',
  MediatorErrors: 'Mediator errors in the window. Fires above the threshold.',
  ConsumerFailures: 'Failed consumer messages in the window. Fires above the threshold.',
  MetricThreshold: 'One metric, aggregated over the window, against a threshold. Fires above it, or below it.',
  SloBurn: "An SLO's burn rate over a long and a short window. Fires when both reach the rate; one alert per SLO.",
  IntegrationHealth: "An integration instance that has failed. The platform's own: one alert per instance, raised and resolved with its state.",
  ServiceDown: 'A service with no telemetry past its grace period (Offline). Set in the rules file.',
  ScrapeTargetDown: 'A scrape target whose up is 0 in the window. Set in the rules file.',
  HealthStalled: 'Minutes since health last completed an evaluation, for the deployment. Set in the rules file.',
};

const HOST_TEMPLATES = ['HostMemory', 'HostCpu', 'HostDisk'];
const AGGREGATIONS: Record<string, string[]> = {
  Gauge: ['Last', 'Avg', 'Max', 'Min'],
  Counter: ['Rate', 'Increase'],
  UpDownCounter: ['Last'],
  Histogram: ['P50', 'P90', 'P95', 'P99', 'Avg', 'Rate'],
};
const KINDS = Object.keys(AGGREGATIONS);
const MAX_FILTERS = 5, MAX_VALUES = 20, MAX_VALUE_LENGTH = 256;

/** A TimeSpan as the API writes it (`1.02:03:04`) in seconds. */
export function seconds(value: unknown): number {
  const match = /^(?:(\d+)\.)?(\d+):(\d+):(\d+)/.exec(String(value ?? ''));
  return match ? (+(match[1] ?? 0)) * 86400 + +match[2] * 3600 + +match[3] * 60 + +match[4] : 0;
}

export function span(total: number): string {
  const s = Math.max(0, Math.round(total || 0));
  const pad = (n: number) => String(n).padStart(2, '0');
  const days = Math.floor(s / 86400);
  return `${days ? `${days}.` : ''}${pad(Math.floor(s / 3600) % 24)}:${pad(Math.floor(s / 60) % 60)}:${pad(s % 60)}`;
}

const FIELD_ORDER = ['key', 'name', 'template', 'severity', 'host', 'service', 'environment', 'metricName', 'metricKind', 'aggregation', 'subject', 'comparison', 'filters', 'threshold', 'recoveryThreshold',
  'deviations', 'floor', 'history', 'minimumHistory', 'minimumSamples', 'schedule', 'window', 'forDuration', 'recoveryDuration', 'cooldown', 'enabled'];
/** The form's input name where it differs from the API's field name. */
const INPUT_NAME: Record<string, string> = { forDuration: 'for', recoveryDuration: 'recovery', filters: 'filterKey-0' };

interface FilterRow { key: string; op: 'Equals' | 'In'; values: string; }
interface RuleForm {
  key: string; name: string; template: string; severity: string; service: string; environment: string; host: string; threshold: number | null; recoveryThreshold: number | null;
  minimumSamples: number; scheduleSeconds: number | null; windowSeconds: number | null; forSeconds: number | null; recoverySeconds: number | null; cooldownSeconds: number | null; enabled: boolean;
  metricName: string; metricKind: string; aggregation: string; subject: string; comparison: string; filters: FilterRow[];
  /** A baseline rule (W-53): the threshold comes from its learned normal, not from threshold and recoveryThreshold. Floor null: the template's default. */
  baseline: boolean; deviations: number | null; seasonality: string; floor: number | null; history: number | null; minimumHistory: number | null;
}

/** The templates a baseline rule may use (core baselines §3.2). */
export const BASELINE_TEMPLATES = ['ErrorRate', 'LatencyP95', 'ThroughputAbsent', 'HostCpu', 'HostDisk', 'MetricThreshold'];

const NEW_RULE: RuleForm = {
  key: '', name: '', template: 'ErrorRate', severity: 'Warning', service: '', environment: '', host: '', threshold: null, recoveryThreshold: null,
  minimumSamples: 10, scheduleSeconds: 60, windowSeconds: 300, forSeconds: 120, recoverySeconds: 120, cooldownSeconds: 600, enabled: true,
  metricName: '', metricKind: '', aggregation: '', subject: 'Service', comparison: 'Above', filters: [],
  baseline: false, deviations: 3, seasonality: 'none', floor: null, history: 14, minimumHistory: 7,
};

/** The kind of a catalog metric: a gauge, a histogram, or a sum that says whether it only grows. A sum that doesn't say is left for the person to name. */
function kindOf(m: MetricInfo | undefined): string {
  if (!m) return '';
  const type = m.type.toLowerCase();
  if (type === 'gauge') return 'Gauge';
  if (type === 'histogram') return 'Histogram';
  if (type === 'sum') return m.monotonic === true ? 'Counter' : m.monotonic === false ? 'UpDownCounter' : '';
  return '';
}

/** A threshold source whose provider supplies the numbers: anything but none or "fixed" (which reads the rule's own). */
function givesNumbers(source: unknown): boolean {
  const p = (source as { provider?: string } | null | undefined)?.provider;
  return !!p && p !== 'fixed';
}

function formFrom(rule: Rule | null): RuleForm {
  if (!rule) return { ...NEW_RULE, filters: [] };
  const d = rule.definition;
  const m = (d['metric'] ?? {}) as Record<string, unknown>;
  const source = (d['thresholdSource'] ?? null) as { provider?: string; settings?: Record<string, unknown> } | null;
  const b = source?.provider === 'baseline' ? source.settings ?? {} : null;
  const filters = ((m['filters'] as { key?: string; op?: string; values?: string[] }[] | undefined) ?? []).map(x => {
    const op: 'Equals' | 'In' = x.op === 'In' ? 'In' : 'Equals';
    return { key: String(x.key ?? ''), op, values: op === 'In' ? (x.values ?? []).join(', ') : String(x.values?.[0] ?? '') };
  });
  return {
    key: rule.key, name: rule.name, template: rule.template, severity: rule.severity, service: String(d['service'] ?? ''), environment: String(d['environment'] ?? ''), host: String(d['host'] ?? ''),
    // A rule whose numbers come from a provider loads with empty ones: switching it to fixed starts there, and they are required then.
    threshold: givesNumbers(source) ? null : d['threshold'] as number, recoveryThreshold: givesNumbers(source) ? null : (d['recoveryThreshold'] as number | null) ?? null, minimumSamples: d['minimumSamples'] as number, scheduleSeconds: seconds(d['schedule']), windowSeconds: seconds(d['window']),
    forSeconds: seconds(d['forDuration']), recoverySeconds: seconds(d['recoveryDuration']), cooldownSeconds: seconds(d['cooldown']), enabled: rule.enabled,
    metricName: String(m['name'] ?? ''), metricKind: String(m['kind'] ?? ''), aggregation: String(m['aggregation'] ?? ''), subject: String(m['subject'] ?? 'Service'), comparison: String(m['comparison'] ?? 'Above'), filters,
    baseline: !!b, deviations: (b?.['deviations'] as number) ?? 3, seasonality: String(b?.['seasonality'] ?? 'none'), floor: (b?.['floor'] as number | undefined) ?? null,
    history: (b?.['history'] as number) ?? 14, minimumHistory: (b?.['minimumHistory'] as number) ?? 7,
  };
}

/** The values of a filter row: one for Equals (as typed), several for In (comma separated). */
function valuesOf(row: FilterRow): string[] {
  return row.op === 'In' ? row.values.split(',').map(v => v.trim()).filter(Boolean) : row.values.trim() ? [row.values.trim()] : [];
}

/** A step as a person says it: 15 min, 1 h. */
function stepText(step: string): string {
  const s = seconds(step);
  if (s >= 3600 && s % 3600 === 0) return `${s / 3600} h`;
  if (s >= 60 && s % 60 === 0) return `${s / 60} min`;
  return `${s} s`;
}

/**
 * The form of one rule: new, changed, or only viewed (a viewer or operator, a rule from the deployment's file, or one the platform made for an SLO),
 * and its 24-hour preview. Rules stay typed templates (D5): nothing here takes a query. Whether it may save is asked again at the moment of saving, so a
 * form left open across a role change cannot send.
 */
@Component({
  selector: 'jc-rule-editor',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceCheckbox, JuiceOption, JuiceSelect, JuiceInput, JuiceField, JuiceFieldError, JuiceButton, JuiceCard, JuiceSegmented, JuiceSegment, FormsModule, FieldError, TimePipe, DurationInput, InlineConfirm],
  host: { '(keydown.escape)': 'escape($event)' },
  template: `
    <section juiceCard class="jc-card" data-testid="rule-form">
      <h2>{{ title() }}</h2>
      @if (lock(); as why) {
        <p class="jc-muted" role="note" data-testid="rule-readonly">{{ why === 'config' ? 'From the rules file. Change it there.' : 'Made by the platform for a module. It changes with that module.' }}</p>
      } @else if (ro()) {
        <p class="jc-muted jc-small" role="note" data-testid="rule-role-note">You can look at this rule. Changing it takes an admin.</p>
      }
      @if (notInstalled()) {
        <p class="jc-muted" role="note" data-testid="rule-template-not-installed">Template not installed: nothing on this site runs {{ rule()?.template }}, so this rule is not evaluated and its open alerts are held as they are.</p>
      }
      <datalist id="jc-rule-metrics">@for (m of catalog(); track m.name) { <option [value]="m.name"></option> }</datalist>
      <form class="jc-form jc-form-grid" (ngSubmit)="save()">
        @if (!rule()) {
          <div class="jc-field"><juice-field label="Key"><input juiceInput name="key" [(ngModel)]="f.key" (ngModelChange)="touch('key')" [disabled]="ro()" required [attr.aria-invalid]="bad('key')" [attr.aria-describedby]="bad('key') ? 'err-key' : null"></juice-field><jc-field-error field="key" [messages]="msgs('key')" /></div>
        }
        <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Name"><input juiceInput name="name" [(ngModel)]="f.name" (ngModelChange)="touch('name')" [disabled]="ro()" required [attr.aria-invalid]="bad('name')" [attr.aria-describedby]="bad('name') ? 'err-name' : null"></juice-field><jc-field-error field="name" [messages]="msgs('name')" /></div>
        <div class="jc-field"><juice-field label="Template">
          <juice-select name="template" data-testid="rule-template" [attr.data-options]="templates().join(',')" [(ngModel)]="f.template" (ngModelChange)="touch('template')" [disabled]="ro()">@for (t of templates(); track t) { <juice-option [value]="t">{{ label(t) }}</juice-option> }</juice-select>
        @if (msgs('template').length) { <juice-field-error><jc-field-error field="template" [messages]="msgs('template')" /></juice-field-error> }</juice-field>
          @if (!rule()) { <p class="jc-muted jc-small" data-testid="rule-template-note">Service down, Scrape target down and Platform health stalled are set in the rules file; SLO burn and Integration health are the platform's own. None is made here.</p> }</div>
        <div class="jc-field"><juice-field class="jc-field-sm" label="Severity">
          <juice-select name="severity" data-testid="rule-severity" [(ngModel)]="f.severity" (ngModelChange)="touch('severity')" [disabled]="ro()"><juice-option value="Info">Info</juice-option><juice-option value="Warning">Warning</juice-option><juice-option value="Critical">Critical</juice-option></juice-select>
        @if (msgs('severity').length) { <juice-field-error><jc-field-error field="severity" [messages]="msgs('severity')" /></juice-field-error> }</juice-field></div>
        @if (metric()) {
          <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Metric"><input juiceInput name="metricName" list="jc-rule-metrics" autocomplete="off" data-testid="rule-metric" [(ngModel)]="f.metricName" (ngModelChange)="metricChanged()" [disabled]="ro()" [attr.aria-invalid]="bad('metricName')" [attr.aria-describedby]="bad('metricName') ? 'err-metricName' : null"></juice-field><jc-field-error field="metricName" [messages]="msgs('metricName')" />
            @if (f.metricName.trim() && catalogKind()) { <div class="jc-muted jc-small" data-testid="rule-kind">Kind: {{ catalogKind() }}, from what was reported in the last 24 hours.</div> }
            @else if (f.metricName.trim()) { <div class="jc-muted jc-small">Not reported in the last 24 hours: choose its kind.</div> }
          </div>
          @if (needsKind()) {
            <div class="jc-field"><juice-field class="jc-field-sm" label="Kind">
              <juice-select name="metricKind" data-testid="rule-metricKind" [(ngModel)]="f.metricKind" (ngModelChange)="kindChanged()" [disabled]="ro()">@for (k of kinds; track k) { <juice-option [value]="k">{{ k }}</juice-option> }</juice-select>
            @if (msgs('metricKind').length) { <juice-field-error><jc-field-error field="metricKind" [messages]="msgs('metricKind')" /></juice-field-error> }</juice-field></div>
          }
          <div class="jc-field"><juice-field class="jc-field-sm" label="Aggregation">
            <juice-select name="aggregation" data-testid="rule-aggregation" [attr.data-options]="aggregations().join(',')" [(ngModel)]="f.aggregation" (ngModelChange)="touch('aggregation')" [disabled]="ro()">@for (a of aggregations(); track a) { <juice-option [value]="a">{{ a }}</juice-option> }</juice-select>
          @if (msgs('aggregation').length) { <juice-field-error><jc-field-error field="aggregation" [messages]="msgs('aggregation')" /></juice-field-error> }</juice-field></div>
          <div class="jc-field"><juice-field class="jc-field-sm" label="Subject">
            <juice-select name="subject" data-testid="rule-subject" [(ngModel)]="f.subject" (ngModelChange)="touch('subject')" [disabled]="ro()"><juice-option value="Service">Service</juice-option><juice-option value="Host">Host</juice-option></juice-select>
          @if (msgs('subject').length) { <juice-field-error><jc-field-error field="subject" [messages]="msgs('subject')" /></juice-field-error> }</juice-field></div>
          <div class="jc-field"><juice-field class="jc-field-sm" label="Fires when">
            <juice-select name="comparison" data-testid="rule-comparison" [(ngModel)]="f.comparison" (ngModelChange)="touch('comparison')" [disabled]="ro()"><juice-option value="Above">Above</juice-option><juice-option value="Below">Below</juice-option></juice-select>
          @if (msgs('comparison').length) { <juice-field-error><jc-field-error field="comparison" [messages]="msgs('comparison')" /></juice-field-error> }</juice-field></div>
        }
        @if (hostScoped()) {
          <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Host (all if empty)"><input juiceInput name="host" [(ngModel)]="f.host" (ngModelChange)="touch('host')" [disabled]="ro()" [attr.aria-invalid]="bad('host')" [attr.aria-describedby]="bad('host') ? 'err-host' : null"></juice-field><jc-field-error field="host" [messages]="msgs('host')" /></div>
        } @else {
          <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Service (all if empty)"><input juiceInput name="service" [(ngModel)]="f.service" (ngModelChange)="touch('service')" [disabled]="ro()" [attr.aria-invalid]="bad('service')" [attr.aria-describedby]="bad('service') ? 'err-service' : null"></juice-field><jc-field-error field="service" [messages]="msgs('service')" /></div>
          <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" label="Environment (all if empty)"><input juiceInput name="environment" [(ngModel)]="f.environment" (ngModelChange)="touch('environment')" [disabled]="ro()" [attr.aria-invalid]="bad('environment')" [attr.aria-describedby]="bad('environment') ? 'err-environment' : null"></juice-field><jc-field-error field="environment" [messages]="msgs('environment')" /></div>
        }
        @if (metric()) {
          @for (row of f.filters; track row; let i = $index) {
            <div class="jc-field" [attr.data-testid]="'rule-filter-' + i" data-row><juice-field class="jc-field-sm" label="Attribute"><input juiceInput [name]="'filterKey-' + i" [attr.name]="'filterKey-' + i" [ngModelOptions]="{ standalone: true }" [(ngModel)]="row.key" (ngModelChange)="touch('filters')" [disabled]="ro()" [attr.aria-invalid]="bad('filters')" [attr.aria-describedby]="bad('filters') ? 'err-filters' : null"></juice-field></div>
            <div class="jc-field"><juice-field class="jc-field-sm" label="Match">
              <juice-select [attr.name]="'filterOp-' + i" [attr.data-testid]="'rule-filterOp-' + i" [ngModelOptions]="{ standalone: true }" [(ngModel)]="row.op" (ngModelChange)="touch('filters')" [disabled]="ro()"><juice-option value="Equals">Equals</juice-option><juice-option value="In">In</juice-option></juice-select>
            </juice-field></div>
            <div class="jc-field jc-field-wide"><juice-field class="jc-field-wide" [label]="row.op === 'In' ? 'Values, comma separated' : 'Value'"><input juiceInput [name]="'filterValues-' + i" [attr.name]="'filterValues-' + i" [ngModelOptions]="{ standalone: true }" [(ngModel)]="row.values" (ngModelChange)="touch('filters')" [disabled]="ro()" [attr.aria-invalid]="bad('filters')" [attr.aria-describedby]="bad('filters') ? 'err-filters' : null"></juice-field>
              @if (!ro()) { <button juiceButton variant="ghost" type="button" [attr.data-testid]="'rule-filter-remove-' + i" [attr.aria-label]="'Remove filter ' + (i + 1)" (click)="removeFilter(i)">Remove</button> }</div>
          }
          <div class="jc-form-actions jc-field-filters">
            @if (!ro()) { <button juiceButton variant="ghost" type="button" data-testid="rule-filter-add" (click)="addFilter()">Add attribute filter</button> }
            <jc-field-error field="filters" [messages]="msgs('filters')" />
          </div>
        }
        <p class="jc-muted jc-small jc-form-actions">{{ hint() }}</p>
        @if (offPack(); as pack) { <p class="jc-muted jc-small jc-form-actions" data-testid="rule-pack-off">{{ f.template }} reads the {{ pack }} signal pack, which this deployment has switched off: the rule can only be saved disabled.</p> }
        @if (baselineable() && !provider()) {
          <div class="jc-field jc-form-actions"><juice-segmented [value]="f.baseline ? 'baseline' : 'fixed'" (valueChange)="setBaseline($event === 'baseline')" [disabled]="ro()" aria-label="Threshold from" data-testid="rule-threshold-kind">
            <button juiceSegment value="fixed">Fixed</button><button juiceSegment value="baseline">{{ f.template === 'ThroughputAbsent' ? 'Drop below normal' : 'Baseline' }}</button></juice-segmented>
            @if (isBaseline()) { <p class="jc-muted jc-small" data-testid="rule-direction">Fires {{ firesBelow() ? 'below' : 'above' }} normal. Normal is learned from 5-minute values{{ f.seasonality === 'weekly' ? ', for each hour of the week in the deployment’s time zone' : '' }}.</p> }</div>
        }
        @if (isBaseline()) {
          <div class="jc-field"><juice-field class="jc-field-sm" label="Deviations" hint="How far from normal, in spreads, before the rule fires. Higher fires less often."><input juiceInput type="number" step="0.5" min="1" max="10" name="deviations" [(ngModel)]="f.deviations" (ngModelChange)="touch('deviations')" [disabled]="ro()" data-testid="rule-deviations"></juice-field><jc-field-error field="deviations" [messages]="msgs('deviations')" /></div>
          <div class="jc-field"><juice-field class="jc-field-sm" label="Seasonality"><juice-select name="seasonality" [(ngModel)]="f.seasonality" (ngModelChange)="touch('seasonality')" [disabled]="ro()" data-testid="rule-seasonality"><juice-option value="none">None</juice-option><juice-option value="weekly">Weekly</juice-option></juice-select></juice-field></div>
          <div class="jc-field"><juice-field class="jc-field-sm" [label]="f.template === 'ThroughputAbsent' ? 'Minimum normal traffic' : 'Floor'" [hint]="f.template === 'MetricThreshold' ? 'Required: the metric’s unit is unknown.' : 'Never fires at or below this. Blank: the template’s default.'"><input juiceInput type="number" step="any" min="0" name="floor" [(ngModel)]="f.floor" (ngModelChange)="touch('floor')" [disabled]="ro()" data-testid="rule-floor"></juice-field><jc-field-error field="floor" [messages]="msgs('floor')" /></div>
          <div class="jc-field"><juice-field class="jc-field-sm" label="History (days)" hint="Normal is learned from this many days; windows in which the rule fired are left out."><input juiceInput type="number" step="1" min="7" max="28" name="history" [(ngModel)]="f.history" (ngModelChange)="touch('history')" [disabled]="ro()" data-testid="rule-history"></juice-field><jc-field-error field="history" [messages]="msgs('history')" /></div>
          <div class="jc-field"><juice-field class="jc-field-sm" label="Minimum history (days)" hint="The rule stays silent until it has this much history."><input juiceInput type="number" step="1" min="1" name="minimumHistory" [(ngModel)]="f.minimumHistory" (ngModelChange)="touch('minimumHistory')" [disabled]="ro()" data-testid="rule-minimum-history"></juice-field><jc-field-error field="minimumHistory" [messages]="msgs('minimumHistory')" /></div>
          @if (!rule()) { <p class="jc-muted jc-small jc-form-actions" data-testid="rule-baseline-draft">Learning starts when the rule is saved.</p> }
        } @else {
        <div class="jc-field"><juice-field class="jc-field-sm" label="Threshold"><input juiceInput type="number" step="any" name="threshold" [(ngModel)]="f.threshold" (ngModelChange)="touch('threshold')" [disabled]="ro()" required [attr.aria-invalid]="bad('threshold')" [attr.aria-describedby]="bad('threshold') ? 'err-threshold' : null"></juice-field><jc-field-error field="threshold" [messages]="msgs('threshold')" />
          @if (unit()) { <div class="jc-muted jc-small" data-testid="rule-unit">Unit: {{ unit() }}</div> }</div>
        <div class="jc-field"><juice-field class="jc-field-sm" label="Recovery threshold"><input juiceInput type="number" step="any" name="recoveryThreshold" [(ngModel)]="f.recoveryThreshold" (ngModelChange)="touch('recoveryThreshold')" [disabled]="ro()" [attr.aria-invalid]="bad('recoveryThreshold')" [attr.aria-describedby]="bad('recoveryThreshold') ? 'err-recoveryThreshold' : null"></juice-field><jc-field-error field="recoveryThreshold" [messages]="msgs('recoveryThreshold')" /></div>
        @if (provider(); as p) {
          <div class="jc-muted jc-small jc-form-actions" role="status" data-testid="rule-threshold-source">
            @if (useFixed()) {
              Fixed thresholds after you save.
              @if (!ro()) { <button juiceButton variant="ghost" type="button" data-testid="rule-keep-source" (click)="setFixed(false)">Keep {{ p }}</button> }
            } @else {
              Thresholds come from <strong>{{ p }}</strong>.@if (!ro()) { The numbers here apply only if you switch to fixed thresholds.
              <jc-confirm #fixed [escape]="false" label="Use fixed thresholds" question="Use the fixed thresholds above instead? The provider's settings for this rule are removed when you save." confirmLabel="Use fixed" [keepLabel]="'Keep ' + p" testid="rule-use-fixed" (confirmed)="setFixed(true)" /> }
            }
          </div>
        }
        }
        <div class="jc-field"><juice-field class="jc-field-sm" label="Minimum samples"><input juiceInput type="number" name="minimumSamples" [(ngModel)]="f.minimumSamples" (ngModelChange)="touch('minimumSamples')" [disabled]="ro()" [attr.aria-invalid]="bad('minimumSamples')" [attr.aria-describedby]="bad('minimumSamples') ? 'err-minimumSamples' : null"></juice-field><jc-field-error field="minimumSamples" [messages]="msgs('minimumSamples')" /></div>
        <div class="jc-field"><jc-duration label="Every" name="schedule" testid="rule-duration-schedule" [units]="units" [(ngModel)]="f.scheduleSeconds" (ngModelChange)="touch('schedule')" [disabled]="ro()" [invalid]="!!bad('schedule')" [describedBy]="bad('schedule') ? 'err-schedule' : null" /><jc-field-error field="schedule" [messages]="msgs('schedule')" /><div class="jc-muted jc-small" data-testid="rule-readout-schedule">{{ readout(f.scheduleSeconds) }}</div></div>
        @if (isBaseline()) {
          <div class="jc-field" data-testid="rule-window-fixed"><span class="jc-small">Window</span><p class="jc-small">5 min <span class="jc-muted">(baselines compare 5-minute values)</span></p></div>
        } @else {
        <div class="jc-field"><jc-duration label="Window" name="window" testid="rule-duration-window" [units]="units" [(ngModel)]="f.windowSeconds" (ngModelChange)="touch('window')" [disabled]="ro()" [invalid]="!!bad('window')" [describedBy]="bad('window') ? 'err-window' : null" /><jc-field-error field="window" [messages]="msgs('window')" /><div class="jc-muted jc-small" data-testid="rule-readout-window">{{ readout(f.windowSeconds) }}</div></div>
        }
        <div class="jc-field"><jc-duration label="Fire after" name="for" testid="rule-duration-for" [units]="units" [(ngModel)]="f.forSeconds" (ngModelChange)="touch('forDuration')" [disabled]="ro()" [invalid]="!!bad('forDuration')" [describedBy]="bad('forDuration') ? 'err-forDuration' : null" /><jc-field-error field="forDuration" [messages]="msgs('forDuration')" /><div class="jc-muted jc-small" data-testid="rule-readout-for">{{ readout(f.forSeconds) }}</div></div>
        <div class="jc-field"><jc-duration label="Recover after" name="recovery" testid="rule-duration-recovery" [units]="units" [(ngModel)]="f.recoverySeconds" (ngModelChange)="touch('recoveryDuration')" [disabled]="ro()" [invalid]="!!bad('recoveryDuration')" [describedBy]="bad('recoveryDuration') ? 'err-recoveryDuration' : null" /><jc-field-error field="recoveryDuration" [messages]="msgs('recoveryDuration')" /><div class="jc-muted jc-small" data-testid="rule-readout-recovery">{{ readout(f.recoverySeconds) }}</div></div>
        <div class="jc-field"><jc-duration label="Cooldown" name="cooldown" testid="rule-duration-cooldown" [units]="units" [(ngModel)]="f.cooldownSeconds" (ngModelChange)="touch('cooldown')" [disabled]="ro()" [invalid]="!!bad('cooldown')" [describedBy]="bad('cooldown') ? 'err-cooldown' : null" /><jc-field-error field="cooldown" [messages]="msgs('cooldown')" /><div class="jc-muted jc-small" data-testid="rule-readout-cooldown">{{ readout(f.cooldownSeconds) }}</div></div>
        <div class="jc-field"><label class="jc-check" data-testid="rule-enabled"><input type="checkbox" juiceCheckbox name="enabled" [(ngModel)]="f.enabled" (ngModelChange)="touch('enabled')" [disabled]="ro()" [attr.aria-describedby]="bad('enabled') ? 'err-enabled' : null"> Enabled</label><jc-field-error field="enabled" [messages]="msgs('enabled')" /></div>
        @if (rule() && !ro()) { <p class="jc-muted jc-small jc-form-actions">Disabling this rule, or changing its template or scope, resolves its open alerts: nothing would be watching them any more.</p> }
        @if (summary()) { <p class="jc-error jc-small jc-form-actions" role="alert" data-testid="rule-error">{{ summary() }}</p> }
        <div class="jc-form-actions">
          @if (!ro()) { <button juiceButton variant="primary" type="submit" data-testid="rule-save" [disabled]="saving()">Save</button> }
          @if (canPreview()) { <button juiceButton type="button" data-testid="rule-preview" [disabled]="previewing()" (click)="preview()">{{ previewing() ? 'Previewing...' : 'Preview last 24 h' }}</button> }
          @if (changed() && !ro()) {
            <jc-confirm #discard [escape]="false" label="Cancel" question="Discard your changes?" confirmLabel="Discard" keepLabel="Keep editing" testid="rule-cancel" (confirmed)="closed.emit()" />
          } @else {
            <button juiceButton variant="ghost" type="button" data-testid="rule-cancel" (click)="closed.emit()">{{ ro() ? 'Close' : 'Cancel' }}</button>
          }
        </div>
        @if (result(); as r) {
          <div class="jc-preview" [class.jc-stale]="stale()">
            @if (stale()) { <p class="jc-error jc-small" role="status" data-testid="rule-preview-stale">The rule changed since this preview. Preview again to see what it would do now.</p> }
            <p data-testid="rule-preview-result">{{ summaryText(r) }}
              <span class="jc-muted jc-small">The rule is evaluated at those steps, so this is approximate.
                @if (!r.complete) { {{ r.cut ?? 'The preview was cut short.' }}. }
                @if (r.quiet) { Never observes: {{ r.quiet }}. }
                @if (r.subjectsTruncated) { Only the first 50 subjects are shown, the ones that would fire most. }</span></p>
            @if (!r.subjects.length) { <p class="jc-muted jc-small">No subject had data in the last 24 hours.</p> }
            <ol>
              @for (s of r.subjects; track s.subjectKey; let i = $index) {
                <li class="jc-preview-subject" [attr.data-testid]="'rule-preview-subject-' + i">
                  <strong>{{ s.subjectKey }}</strong><span class="jc-muted"> · {{ s.subjectType }}</span>:
                  would fire {{ s.wouldFire }}, open {{ s.wouldOpen }}, {{ s.breaches }} over the threshold, {{ s.noData }} without data@if (s.firstFiredAt) {, first at {{ s.firstFiredAt | jcTime }} }.
                  @if (s.last !== null) { <span class="jc-muted">Last {{ value(s.last, unitOf()) }}@if (s.min !== null) {, lowest {{ value(s.min, unitOf()) }}}@if (s.max !== null) {, highest {{ value(s.max, unitOf()) }}}.</span> }
                  @for (d of detail(s); track d[0]) { <span class="jc-muted"> {{ d[0] }} {{ d[1] }}.</span> }
                  <div class="jc-strip" role="img" [attr.aria-label]="s.breaches + ' of ' + s.points.length + ' points over the threshold'">@for (p of s.points; track p.at) { <i [class]="'jc-pv-' + p.condition.toLowerCase()" [attr.title]="(p.at | jcTime) + ': ' + (p.value === null ? 'no data' : value(p.value, unitOf())) + ', ' + p.condition"></i> }</div>
                </li>
              }
            </ol>
          </div>
        }
      </form>
    </section>`,
})
export class RuleEditor {
  private readonly api = inject(ApiService);
  private readonly host = inject(ElementRef<HTMLElement>);
  private readonly destroyRef = inject(DestroyRef);
  private readonly canAdmin = inject(OBSERVABILITY_CAN_ADMIN);
  private readonly canOperate = inject(OBSERVABILITY_CAN_OPERATE);
  private readonly injector = inject(Injector);
  private readonly cdr = inject(ChangeDetectorRef);
  private readonly discard = viewChild('discard', { read: InlineConfirm });
  private readonly useFixedAsk = viewChild('fixed', { read: InlineConfirm });
  /** The units a duration field offers. */
  protected readonly units: readonly DurationUnit[] = ['s', 'min', 'h', 'd'];

  /** The rule being changed or viewed; none for a new one. */
  readonly rule = input<Rule | null>(null);
  /** The templates the picker offers. */
  readonly templates = input<string[]>([]);
  readonly packs = input<SignalPack[]>([]);
  readonly saved = output<void>();
  readonly closed = output<void>();

  protected readonly kinds = KINDS;
  protected readonly f: RuleForm = { ...NEW_RULE, filters: [] };
  protected readonly saving = signal(false);
  protected readonly previewing = signal(false);
  /** One sentence about the whole save or preview (refused, stale, busy, unreachable, or a path no field here has), and the messages each field shows under itself. */
  protected readonly summary = signal('');
  protected readonly fieldMessages = signal<Record<string, string[]>>({});
  protected readonly result = signal<RulePreview | null>(null);
  private readonly edits = signal(0);
  private readonly resultEdits = signal(0);
  protected readonly stale = computed(() => this.result() !== null && this.resultEdits() !== this.edits());
  protected readonly catalog = signal<MetricInfo[]>([]);
  private readonly roles = signal({ admin: false, operate: false });
  /** Whether the person has changed anything since the form opened: Esc and Cancel then ask before they drop it. */
  protected readonly changed = signal(false);
  /** The person chose fixed thresholds over the loaded rule's threshold source. */
  protected readonly useFixed = signal(false);
  /** The provider id of the loaded rule's threshold source, as stored. */
  protected readonly provider = computed(() => {
    const p = (this.rule()?.definition['thresholdSource'] as { provider?: string } | undefined)?.provider ?? '';
    return p === 'baseline' ? '' : p;
  });
  protected setFixed(value: boolean) {
    this.useFixed.set(value);
    this.changed.set(true);
    this.edits.update(n => n + 1);
    // The control that was used is replaced: focus goes to the one that took its place.
    afterNextRender(() => (this.host.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="${value ? 'rule-keep-source' : 'rule-use-fixed'}"]`)?.focus(), { injector: this.injector });
  }

  /** Why the rule can't be changed by anyone: it comes from the deployment's file, or the platform made it. */
  protected readonly lock = computed(() => { const r = this.rule(); return r && r.managedBy !== 'api' ? (r.managedBy === 'platform' ? 'platform' : 'config') : null; });
  /** Whether this form only shows: a locked rule, or a person who is not an admin. */
  protected readonly ro = computed(() => this.lock() !== null || !this.roles().admin);
  /** The rule's template has no module or registry entry on this site (the API's `templateInstalled`): it is never evaluated, so there is nothing to preview. */
  protected readonly notInstalled = computed(() => this.rule()?.templateInstalled === false);
  protected readonly canPreview = computed(() => this.roles().operate && this.lock() !== 'platform' && !this.notInstalled());
  protected readonly title = computed(() => { const r = this.rule(); return !r ? 'New rule' : `${this.ro() ? 'View' : 'Change'} ${r.key}`; });
  protected readonly metric = computed(() => { this.edits(); return this.f.template === 'MetricThreshold'; });
  private readonly byName = computed(() => new Map(this.catalog().map(m => [m.name, m])));

  constructor() {
    this.refresh();
    // The form opens with focus inside it, so Esc reaches it; closing hands focus back to what opened it (the page does that).
    // Read-only goes by ro(): ngModel disables the fields a tick after this render, so they still look enabled here.
    afterNextRender(() => {
      const root = this.host.nativeElement as HTMLElement;
      const field = this.ro() ? null : root.querySelector<HTMLElement>('input[name="key"]:not([disabled]), input[name="name"]:not([disabled])');
      (field ?? root.querySelector<HTMLElement>('[data-testid="rule-cancel"]'))?.focus();
    }, { injector: this.injector });
    this.api.metrics({ from: new Date(Date.now() - 86_400_000).toISOString(), to: new Date().toISOString() }).pipe(takeUntilDestroyed(this.destroyRef))
      .subscribe({ next: page => { this.catalog.set(page.items ?? []); this.catalogArrived(); }, error: () => this.catalog.set([]) });
  }

  ngOnInit() { Object.assign(this.f, formFrom(this.rule())); this.edits.update(n => n + 1); }

  private refresh() { this.roles.set({ admin: !!this.canAdmin(), operate: !!this.canOperate() }); }

  protected label(template: string): string { return templateLabel(template); }
  protected hint(): string { this.edits(); return TEMPLATES[this.f.template] ?? ''; }
  /** Whether the template may take its threshold from a learned baseline. */
  protected baselineable(): boolean { this.edits(); return BASELINE_TEMPLATES.includes(this.f.template); }
  /** A baseline rule's direction is its template's (W-23): a drop for ThroughputAbsent, the comparison for MetricThreshold, else above. */
  protected firesBelow(): boolean { this.edits(); return this.f.template === 'ThroughputAbsent' || (this.f.template === 'MetricThreshold' && this.f.comparison === 'Below'); }
  protected isBaseline(): boolean { return this.f.baseline && this.baselineable(); }
  protected setBaseline(on: boolean) { this.f.baseline = on; this.touch('threshold'); }
  protected hostScoped(): boolean { this.edits(); return HOST_TEMPLATES.includes(this.f.template) || (this.f.template === 'MetricThreshold' && this.f.subject === 'Host'); }
  protected offPack(): string | null { this.edits(); return this.packs().find(p => !p.enabled && p.ruleTemplates.includes(this.f.template))?.name ?? null; }

  /** What was reported as the metric, when it did in the last 24 hours. */
  protected catalogKind(): string { this.edits(); return kindOf(this.byName().get(this.f.metricName.trim())); }
  protected needsKind(): boolean { this.edits(); return !!this.f.metricName.trim() && !this.catalogKind(); }
  private kind(): string { return this.catalogKind() || this.f.metricKind; }
  protected aggregations(): string[] { this.edits(); return AGGREGATIONS[this.kind()] ?? []; }
  protected unit(): string { this.edits(); return this.f.template === 'MetricThreshold' ? this.byName().get(this.f.metricName.trim())?.unit ?? '' : ''; }

  protected metricChanged() {
    // A kind the catalog gave belongs to that metric only: another name starts with none, unless the person chose one.
    if (this.catalogKind()) { this.f.metricKind = this.catalogKind(); this.kindFromCatalog = true; }
    else if (this.kindFromCatalog) { this.f.metricKind = ''; this.kindFromCatalog = false; }
    this.fitAggregation();
    this.touch('metricName');
    this.clear('metricKind');
  }
  private kindFromCatalog = false;
  /** The catalog came after the form opened: a kind it gives is taken, and the aggregation is made to fit it. */
  private catalogArrived() {
    const kind = this.catalogKind();
    if (!this.f.metricName.trim() || !kind || kind === this.f.metricKind) return;
    this.f.metricKind = kind;
    this.kindFromCatalog = true;
    this.fitAggregation();
    this.edits.update(n => n + 1);
  }
  protected kindChanged() { this.kindFromCatalog = false; this.fitAggregation(); this.touch('metricKind'); }
  private fitAggregation() {
    const fits = AGGREGATIONS[this.kind()] ?? [];
    if (!fits.includes(this.f.aggregation)) this.f.aggregation = fits[0] ?? '';
  }

  protected addFilter() {
    if (this.f.filters.length >= MAX_FILTERS) { this.setMessages({ ...this.fieldMessages(), filters: [`Filters: at most ${MAX_FILTERS}.`] }); return; }
    this.f.filters.push({ key: '', op: 'Equals', values: '' });
    this.touch('filters');
  }
  protected removeFilter(i: number) { this.f.filters.splice(i, 1); this.touch('filters'); }

  protected msgs(field: string): string[] { return this.fieldMessages()[field] ?? []; }
  protected bad(field: string): 'true' | null { return this.msgs(field).length ? 'true' : null; }
  private setMessages(m: Record<string, string[]>) { this.fieldMessages.set(m); }
  private clear(field: string) {
    if (!this.fieldMessages()[field]) return;
    const { [field]: _, ...rest } = this.fieldMessages();
    this.fieldMessages.set(rest);
  }
  /** An edit: takes its own message away, leaves the others, and makes a shown preview stale. */
  protected touch(field: string) { this.clear(field); this.changed.set(true); this.edits.update(n => n + 1); }

  /**
   * Esc: a form nothing was typed in, or only viewed, closes. One with changes asks first (Discard or Keep editing), and Esc again keeps editing. An open select or
   * list closes itself first: its own Esc is not this one.
   */
  protected escape(event: Event) {
    const target = event.target as HTMLElement | null;
    if (event.defaultPrevented || target?.closest('[aria-expanded="true"]')) return;
    const fixed = this.useFixedAsk();
    if (fixed?.isOpen()) { fixed.dismiss(); event.preventDefault(); return; }
    // A key pressed right after typing can arrive before the question is rendered: render now, so it is there to ask.
    if (this.changed() && !this.ro() && !this.discard()) this.cdr.detectChanges();
    const confirm = this.discard();
    if (confirm?.isOpen()) {
      confirm.dismiss();
      // dismiss() hands focus to the question's trigger; this runs after it and takes focus on to the form's first field, where Esc was meant to return.
      afterNextRender(() => (this.host.nativeElement as HTMLElement).querySelector<HTMLElement>('input:not([disabled])')?.focus(), { injector: this.injector });
    } else if (this.ro() || !this.changed() || !confirm) this.closed.emit();
    else confirm.ask();
    event.preventDefault();
  }
  private reset() { this.summary.set(''); this.fieldMessages.set({}); }

  /** The fields the open form shows: a message for any other never reaches the person unless it goes to the sentence. */
  private shown(): Set<string> {
    const s = new Set(['name', 'template', 'severity', 'threshold', 'recoveryThreshold', 'minimumSamples', 'schedule', 'window', 'forDuration', 'recoveryDuration', 'cooldown', 'enabled']);
    if (!this.rule()) s.add('key');
    for (const k of this.hostScoped() ? ['host'] : ['service', 'environment']) s.add(k);
    if (this.f.template === 'MetricThreshold') for (const k of ['metricName', 'aggregation', 'subject', 'comparison', 'filters']) s.add(k);
    if (this.needsKind()) s.add('metricKind');
    if (this.isBaseline()) for (const k of ['deviations', 'floor', 'history', 'minimumHistory']) s.add(k);
    return s;
  }
  private mark(fields: Record<string, string[]>, summary: string) {
    const shown = this.shown();
    const placed: Record<string, string[]> = {};
    const lost: string[] = [];
    for (const [k, v] of Object.entries(fields)) { if (shown.has(k)) placed[k] = v; else lost.push(...v); }
    this.fieldMessages.set(placed);
    this.summary.set([summary, ...lost].filter(Boolean).join(' '));
    // In the order the form shows them, so a select is found as well as an input.
    const first = FIELD_ORDER.find(k => placed[k]);
    if (first) setTimeout(() => {
      const el = (this.host.nativeElement as HTMLElement).querySelector<HTMLElement>(`[name="${INPUT_NAME[first] ?? first}"]`);
      // A juice-select carries the name on its host; the focusable control is its combobox.
      (el?.matches('juice-select') ? el.querySelector<HTMLElement>('[role="combobox"]') : el)?.focus();
    });
  }

  /** Every field the rule needs, at once, so the person fixes them in one go. A preview needs no key or name: the API fills them. */
  private invalid(forPreview: boolean): Record<string, string[]> {
    const f = this.f;
    const out: Record<string, string[]> = {};
    if (!forPreview && !this.rule() && !f.key?.trim()) out['key'] = ['Key: enter a key.'];
    if (!forPreview && !f.name?.trim()) out['name'] = ['Name: enter a name.'];
    if (!givesNumbers(this.body()['thresholdSource']) && (f.threshold === null || f.threshold === undefined || !Number.isFinite(Number(f.threshold)))) out['threshold'] = ['Threshold: enter a number.'];
    if (this.isBaseline()) {
      const whole = (v: number | null, lo: number, hi: number) => v !== null && Number.isInteger(Number(v)) && Number(v) >= lo && Number(v) <= hi;
      if (f.deviations === null || !(Number(f.deviations) >= 1 && Number(f.deviations) <= 10)) out['deviations'] = ['Deviations: from 1 to 10.'];
      if (!whole(f.history, 7, 28)) out['history'] = ['History: 7 to 28 days.'];
      if (!whole(f.minimumHistory, 1, Number(f.history ?? 28))) out['minimumHistory'] = ['Minimum history: 1 day up to the history.'];
      if (f.floor !== null && !(Number(f.floor) >= 0)) out['floor'] = ['Floor: 0 or more, or blank for the template’s default.'];
      if (f.floor === null && f.template === 'MetricThreshold') out['floor'] = ['Floor: a metric’s unit is unknown, so its baseline rule needs one.'];
    }
    // A duration field that is empty or not a number sends nothing (it would read as 0 s): the person says how long.
    for (const [field, label, v] of [['schedule', 'Every', f.scheduleSeconds], ['window', 'Window', f.windowSeconds], ['forDuration', 'Fire after', f.forSeconds],
      ['recoveryDuration', 'Recover after', f.recoverySeconds], ['cooldown', 'Cooldown', f.cooldownSeconds]] as const) {
      if (v === null || v === undefined) out[field] = [`${label}: enter how long.`];
    }
    if (f.template !== 'MetricThreshold') return out;
    if (!f.metricName.trim()) out['metricName'] = ['Metric: enter a metric name.'];
    else if (!this.kind()) out['metricKind'] = ['Kind: choose one, this metric was not reported in the last 24 hours.'];
    else if (!f.aggregation) out['aggregation'] = ['Aggregation: choose one.'];
    const filters: string[] = [];
    if (f.filters.length > MAX_FILTERS) filters.push(`Filters: at most ${MAX_FILTERS}.`);
    const seen = new Set<string>();
    for (const row of f.filters) {
      const key = row.key.trim();
      const named = `Filters ${key.slice(0, 40)}`.trim();
      const values = valuesOf(row);
      if (!key) filters.push('Filters: each filter needs an attribute.');
      else if (seen.has(key)) filters.push(`${named}: used more than once.`);
      seen.add(key);
      if (row.op === 'Equals' && values.length !== 1) filters.push(`${named}: Equals takes one value.`);
      if (row.op === 'In' && (values.length < 1 || values.length > MAX_VALUES)) filters.push(`${named}: In takes 1 to ${MAX_VALUES} values.`);
      if (values.some(v => v.length > MAX_VALUE_LENGTH)) filters.push(`${named}: each value is at most ${MAX_VALUE_LENGTH} characters.`);
    }
    if (filters.length) out['filters'] = filters;
    return out;
  }

  /** The typed body: the same for a save and a preview. */
  private body() {
    const f = this.f;
    const host = this.hostScoped();
    const body: Record<string, unknown> = {
      key: f.key, name: f.name, template: f.template, severity: f.severity, service: host ? '' : f.service.trim(), environment: host ? '' : f.environment.trim().toLowerCase(), host: host ? f.host.trim() : '',
      threshold: f.threshold, recoveryThreshold: f.recoveryThreshold, minimumSamples: f.minimumSamples, schedule: span(f.scheduleSeconds ?? 0), window: span(f.windowSeconds ?? 0), forDuration: span(f.forSeconds ?? 0),
      recoveryDuration: span(f.recoverySeconds ?? 0), cooldown: span(f.cooldownSeconds ?? 0), enabled: f.enabled,
    };
    // A threshold source round-trips as loaded; only "Use fixed thresholds" sends null (a PUT without one keeps the stored one all the same).
    // A core baseline rule's comes from the form, and switching it to Fixed sends null for the same reason.
    const source = this.rule()?.definition['thresholdSource'] as { provider?: string } | undefined;
    if (this.useFixed() || (source?.provider === 'baseline' && !this.isBaseline())) body['thresholdSource'] = null;
    else if (source && source.provider !== 'baseline') body['thresholdSource'] = source;
    if (this.isBaseline()) {
      // A baseline rule compares 5-minute values; its settings carry no floor when it is left to the template's default.
      body['window'] = span(300);
      body['thresholdSource'] = { provider: 'baseline', settings: { deviations: f.deviations, seasonality: f.seasonality, history: f.history, minimumHistory: f.minimumHistory,
        ...(f.floor === null ? {} : { floor: f.floor }) } };
    }
    // When a provider gives the numbers, the rule carries none.
    if (givesNumbers(body['thresholdSource'])) { delete body['threshold']; delete body['recoveryThreshold']; }
    if (f.template === 'MetricThreshold') {
      body['metric'] = {
        name: f.metricName.trim(), kind: this.kind(), aggregation: f.aggregation, filters: f.filters.map(r => ({ key: r.key.trim(), op: r.op, values: valuesOf(r) })),
        subject: f.subject, comparison: f.comparison,
      };
    }
    return body;
  }

  private retry(e: { headers?: { get?: (name: string) => string | null } }): string {
    const n = Math.ceil(Number(e.headers?.get?.('Retry-After')));
    return n > 0 ? `Try again in ${n} ${plural(n, 'second')}.` : 'Try again in a moment.';
  }

  /** A failed save or preview: one sentence for a refusal of the whole thing, a message under each field the API names. */
  private fail(e: unknown, preview: boolean) {
    const err = e as { status?: number; headers?: { get?: (name: string) => string | null } };
    if (preview && (err?.status === 429 || err?.status === 503)) {
      this.mark({}, `${err.status === 429 ? 'Too many previews just now.' : 'The preview is busy or unavailable.'} ${this.retry(err)}`);
    } else if (!preview && err?.status === 412) {
      this.mark({}, 'This rule was changed by someone else after you opened it. Cancel and open it again to see the current version; your draft stays here until you do.');
    } else {
      const r = ruleFieldErrors(e);
      this.mark(r.fields, r.rest);
    }
  }

  protected save() {
    this.refresh();
    // Asked again here: a form left open across a role change, or a rule that is not this deployment's to change, never sends.
    if (this.saving() || this.ro()) return;
    const local = this.invalid(false);
    if (Object.keys(local).length) { this.mark(local, ''); return; }
    const editing = this.rule();
    const body = this.body();
    const request: Observable<Rule> = editing ? this.api.updateRule(editing.key, body, editing.etag) : this.api.createRule(body);
    this.saving.set(true);
    this.reset();
    request.pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: () => { this.saving.set(false); this.saved.emit(); },
      error: e => { this.saving.set(false); this.fail(e, false); },
    });
  }

  protected preview() {
    this.refresh();
    if (this.previewing() || !this.canPreview()) return;
    const local = this.invalid(true);
    if (Object.keys(local).length) { this.mark(local, ''); return; }
    const sent = this.edits();
    const template = this.f.template;
    this.previewing.set(true);
    this.reset();
    this.api.previewRule(this.body()).pipe(takeUntilDestroyed(this.destroyRef)).subscribe({
      next: r => { this.previewing.set(false); this.resultTemplate = template; this.result.set(r); this.resultEdits.set(sent); },
      error: e => { this.previewing.set(false); this.fail(e, true); },
    });
  }

  protected summaryText(r: RulePreview): string {
    const fired = r.subjects.reduce((n, s) => n + s.wouldFire, 0);
    const on = r.subjects.filter(s => s.wouldFire > 0).length;
    const step = `sampled every ${stepText(r.step)}`;
    return (fired > 0 ? `Would have fired ${fired} ${plural(fired, 'time')} on ${on} ${plural(on, 'subject')}, ${step}.` : `Would not have fired in the last 24 hours, ${step}.`);
  }
  protected detail(s: PreviewSubject): [string, string][] { return Object.entries(s.lastDetail ?? {}).filter(([k]) => k.toLowerCase() !== 'unit'); }
  /** A preview value with its unit once: a ratio as a percentage, bytes and durations humanised, other units after the number. */
  protected value(v: number, unit: ValueUnit): string { return formatValue(v, unit); }
  /** The unit of the shown preview: its template's (a ratio, milliseconds, a count) or, for MetricThreshold and any unknown template, the metric's own. */
  protected unitOf(): ValueUnit {
    const r = this.result();
    return r ? templateUnit(this.resultTemplate, r.unit) ?? r.unit : null;
  }
  private resultTemplate = '';
  /** A seconds field in words ("2 m 00 s"), beside it; an empty or invalid field has none. */
  protected readout(seconds: number | null | undefined): string {
    this.edits();
    if (typeof seconds !== 'number' || !Number.isFinite(seconds)) return '';
    return seconds === 0 ? '0 s' : formatDuration(seconds * 1000);
  }
}
