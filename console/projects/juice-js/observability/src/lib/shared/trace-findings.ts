import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, ElementRef, afterRenderEffect, computed, input, output, viewChild } from '@angular/core';
import { JuiceIcon } from '@juice-js/icons';
import { JuiceCard } from '@juice-js/ui';
import { Span, TraceFinding, TraceFindings } from '../core/models';
import { formatDuration, TimeText } from './format';
import { OBSERVABILITY_ICON_PROVIDERS } from './icons';

const Severity = { error: 'Error', warning: 'Warning', info: 'Info' } as const;

/**
 * The Findings card on top of a trace (#267, Layer 1): a line of what the request got, then what the API's rules found, errors and
 * warnings first and the details collapsed. Each finding's evidence selects its span or shows its log line.
 */
@Component({
  selector: 'jc-trace-findings',
  imports: [JuiceCard, JuiceIcon, NgTemplateOutlet, TimeText],
  providers: OBSERVABILITY_ICON_PROVIDERS,
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `
    <section #card juiceCard class="jc-card jc-findings" aria-labelledby="jc-findings-title" tabindex="0" data-testid="trace-findings" data-juice-scroll="y">
      <h2 id="jc-findings-title">Findings</h2>
      <p class="jc-findings-summary" data-testid="findings-summary">{{ summary() }}</p>
      @if (problems().length) {
        <ul class="jc-findings-list">@for (f of problems(); track $index) { <ng-container *ngTemplateOutlet="item; context: { $implicit: f }" /> }</ul>
      } @else { <p class="jc-muted" data-testid="findings-none">No problems found.</p> }
      @if (details().length) {
        <details class="jc-findings-details"><summary>Details ({{ details().length }})</summary>
          <ul class="jc-findings-list">@for (f of details(); track $index) { <ng-container *ngTemplateOutlet="item; context: { $implicit: f }" /> }</ul>
        </details>
      }
    </section>
    <ng-template #item let-f>
      <li class="jc-finding" [class]="'jc-finding-' + f.severity" data-testid="finding" [attr.data-kind]="f.kind">
        <juice-icon [name]="f.severity" aria-hidden="true" /><strong>{{ severity(f) }}</strong>
        <span class="jc-finding-text">{{ f.text }}</span>
        @for (e of evidence(f); track $index) {
          @if ('span' in e) {
            <button type="button" class="jc-chip" data-testid="finding-span" (click)="span.emit(e.span)">{{ spanName(e.span) }}</button>
          } @else {
            <button type="button" class="jc-chip" data-testid="finding-log" (click)="log.emit(e.log)">log <jc-time [at]="e.log.timestamp" precision="millisecond" /></button>
          }
        }
      </li>
    </ng-template>`,
})
export class TraceFindingsPanel {
  readonly findings = input.required<TraceFindings>();
  /** The trace's spans, to name a span chip. */
  readonly spans = input<Span[]>([]);
  /** The root as the page shows it, when it differs from the stored one (a transport's folded delivery span gives way to its process span):
   *  its name, status and duration replace the stored root's, and the stored route's usual duration no longer applies. */
  readonly root = input<{ name: string; status: string; durationMs: number } | null>(null);
  readonly span = output<string>();
  readonly log = output<{ timestamp: string; spanId: string | null }>();

  private readonly card = viewChild.required<ElementRef<HTMLElement>>('card');

  constructor() {
    // The least height the trace page shrinks the card to: down to the end of the first finding, its evidence included (or of all there is,
    // with no problem found), so the card never opens on half a finding. Measured again when its width changes the wrapping (#442).
    afterRenderEffect(onCleanup => {
      this.findings();
      const card = this.card().nativeElement;
      const fit = () => {
        const last = floorEnd(card);
        if (!last) return;
        const style = getComputedStyle(card);
        const end = last.getBoundingClientRect().bottom - card.getBoundingClientRect().top + card.scrollTop
          + parseFloat(style.paddingBottom) + parseFloat(style.borderBottomWidth);
        card.style.setProperty('--jc-findings-first', `${Math.ceil(end)}px`);
      };
      fit();
      if (typeof ResizeObserver === 'undefined') return;
      let width = card.clientWidth;
      const resized = new ResizeObserver(() => { if (card.clientWidth !== width) { width = card.clientWidth; fit(); } });
      resized.observe(card);
      onCleanup(() => resized.disconnect());
    });
  }

  protected severity(f: TraceFinding) { return Severity[f.severity]; }
  /** Errors and warnings; and why a trace has no spans, which is the whole story then. */
  private shown(f: TraceFinding) { return f.severity !== 'info' || f.kind === 'not-sampled' || f.kind === 'spans-missing'; }
  protected readonly problems = computed(() => this.findings().findings.filter(f => this.shown(f)));
  protected readonly details = computed(() => this.findings().findings.filter(f => !this.shown(f)));
  protected evidence(f: TraceFinding) { return f.evidence; }
  private readonly names = computed(() => new Map(this.spans().map(s => [s.spanId, s.name])));
  protected spanName(id: string) { return this.names().get(id) ?? `span ${id.slice(0, 8)}`; }

  /** "shop-web GET /orders · 200 · 18.8 s (usual 63 ms for this route) · 125 spans in 3 services" */
  protected readonly summary = computed(() => {
    const r = this.root(), stored = this.findings().summary;
    const s = r ? { ...stored, rootName: r.name, status: r.status, durationMs: r.durationMs, usualMs: null } : stored;
    const plural = (n: number, one: string) => `${n} ${n === 1 ? one : one + 's'}`;
    const parts = [[s.rootService, s.rootName].filter(Boolean).join(' ')];
    if (s.status) parts.push(s.status);
    if (s.durationMs !== null) {
      const usual = s.usualMs === null ? '' : ` (usual ${formatDuration(s.usualMs)} ${s.usualScope === 'all-routes' ? 'across routes' : 'for this route'})`;
      parts.push(formatDuration(s.durationMs) + usual);
    }
    parts.push(s.spans ? `${plural(s.spans, 'span')} in ${plural(s.services, 'service')}` : 'No spans');
    if (s.logs) parts.push(plural(s.logs, 'log line'));
    return parts.filter(Boolean).join(' · ');
  });
}

/**
 * Where the card's least height ends: its first problem, or all there is with none. A lone problem takes the "Details (n)" line below it
 * too, which would otherwise show cut in half through the card's padding (#459); with more problems the next one scrolls under the edge shadow.
 */
export function floorEnd(card: Element): Element | null {
  const problems = card.querySelectorAll(':scope > .jc-findings-list > .jc-finding');
  if (problems.length === 1) return card.querySelector(':scope > .jc-findings-details > summary') ?? problems[0];
  return problems[0] ?? card.lastElementChild;
}
