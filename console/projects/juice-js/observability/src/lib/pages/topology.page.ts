import { LinkPipe, ObservabilityLinks } from '../core/options';
import { JuiceButton, JuiceProgress, JuiceCard } from '@juice-js/ui';
import {
  ChangeDetectionStrategy, Component, ElementRef, OnDestroy, afterNextRender, computed, effect, inject, input, untracked, viewChild,
} from '@angular/core';
import { apiResource } from '../shared/resource';
import { Router, RouterLink } from '@angular/router';
import type { Core, StylesheetJson } from 'cytoscape';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { Topology } from '../core/models';
import { DurationPipe, PercentPipe, TimeText, humanise } from '../shared/format';
import { ConfidenceBadge, ContextBar, HealthBadge, consoleFont } from '../shared/ui';
import { LoadError } from '../shared/load-error';
import { loadErrorText } from '../shared/telemetry';
import { themeColor } from '../shared/theme';
import { layeredPositions, segmentsOf } from '../shared/layered-layout';
import { ThemeService } from '@juice-js/ui/theme';

/** A service's health → its --jc-* colour from the app's theme (observability.colors). */
const HEALTH_TOKENS: Record<string, string> = {
  Healthy: 'ok', Degraded: 'warn', Unhealthy: 'bad', Critical: 'crit', Offline: 'off', Unknown: 'none',
};

/**
 * The cytoscape elements of the edges integration plugins reported (integration core I2), apart from the trace edges: an edge whose endpoint
 * isn't a node is left out, and the label is the integration's name, which is plugin text and only ever a label, never markup.
 */
export function integrationEdgeElements(topology: Topology | undefined, nodeIds: ReadonlySet<string>) {
  return (topology?.integration?.edges ?? []).filter(e => nodeIds.has(e.source) && nodeIds.has(e.target)).map(e => ({ data: {
    id: e.id, source: e.source, target: e.target, confidence: 'declared', kind: 'integration', label: `${e.integration} · ${relationText(e.relation)}` } }));
}

/** Integration edges are dotted and in their own colour, so a plugin's claim never reads as a call seen in traces. */
export const INTEGRATION_EDGE_STYLE = { 'line-style': 'dotted', width: 2 } as const;

/**
 * An edge's relation as words: "usesDatabase" is "uses database", "calls" stays "calls". Plugin or span text, so it is only ever a string for a label,
 * never markup; an empty one is "—".
 */
export function relationText(relation: string | null | undefined): string {
  const words = humanise(relation ?? '');
  return /^[A-Z][a-z]/.test(words) ? words[0].toLowerCase() + words.slice(1) : words;
}

/** The label of an edge in the graph: its relation as words, and "(inferred)" when the Console only infers it. */
export function relationLabel(edge: { relation: string; confidence: string }): string {
  const text = relationText(edge.relation);
  return edge.confidence.toLowerCase() === 'inferred' ? `${text} (inferred)` : text;
}

/** The type mark before a node's name, as the legend shows it. */
const TYPE_MARKS: Record<string, string> = { service: '■', database: '◆', 'messaging-destination': '⬣' };

/** The error rates of the health policy's defaults (phase 0 decision D4). */
const EDGE_WARN_ERROR_RATE = 0.01;
const EDGE_BAD_ERROR_RATE = 0.05;

