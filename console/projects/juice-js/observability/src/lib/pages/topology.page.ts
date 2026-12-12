import { LinkPipe, ObservabilityLinks } from '../core/options';
import { JuiceButton, JuiceCard } from '@juice-js/ui';
import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { apiResource } from '../shared/resource';
import { Router, RouterLink } from '@angular/router';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { HEALTH_SEVERITY, HealthState, Topology } from '../core/models';
import { DurationPipe, PercentPipe, TimeText, humanise } from '../shared/format';
import { ConfidenceBadge, ContextBar, HealthBadge } from '../shared/ui';
import { LoadError } from '../shared/load-error';
import { loadErrorText, Loading } from '../shared/telemetry';
import { DependencyGraph, EdgeStats, GraphPick } from '../shared/dependency-graph';
import { GraphEdge, GraphNode, countByType, healthOf, impact } from '../shared/topology-graph';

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

/**
 * Dependency topology (Console requirements §9, #249): the graph (jc-dependency-graph: layers, modes, find, filters) and the details of what is
 * selected. A selected edge shows its evidence and representative traces; the selection is in the URL.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton, JuiceCard, LinkPipe, RouterLink, ContextBar, HealthBadge, ConfidenceBadge, TimeText, DurationPipe, PercentPipe, LoadError, DependencyGraph, Loading],
  template: `
    <jc-context-bar><h1>Dependencies</h1></jc-context-bar>
    @if (topology.isLoading()) { <jc-loading [refresh]="topology.hasValue()" /> }
    @if (topology.error()) { <jc-load-error what="the dependency graph" [detail]="error()" (retry)="topology.reload()" /> }
    <div class="jc-topology">
      <div class="jc-graph-wrap">
        <jc-dependency-graph [nodes]="graphNodes()" [edges]="graphEdges()" [stats]="stats()" [windowSeconds]="windowSeconds()"
          [selected]="edge() ?? node() ?? null" [notices]="notices()" (picked)="choose($event)" />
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
          @if (evidence.isLoading()) { <jc-loading [refresh]="evidence.hasValue()" /> }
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
          @if (reach(); as r) {
            <section data-testid="impact-up">
              <h3>Upstream: calls {{ n.displayName }}</h3>
              <p class="jc-small">{{ countByType(r.up.direct) }} directly; {{ countByType(r.up.all) }} in all.
                @if (r.upUnhealthy) { {{ r.upUnhealthy }} of them {{ r.upUnhealthy === 1 ? 'is' : 'are' }} degraded or failing now. }</p>
              <p class="jc-muted jc-small">Could be affected if {{ n.displayName }} fails. This is reachability in the graph, not measured impact.</p>
              <ul class="jc-impact-list">@for (x of r.up.direct; track x.id) { <li><a href (click)="pick($event, x.id)">{{ x.name }}</a> <jc-health [state]="healthState(x.health)" /></li> }</ul>
            </section>
            <section data-testid="impact-down">
              <h3>Downstream: {{ n.displayName }} calls</h3>
              <p class="jc-small">{{ countByType(r.down.direct) }} directly; {{ countByType(r.down.all) }} in all.</p>
              <p class="jc-muted jc-small">Where a problem {{ n.displayName }} shows could come from.</p>
              <ul class="jc-impact-list">@for (x of r.down.direct; track x.id) { <li><a href (click)="pick($event, x.id)">{{ x.name }}</a> @if (x.type === 'service') { <jc-health [state]="healthState(x.health)" /> } @else { <span class="jc-muted jc-small">{{ x.type }}</span> }</li> }</ul>
            </section>
            <p class="jc-muted jc-small">Counted over the whole topology, whatever the graph's filters, focus or folding.</p>
          }
        } @else {
          <p class="jc-muted">Select a node or an edge. Scroll to zoom, drag to pan.</p>
        }
      </aside>
    </div>`,
})
export class TopologyPage {
  protected readonly ctx = inject(ContextService);
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly links = inject(ObservabilityLinks);

  readonly edge = input<string>();
  readonly node = input<string>();

  protected readonly topology = apiResource({ params: () => this.ctx.environment(), stream: ({ params }) => this.api.topology(params || null) });
  protected readonly error = computed(() => loadErrorText(this.topology.error()));
  /** With no environment the topology carries no health: each service's worst state across environments, as Services shows it (2.2 UX M4). */
  private readonly allHealth = apiResource({ params: () => (this.ctx.environment() ? undefined : true), stream: () => this.api.health({ subjectType: 'service' }) });
  private readonly worst = computed(() => {
    const worst = new Map<string, HealthState>();
    for (const h of this.allHealth.value()?.items ?? []) {
      const seen = worst.get(h.subjectId);
      if (!seen || HEALTH_SEVERITY.indexOf(h.state) < HEALTH_SEVERITY.indexOf(seen)) worst.set(h.subjectId, h.state);
    }
    return worst;
  });
  private readonly nodes = computed(() => new Map((this.topology.value()?.nodes ?? []).map(n => [n.id, n.health ? n : { ...n, health: this.worst().get(n.id) ?? null }])));
  protected readonly selectedEdge = computed(() => this.topology.value()?.edges.find(e => e.id === this.edge()) ?? null);
  protected readonly integrationEdges = computed(() => this.topology.value()?.integration?.edges ?? []);
  /** Only the edges both of whose ends are nodes are drawn. */
  protected readonly drawnIntegrationEdges = computed(() => integrationEdgeElements(this.topology.value(), new Set(this.nodes().keys())));
  /** The edges the graph draws (an edge whose end isn't a node is left out): none means the empty sentence, even when nodes exist. */
  protected readonly drawnEdgeCount = computed(() =>
    (this.topology.value()?.edges ?? []).filter(e => this.nodes().has(e.source) && this.nodes().has(e.target)).length + this.drawnIntegrationEdges().length);
  protected readonly selectedIntegrationEdge = computed(() => this.integrationEdges().find(e => e.id === this.edge()) ?? null);
  protected readonly selectedNode = computed(() => (this.node() ? this.nodes().get(this.node()!) : null) ?? null);
  protected readonly edgeStats = apiResource({
    params: () => ({ env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() }),
    stream: ({ params }) => this.api.dependencyStats({ environment: params.env, ...this.ctx.window() }),
  });
  protected readonly evidence = apiResource({
    // No edge selected, or one an integration declared (it has no traces): undefined params leave the resource idle.
    params: () => this.edge() && this.topology.hasValue() && !this.selectedIntegrationEdge() ? { edge: this.edge()!, env: this.ctx.environment(), range: this.ctx.range(), abs: this.ctx.absolute() } : undefined,
    stream: ({ params }) => this.api.dependency(params.edge, { environment: params.env, ...this.ctx.window() }),
  });

  /** The graph's data: the topology as it is, with the health filled in as above (an edge whose end isn't a node is left out). */
  protected readonly graphNodes = computed<GraphNode[]>(() => [...this.nodes().values()].map(n => ({ id: n.id, type: n.type, name: n.displayName, health: n.health })));
  protected readonly graphEdges = computed<GraphEdge[]>(() => [
    ...(this.topology.value()?.edges ?? []).filter(e => this.nodes().has(e.source) && this.nodes().has(e.target))
      .map(e => ({ id: e.id, source: e.source, target: e.target, label: relationLabel(e), confidence: e.confidence, kind: 'trace' as const })),
    ...this.drawnIntegrationEdges().map(e => ({ id: e.data.id, source: e.data.source, target: e.data.target, label: e.data.label, confidence: 'declared', kind: 'integration' as const })),
  ]);
  protected readonly stats = computed<Record<string, EdgeStats> | null>(() => {
    const items = this.edgeStats.value()?.items;
    return items ? Object.fromEntries(items.map(s => [s.dependencyId, s])) : null;
  });
  /** The window's length, for calls per second. */
  protected readonly windowSeconds = computed(() => {
    this.ctx.range();
    this.ctx.absolute();
    const w = this.ctx.window();
    return Math.max(1, (Date.parse(w.to) - Date.parse(w.from)) / 1000);
  });

  /** What the graph tells about the selected node: upstream and downstream, directly and in all (over the whole topology). */
  protected readonly reach = computed(() => {
    const n = this.selectedNode();
    if (!n) return null;
    const r = impact(n.id, this.graphNodes(), this.graphEdges());
    return { ...r, upUnhealthy: r.up.all.filter(x => x.type === 'service' && ['warn', 'bad'].includes(healthOf(x.health).level)).length };
  });
  /** What the graph is missing, said where it can't be missed. */
  protected readonly notices = computed(() => [
    ...(this.topology.value()?.truncated ? ['Incomplete topology: only the most recently seen edges were returned, so older dependencies (and nodes seen only through them) are missing. Choose an environment to narrow it.'] : []),
    ...(this.topology.value()?.integration?.truncated ? ['Only some of the integration edges are shown.'] : []),
    ...(this.edgeStats.value()?.truncated ? ['Edge figures cover only the most recently seen edges; the others show no colour and “no data”.'] : []),
  ]);
  protected readonly countByType = countByType;
  protected healthState(health: string | null) { return health as HealthState | null; }

  protected pick(event: Event, id: string) {
    event.preventDefault();
    this.choose({ node: id, edge: null });
  }

  protected choose(selection: GraphPick) {
    void this.router.navigate([], { queryParams: selection, queryParamsHandling: 'merge', replaceUrl: true });
  }

  protected relation(relation: string) { return relationText(relation); }

  name(id: string) { return this.nodes().get(id)?.displayName ?? id; }

  link(id: string) { return this.links.to(this.nodes().get(id)?.type === 'service' ? 'services' : 'resources', id); }
}