/**
 * Dependency topology (Console requirements §9): services, databases and destinations; zoom, pan and selection.
 * Drawn left to right in layers, callers before what they call, as GitHub Actions draws jobs. Observed edges are solid, inferred
 * ones dashed, so an inference never reads as a confirmed call; an edge's relation shows when it or one of its nodes is selected. A
 * selected edge shows its evidence and representative traces; the selection is in the URL. Edges are coloured by their error
 * rate in the selected window, and fade when they had no calls in it.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton, JuiceCard, LinkPipe, RouterLink, JuiceProgress, ContextBar, HealthBadge, ConfidenceBadge, TimeText, DurationPipe, PercentPipe, LoadError],
  template: `
    <jc-context-bar><h1>Dependencies</h1></jc-context-bar>
    @if (topology.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
    @if (topology.error()) { <jc-load-error what="the dependency graph" [detail]="error()" (retry)="topology.reload()" /> }
    <div class="jc-topology">
      <div class="jc-graph-wrap">
        <div #graph class="jc-graph" role="img" aria-label="Dependency graph"></div>
        <div class="jc-graph-legend">
          <span><i class="jc-line"></i> observed</span><span><i class="jc-line jc-dashed"></i> inferred</span>
          <span><i class="jc-line jc-line-warn"></i> errors ≥ 1%</span><span><i class="jc-line jc-line-bad"></i> errors ≥ 5%</span>
          <span><i class="jc-line jc-line-idle"></i> no calls in window</span>
          @if (drawnIntegrationEdges().length) {
            <span data-testid="legend-integration"><i class="jc-line jc-line-integration"></i> declared by integration</span>
          }
          <span>■ service ◆ database ⬣ destination</span>
          <button juiceButton variant="ghost" (click)="fit()">Fit</button>
        </div>
        @if (topology.value()?.truncated) { <p class="jc-muted">Showing the most recent edges only.</p> }
        @if (topology.value()?.integration?.truncated) { <p class="jc-muted" data-testid="integration-truncated">Only some of the integration edges are shown.</p> }
        @if (edgeStats.value()?.truncated) { <p class="jc-muted">Only the most recent edges are coloured.</p> }
        @if (topology.hasValue() && !topology.error() && drawnEdgeCount() === 0) {
          <p class="jc-muted" data-testid="topology-empty">No dependencies seen{{ ctx.environment() ? ' in ' + ctx.environment() : '' }}. Services appear here once they send traces that call each other or a database.</p>
        }
      </div>

      <aside juiceCard class="jc-card jc-side">
        @if (selectedIntegrationEdge(); as e) {
          <div class="jc-wrap" data-testid="integration-edge">
            <h2>{{ name(e.source) }} → {{ name(e.target) }}</h2>
            <p>{{ relation(e.relation) }} <jc-confidence [confidence]="e.confidence" /></p>
            <p class="jc-muted jc-small">Declared by an integration, not seen in traces. The text below comes from the plugin and is not verified.</p>
            <dl class="jc-facts">
              <dt>Integration</dt><dd class="jc-wrap" data-testid="integration-edge-name">{{ e.integration }}</dd>
              <dt>Evidence</dt><dd class="jc-wrap" data-testid="integration-edge-evidence">{{ e.evidence }}</dd>
              <dt>Last seen</dt><dd><jc-time [at]="e.lastSeen" mode="relative" /></dd>
            </dl>
            <a juiceButton data-testid="integration-edge-instance" [routerLink]="['integrations', e.instanceId] | jcLink">Open the integration</a>
            <p><a [routerLink]="link(e.source)" [queryParams]="ctx.keep()">Open {{ name(e.source) }}</a> ·
               <a [routerLink]="link(e.target)" [queryParams]="ctx.keep()">Open {{ name(e.target) }}</a></p>
          </div>
        } @else if (selectedEdge(); as e) {
          <h2>{{ name(e.source) }} → {{ name(e.target) }}</h2>
          <p data-testid="edge-relation">{{ relation(e.relation) }} <jc-confidence [confidence]="e.confidence" /></p>
          @if (e.confidence.toLowerCase() !== 'observed') {
            <p class="jc-muted jc-small">Inferred from span attributes (for example db.system.name or messaging.destination.name), not a call
              seen between two instrumented services.</p>
          }
          @if (evidence.isLoading()) { <juice-progress class="jc-loading-bar" label="Loading" /> }
          @if (evidence.value(); as ev) {
            <dl class="jc-facts">
              <dt>Calls in window</dt><dd>{{ ev.count }}</dd>
              <dt>Error rate</dt><dd [class.jc-bad]="ev.errorRate >= 0.05">{{ ev.count ? (ev.errorRate | percent2) : 'no data' }}</dd>
              <dt>p95</dt><dd>{{ ev.p95Ms | duration }}</dd>
              <dt>Last seen</dt><dd><jc-time [at]="ev.lastSeen ?? e.lastSeen" mode="relative" /></dd>
            </dl>
            <h3>Representative traces</h3>
            @for (t of ev.errorTraces; track t) { <div><a [routerLink]="['traces', t] | jcLink" [queryParams]="ctx.keep()" class="jc-mono">{{ t.slice(0, 16) }}…</a> <span class="jc-badge jc-health-unhealthy">error</span></div> }
            @for (t of ev.slowestTraces; track t) { <div><a [routerLink]="['traces', t] | jcLink" [queryParams]="ctx.keep()" class="jc-mono">{{ t.slice(0, 16) }}…</a> <span class="jc-muted jc-small">slow</span></div> }
            @if (!ev.errorTraces.length && !ev.slowestTraces.length) { <p class="jc-muted">No calls in this window.</p> }
            <a juiceButton [routerLink]="['traces'] | jcLink" [queryParams]="ctx.keep({ dependency: e.id })">All traces through this edge</a>
          }
          <p><a [routerLink]="link(e.source)" [queryParams]="ctx.keep()">Open {{ name(e.source) }}</a> ·
             <a [routerLink]="link(e.target)" [queryParams]="ctx.keep()">Open {{ name(e.target) }}</a></p>
        } @else if (selectedNode(); as n) {
          <h2>{{ n.displayName }}</h2>
          <p>{{ n.type }} <jc-health [state]="n.health" /></p>
          <a juiceButton [routerLink]="link(n.id)" [queryParams]="ctx.keep()">Open</a>
        } @else {
          <p class="jc-muted">Select a node or an edge. Scroll to zoom, drag to pan.</p>
        }
      </aside>
    </div>`,
})
export class TopologyPage implements OnDestroy {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly links = inject(ObservabilityLinks);

  readonly edge = input<string>();
  readonly node = input<string>();

  private readonly graph = viewChild.required<ElementRef<HTMLDivElement>>('graph');
  private cy?: Core;
  private readonly theme = inject(ThemeService);
  private destroyed = false;
  private resizeWatch?: ResizeObserver;
  private resizeTimer?: ReturnType<typeof setTimeout>;

  protected readonly topology = apiResource({ params: () => this.ctx.environment(), stream: ({ params }) => this.api.topology(params || null) });
  protected readonly error = computed(() => loadErrorText(this.topology.error()));
  private readonly nodes = computed(() => new Map((this.topology.value()?.nodes ?? []).map(n => [n.id, n])));
  protected readonly selectedEdge = computed(() => this.topology.value()?.edges.find(e => e.id === this.edge()) ?? null);
  protected readonly integrationEdges = computed(() => this.topology.value()?.integration?.edges ?? []);
  /** Only the edges both of whose ends are nodes are drawn, so only they count for the legend. */
  protected readonly drawnIntegrationEdges = computed(() => integrationEdgeElements(this.topology.value(), new Set(this.nodes().keys())));
  /** The edges the graph draws (an edge whose end isn't a node is left out): none means the empty sentence, even when nodes exist. */
  protected readonly drawnEdgeCount = computed(() =>
    (this.topology.value()?.edges ?? []).filter(e => this.nodes().has(e.source) && this.nodes().has(e.target)).length + this.drawnIntegrationEdges().length);
  protected readonly selectedIntegrationEdge = computed(() => this.integrationEdges().find(e => e.id === this.edge()) ?? null);
  protected readonly selectedNode =computed(() => (this.node() ? this.nodes().get(this.node()!) : null) ?? null);
  protected readonly edgeStats = apiResource({
    params: () => ({ env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }),
    stream: ({ params }) => this.api.dependencyStats({ environment: params.env, ...this.ctx.window() }),
  });
  protected readonly evidence = apiResource({
    // No edge selected, or one an integration declared (it has no traces): undefined params leave the resource idle.
    params: () => this.edge() && this.topology.hasValue() && !this.selectedIntegrationEdge() ? { edge: this.edge()!, env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() } : undefined,
    stream: ({ params }) => this.api.dependency(params.edge, { environment: params.env, ...this.ctx.window() }),
  });

  constructor() {
    // The app switched theme or accent: restyle and recolour the nodes, as the charts do.
    effect(() => {
      this.theme.resolved();
      this.theme.accent();
      untracked(() => {
        if (!this.cy) return;
        this.cy.style(this.graphStyle());
        this.draw(this.topology.value());
      });
    });
    afterNextRender(async () => {
      const cytoscape = (await import('cytoscape')).default;
      // Left the page while the graph library loaded: its container is detached (no size, so cytoscape's first layout
      // throws), and a graph made now would outlive ngOnDestroy.
      if (this.destroyed) return;
      this.cy = cytoscape({
        container: this.graph().nativeElement,
        wheelSensitivity: 0.3,
        style: this.graphStyle(),
      });
      this.cy.on('tap', 'edge', e => this.choose({ edge: e.target.id(), node: null }));
      this.cy.on('tap', 'node', e => this.choose({ node: e.target.id(), edge: null }));
      this.cy.on('tap', e => { if (e.target === this.cy) this.choose({ node: null, edge: null }); });
      this.draw(this.topology.value());
      // The graph's box changes with the window (a phone turned, a narrow pane): re-measure and fit, once the resizing settles. Fitting doesn't
      // change the box, so this can't loop.
      if (typeof ResizeObserver !== 'undefined') {
        this.resizeWatch = new ResizeObserver(() => {
          clearTimeout(this.resizeTimer);
          this.resizeTimer = setTimeout(() => { if (!this.destroyed) { this.cy?.resize(); this.cy?.fit(undefined, 30); } }, 100);
        });
        this.resizeWatch.observe(this.graph().nativeElement);
      }
    });
    // Redraw (and so re-layout and re-fit) on new topology only: draw() also reads the selection and the edge figures,
    // which would otherwise redraw the graph on every click and time-range change. The effects below handle those.
    effect(() => { const topology = this.topology.value(); untracked(() => this.draw(topology)); });
    effect(() => { this.edgeStats.value(); this.colourEdges(); });
    effect(() => {
      const id = this.edge() ?? this.node();
      this.select(id);
    });
  }

  private draw(topology: Topology | undefined) {
    if (!this.cy || !topology) return;
    this.cy.elements().remove();
    const edges: { data: Record<string, unknown> & { source: string; target: string } }[] = [
      ...topology.edges.filter(e => this.nodes().has(e.source) && this.nodes().has(e.target)).map(e => ({ data: {
        id: e.id, source: e.source, target: e.target, confidence: e.confidence.toLowerCase(),
        label: relationLabel(e) } })),
      ...integrationEdgeElements(topology, new Set(topology.nodes.map(n => n.id))),
    ];
    const layout = layeredPositions(topology.nodes.map(n => n.id), edges.map(e => e.data));
    // An edge that skips columns goes through the lanes kept for it, never behind a card.
    edges.forEach((e, i) => {
      const bends = layout.bends[i];
      if (bends) Object.assign(e.data, { routed: 'y', ...segmentsOf(layout.nodes.get(e.data.source)!, layout.nodes.get(e.data.target)!, bends) });
    });
    this.cy.add([
      ...topology.nodes.map(n => ({ data: {
        id: n.id, label: `${TYPE_MARKS[n.type] ?? '●'} ${n.displayName}`, type: n.type,
        color: this.color(n.type === 'service' ? HEALTH_TOKENS[n.health ?? 'Unknown'] ?? 'none' : 'muted') } })),
      ...edges,
    ]);
    this.cy.resize();
    this.cy.layout({ name: 'preset', positions: Object.fromEntries(layout.nodes), padding: 30 }).run();
    this.cy.fit(undefined, 30);
    this.select(this.edge() ?? this.node());
    this.colourEdges();
  }

  /** Selects the edge or node of the URL; a node's edges are marked so their relations show. */
  private select(id: string | undefined) {
    if (!this.cy) return;
    this.cy.elements().unselect();
    this.cy.edges().removeClass('jc-near');
    if (!id) return;
    const element = this.cy.getElementById(id);
    element.select();
    if (element.isNode()) element.connectedEdges().addClass('jc-near');
  }

  /** Separate from drawing, so a new time range doesn't move the graph. An edge with no figures keeps the plain look. */
  private colourEdges() {
    if (!this.cy) return;
    this.cy.edges().data('traffic', null);
    for (const s of this.edgeStats.value()?.items ?? []) {
      this.cy.getElementById(s.dependencyId).data('traffic', s.count === 0 ? 'idle'
        : s.errorRate >= EDGE_BAD_ERROR_RATE ? 'bad' : s.errorRate >= EDGE_WARN_ERROR_RATE ? 'warn' : 'ok');
    }
  }

  private color(token: string) { return themeColor(token, this.graph().nativeElement); }

  /** The graph's look, in the app's theme colours. */
  private graphStyle() {
    const [text, muted, surface, selected] = [this.color('text'), this.color('muted'), this.color('surface'), this.color('accent')];
    // The graph draws its own text: in the Console's font and the dense-graphics size of the type scale (--jc-font-xs, 11 px).
    const font = consoleFont(this.graph().nativeElement);
    this.graph().nativeElement.dataset['font'] = font;
    const size = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--jc-font-xs')) || 11;
    return [
      // A card with the name inside, its border in the service's health colour (muted for a database or destination).
      { selector: 'node', style: {
        shape: 'round-rectangle', width: 180, height: 34, 'background-color': surface, 'border-width': 2, 'border-color': 'data(color)',
        label: 'data(label)', 'font-family': font, 'font-size': size, color: text, 'text-valign': 'center', 'text-halign': 'center',
        'text-wrap': 'ellipsis', 'text-max-width': '164px' } },
      // Right-angled connectors out of a card's right side into the next's left, as the columns read.
      { selector: 'edge', style: {
        width: 2, 'curve-style': 'taxi', 'taxi-direction': 'rightward', 'taxi-turn': '50%', 'taxi-radius': 8,
        'target-arrow-shape': 'triangle', 'line-color': muted, 'target-arrow-color': muted,
        'font-family': font, 'font-size': size, color: muted,
        'text-background-color': surface, 'text-background-opacity': 0.9, 'text-background-padding': '2px' } },
      { selector: 'edge[routed = "y"]', style: {
        'curve-style': 'segments', 'edge-distances': 'node-position', 'segment-weights': 'data(weights)', 'segment-distances': 'data(distances)',
        'segment-radius': 8 } },
      { selector: 'edge:selected, edge.jc-near', style: { label: 'data(label)' } },
      // The dash alone says "inferred"; the colour stays the text-muted one (a border colour is 1.3:1 on the surface, below the 3:1 a graphic needs).
      { selector: 'edge[confidence = "inferred"]', style: { 'line-style': 'dashed', 'line-color': muted, 'target-arrow-color': muted } },
      { selector: 'edge[kind = "integration"]', style: {
        ...INTEGRATION_EDGE_STYLE, 'line-color': this.color('series-2'), 'target-arrow-color': this.color('series-2'), color: this.color('series-2') } },
      { selector: 'edge[traffic = "warn"]', style: { 'line-color': this.color('warn'), 'target-arrow-color': this.color('warn'), width: 3 } },
      { selector: 'edge[traffic = "bad"]', style: { 'line-color': this.color('bad'), 'target-arrow-color': this.color('bad'), width: 3 } },
      { selector: 'edge[traffic = "idle"]', style: { opacity: 0.35 } },
      { selector: ':selected', style: { 'line-color': selected, 'target-arrow-color': selected, 'border-color': selected, 'border-width': 3 } },
      { selector: 'edge.jc-near', style: { 'z-index': 10 } },
    ] as StylesheetJson;
  }

  fit() { this.cy?.fit(undefined, 30); }

  private choose(selection: { edge?: string | null; node?: string | null }) {
    void this.router.navigate([], { queryParams: selection, queryParamsHandling: 'merge', replaceUrl: true });
  }

  protected relation(relation: string) { return relationText(relation); }

  name(id: string) { return this.nodes().get(id)?.displayName ?? id; }

  link(id: string) { return this.links.to(this.nodes().get(id)?.type === 'service' ? 'services' : 'resources', id); }

  ngOnDestroy() {
    this.destroyed = true;
    this.resizeWatch?.disconnect();
    clearTimeout(this.resizeTimer);
    this.cy?.destroy();
  }
}
