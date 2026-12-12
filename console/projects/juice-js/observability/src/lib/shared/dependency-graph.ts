import {
  ChangeDetectionStrategy, Component, ElementRef, OnDestroy, afterNextRender, computed, effect, inject, input, output, signal, untracked, viewChild,
} from '@angular/core';
import { JuiceButton, JuiceCheckbox, JuiceField, JuiceInput, JuiceSegment, JuiceSegmented } from '@juice-js/ui';
import { ThemeService } from '@juice-js/ui/theme';
import type { Core, ElementDefinition, StylesheetJson } from 'cytoscape';
import { layeredPositions, segmentsOf, spreadColumns } from './layered-layout';
import {
  GraphEdge, GraphNode, NODE_TYPES, edgeFigures, fitName, healthOf, matching, onChain, reachable, typeOf, visible, windowText,
} from './topology-graph';
import { themeColor } from './theme';

export interface EdgeStats { count: number; errorRate: number; p95Ms?: number | null }
export type GraphPick = { node: string | null; edge: string | null };

/** The error rates of the health policy's defaults (phase 0 decision D4). */
const EDGE_WARN_ERROR_RATE = 0.01;
const EDGE_BAD_ERROR_RATE = 0.05;
/**
 * Below this zoom a card's 11 px text is under 8 px: the whole graph fitted to the box can't be read. A graph of up to CROWDED_NODES is
 * then drawn at this zoom from its entry points (pan, find or Fit for the rest); a larger one isn't drawn: the graph offers ways in (a
 * service to start from, folding, or drawing it anyway) instead of an unreadable picture.
 */
export const READABLE_ZOOM = 0.7;
export const CROWDED_NODES = 80;
const CARD = { width: 184, height: 44 };
/** Investigate writes each edge's figures in the gap between columns (up to about 180 px): gaps of about 200 px, so the next card never covers them. */
const INVESTIGATE_SPREAD = 1.6;
const PADDING = 30;
const DEPTHS = [1, 2, 3] as const;

/** The health filter's groups: Failing covers Unhealthy and Critical; Offline is its own, as on Services (2.2 UX M4). */
const HEALTH_GROUPS: { word: string; mark: string; states: string[] }[] = [
  { word: 'Healthy', mark: '✓', states: ['Healthy'] },
  { word: 'Degraded', mark: '!', states: ['Degraded'] },
  { word: 'Failing', mark: '✕', states: ['Unhealthy', 'Critical'] },
  { word: 'Offline', mark: '✕', states: ['Offline'] },
  { word: 'Unknown', mark: '?', states: ['Unknown'] },
];
const ALL_HEALTH = HEALTH_GROUPS.flatMap(g => g.states);
const FOLDABLE = NODE_TYPES.filter(t => t.type !== 'service');
const CONFIDENCE_WORDS: Record<string, string> = {
  observed: 'observed in traces', inferred: 'inferred from span attributes', declared: 'declared by an integration, not seen in traces',
};

/**
 * The dependency graph (Console requirements §9, #249): services, databases and destinations as cards in left-to-right layers, callers
 * before what they call. Overview shows names, health and direction; Investigate adds each edge's figures. Selecting a node lights up its
 * upstream and downstream chain and dims the rest; the page shows its details and what it could affect. Find, health filters, folding
 * databases and destinations onto their users' cards, and focus on the selection's chain (by depth) narrow a large graph; a graph too
 * large to read even when fitted is not drawn until narrowed (or asked for anyway). Arrow keys move between nodes, Enter centres, Escape
 * clears. Health is a mark and a word as well as a colour. The layout depends only on what is drawn, so new figures never move it.
 */
@Component({
  selector: 'jc-dependency-graph',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton, JuiceCheckbox, JuiceField, JuiceInput, JuiceSegment, JuiceSegmented],
  template: `
    @for (n of notices(); track n) { <p class="jc-dg-notice" role="status" data-testid="graph-notice"><span aria-hidden="true">⚠</span> {{ n }}</p> }
    <div class="jc-dg-toolbar" role="toolbar" aria-label="Dependency graph controls">
      <juice-segmented [value]="mode()" (valueChange)="mode.set($event === 'investigate' ? 'investigate' : 'overview')" aria-label="Detail" data-testid="graph-mode">
        <button juiceSegment value="overview">Overview</button><button juiceSegment value="investigate">Investigate</button>
      </juice-segmented>
      <juice-field label="Find a node"><input juiceInput type="search" data-testid="graph-search" [value]="typed()" (input)="onQuery($event)"
        (keydown.enter)="pickMatch()" placeholder="Name, Enter to go"></juice-field>
      <fieldset class="jc-dg-filter"><legend>Fold onto their users</legend>
        @for (t of foldable; track t.type) {
          <label class="jc-check"><input type="checkbox" juiceCheckbox [attr.data-testid]="'graph-fold-' + t.type" [checked]="collapse().has(t.type)" (change)="toggle(collapse, t.type)"> {{ t.mark }} {{ t.word }}</label>
        }
      </fieldset>
      <fieldset class="jc-dg-filter"><legend>Services</legend>
        @for (g of healthGroups; track g.word) {
          <label class="jc-check"><input type="checkbox" juiceCheckbox [attr.data-testid]="'graph-health-' + g.word" [checked]="health().has(g.states[0])" (change)="toggle(health, ...g.states)"> {{ g.mark }} {{ g.word }}</label>
        }
      </fieldset>
      <fieldset class="jc-dg-filter"><legend>Focus</legend>
        <label class="jc-check"><input type="checkbox" juiceCheckbox data-testid="graph-focus" [checked]="focus()" [disabled]="!selectedNode()" (change)="focus.set(!focus())"> Selected node's chain</label>
        @if (focus()) {
          <juice-segmented [value]="depthValue()" (valueChange)="depth.set($event === 'all' || !$event ? Infinity : +$event)" aria-label="Steps from the selected node" data-testid="graph-depth">
            @for (d of depths; track d) { <button juiceSegment [value]="'' + d">{{ d }}</button> }<button juiceSegment value="all">All</button>
          </juice-segmented>
        }
      </fieldset>
      <button juiceButton variant="ghost" data-testid="graph-fit" (click)="fit()">Fit</button>
      <button juiceButton variant="ghost" data-testid="graph-reset" (click)="reset()">Reset view</button>
    </div>
    <p class="jc-dg-status jc-muted jc-small" data-testid="graph-status">{{ status() }}</p>
    <div class="jc-dg-wrap">
      <div #canvas class="jc-graph" tabindex="0" role="application" data-testid="graph-canvas"
        aria-label="Dependency graph. Arrow keys move between nodes, Enter centres the selected one, Escape clears the selection."
        aria-describedby="jc-dg-announce" (keydown)="key($event)"></div>
      @if (crowded(); as c) {
        <div class="jc-dg-crowded" data-testid="graph-crowded">
          <h2>{{ c.nodes }} nodes over {{ c.columns }} columns: too many to read at once</h2>
          <p>Fitted to this box, each card would be drawn at {{ c.percent }}% of its size. Start from a service and widen step by step:</p>
          <ul class="jc-dg-starts">
            @for (s of starts(); track s.id) {
              <li><button juiceButton variant="ghost" [attr.data-testid]="'graph-start-' + s.id" (click)="start(s.id)">{{ s.name }} <span class="jc-muted">({{ mark(s) }})</span></button></li>
            }
          </ul>
          <p>Or find one above, or
            @if (unfolded().length) { <button juiceButton variant="ghost" data-testid="graph-fold-all" (click)="foldAll()">fold {{ unfolded() }}</button> or }
            <button juiceButton variant="ghost" data-testid="graph-draw-anyway" (click)="drawAnyway()">draw everything anyway</button> (zoom and pan to read it).</p>
        </div>
      }
      @if (tip(); as t) {
        <div class="jc-dg-tip" role="tooltip" data-testid="graph-tip" [style.left.px]="t.x" [style.top.px]="t.y">
          @for (line of t.lines; track $index) { <div [class.jc-dg-tip-head]="$first">{{ line }}</div> }
        </div>
      }
    </div>
    <p id="jc-dg-announce" class="jc-visually-hidden" aria-live="polite">{{ announce() }}</p>
    <div class="jc-graph-legend">
      <span><i class="jc-line"></i> observed</span><span><i class="jc-line jc-dashed"></i> inferred</span>
      @if (hasIntegrationEdges()) { <span data-testid="legend-integration"><i class="jc-line jc-line-integration"></i> declared by integration</span> }
      @if (view().foldedCount) { <span data-testid="legend-via"><i class="jc-line jc-line-via"></i> via a folded ◆ or ⬣ (unfold to see its edges)</span> }
      @if (hasBackEdges()) { <span data-testid="legend-back">↶ back over the top: closes a cycle</span> }
      <span><i class="jc-line jc-line-warn"></i> errors ≥ 1%</span><span><i class="jc-line jc-line-bad"></i> errors ≥ 5%</span>
      <span><i class="jc-line jc-line-idle"></i> no calls in window</span>
      <span><i class="jc-kind jc-kind-service"></i> ■ service</span><span><i class="jc-kind jc-kind-database"></i> ◆ database</span>
      <span><i class="jc-kind jc-kind-destination"></i> ⬣ destination</span>
      <span>✓ healthy · <i class="jc-tint jc-tint-warn"></i> ! degraded · <i class="jc-tint jc-tint-bad"></i> ✕ failing · ? unknown</span>
    </div>`,
  styles: `
    :host { display: block; }
    .jc-dg-notice { margin: 0 0 8px; padding: 6px 10px; border: 1px solid var(--jc-warn); border-left-width: 4px; border-radius: var(--jc-radius); color: var(--jc-text); }
    .jc-dg-toolbar { display: flex; flex-wrap: wrap; align-items: end; gap: 8px 16px; margin-bottom: 4px; }
    .jc-dg-filter { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 12px; border: 0; padding: 0; margin: 0; min-width: 0; }
    .jc-dg-filter legend { font-size: var(--jc-font-xs); color: var(--jc-muted); padding: 0; margin-bottom: 2px; }
    .jc-dg-status { margin: 4px 0; }
    .jc-dg-wrap { position: relative; }
    .jc-graph:focus-visible { outline: 2px solid var(--jc-accent); outline-offset: 2px; }
    .jc-dg-crowded { position: absolute; inset: 1px; overflow: auto; padding: 16px 20px; background: var(--jc-surface); border-radius: var(--jc-radius); }
    .jc-dg-crowded h2 { margin-top: 0; font-size: var(--jc-font-md, 1rem); }
    .jc-dg-starts { list-style: none; padding: 0; display: flex; flex-wrap: wrap; gap: 4px 8px; }
    .jc-dg-tip { position: absolute; z-index: 2; pointer-events: none; max-width: 360px; transform: translate(12px, 12px);
      background: var(--jc-surface); color: var(--jc-text); border: 1px solid var(--jc-border); border-radius: var(--jc-radius);
      padding: 6px 8px; font-size: var(--jc-font-xs); overflow-wrap: anywhere; }
    .jc-dg-tip-head { font-weight: 600; }
    .jc-kind, .jc-tint { display: inline-block; width: 14px; height: 10px; vertical-align: middle; border-radius: 3px; background: var(--jc-surface); }
    .jc-kind { border: 2px solid; }
    .jc-kind-service { border-color: var(--jc-series-1); }
    .jc-kind-database { border-color: var(--jc-series-4); border-radius: 6px / 3px; }
    .jc-kind-destination { border-color: var(--jc-series-3); clip-path: polygon(3px 0, calc(100% - 3px) 0, 100% 3px, 100% calc(100% - 3px), calc(100% - 3px) 100%, 3px 100%, 0 calc(100% - 3px), 0 3px); }
    .jc-tint { border: 1px solid var(--jc-border); }
    .jc-tint-warn { background: color-mix(in srgb, var(--jc-warn) 18%, var(--jc-surface)); }
    .jc-tint-bad { background: color-mix(in srgb, var(--jc-bad) 18%, var(--jc-surface)); border: 2px solid var(--jc-series-1); }`,
})
export class DependencyGraph implements OnDestroy {
  readonly nodes = input.required<GraphNode[]>();
  readonly edges = input.required<GraphEdge[]>();
  /** Each edge's figures in the window, by edge Id; null while they load. An edge missing from them has no figures ("no data"). */
  readonly stats = input<Record<string, EdgeStats> | null>(null);
  readonly windowSeconds = input(3600);
  /** The selected node's or edge's Id. */
  readonly selected = input<string | null>(null);
  /** What the graph is missing (a truncated topology, say), shown above it as warnings. */
  readonly notices = input<string[]>([]);
  readonly picked = output<GraphPick>();

  protected readonly foldable = FOLDABLE;
  protected readonly healthGroups = HEALTH_GROUPS;
  protected readonly depths = DEPTHS;
  protected readonly Infinity = Infinity;
  readonly mode = signal<'overview' | 'investigate'>('overview');
  protected readonly typed = signal('');
  readonly query = signal('');
  readonly health = signal<ReadonlySet<string>>(new Set(ALL_HEALTH));
  readonly collapse = signal<ReadonlySet<string>>(new Set());
  readonly focus = signal(false);
  readonly depth = signal(2);
  /** Drawn even though it is too large to read when fitted. */
  readonly forced = signal(false);
  /** Set when the graph is too large to draw readably: why, for the panel that replaces it. */
  readonly crowded = signal<{ nodes: number; columns: number; percent: number } | null>(null);
  /** Drawn at a readable zoom instead of fitted: the zoom (%) at which it would fit. */
  readonly zoomed = signal<number | null>(null);
  protected readonly tip = signal<{ x: number; y: number; lines: string[] } | null>(null);

  private readonly canvas = viewChild.required<ElementRef<HTMLDivElement>>('canvas');
  private readonly theme = inject(ThemeService);
  private readonly host: ElementRef<HTMLElement> = inject(ElementRef);
  private cy?: Core;
  private drawn = '';
  private destroyed = false;
  private queryTimer?: ReturnType<typeof setTimeout>;
  private resizeWatch?: ResizeObserver;
  private sizeWatch?: ResizeObserver;
  private resizeTimer?: ReturnType<typeof setTimeout>;
  private focusedFor: string | null = null;

  private readonly byId = computed(() => new Map(this.nodes().map(n => [n.id, n])));
  readonly selectedNode = computed(() => this.byId().get(this.selected() ?? '') ?? null);
  private readonly selectedEdge = computed(() => this.edges().find(e => e.id === this.selected()) ?? null);
  readonly view = computed(() => visible(this.nodes(), this.edges(), {
    health: this.health(), collapse: this.collapse(), depth: this.depth(),
    focus: this.focus() ? this.selectedNode()?.id ?? null : null, keep: this.selectedNode()?.id ?? null }));
  readonly matches = computed(() => matching(this.nodes(), this.query()));
  protected readonly depthValue = computed(() => (this.depth() === Infinity ? 'all' : `${this.depth()}`));
  protected readonly hasIntegrationEdges = computed(() => this.view().edges.some(e => e.kind === 'integration'));
  protected readonly hasBackEdges = signal(false);
  /** The selected node's chain in what is drawn: every node it reaches (downstream) and every node reaching it (upstream). */
  readonly chain = computed(() => {
    const node = this.selectedNode();
    const edges = this.view().edges;
    return node ? { up: reachable(node.id, edges, 'up'), down: reachable(node.id, edges, 'down') } : null;
  });
  /** The folding the crowded panel offers: the kinds present and not folded yet, as words. */
  protected readonly unfolded = computed(() => FOLDABLE.filter(t => !this.collapse().has(t.type) && this.nodes().some(n => n.type === t.type))
    .map(t => t.word.toLowerCase()).join(' and '));
  /** Where to start in a crowded graph: failing services first, then degraded, then the most called. */
  protected readonly starts = computed(() => {
    const callers = new Map<string, number>();
    for (const e of this.edges()) callers.set(e.target, (callers.get(e.target) ?? 0) + 1);
    const rank = { bad: 0, warn: 1, none: 2, ok: 3 };
    return this.nodes().filter(n => n.type === 'service')
      .sort((a, b) => rank[healthOf(a.health).level] - rank[healthOf(b.health).level] || (callers.get(b.id) ?? 0) - (callers.get(a.id) ?? 0) || a.name.localeCompare(b.name))
      .slice(0, 12);
  });
  protected readonly status = computed(() => {
    const v = this.view();
    const parts = [`${v.nodes.length} of ${this.nodes().length} nodes drawn`];
    if (this.focus() && this.selectedNode()) parts.push(`only ${this.selectedNode()!.name}'s chain, ${this.depth() === Infinity ? 'all steps' : `up to ${this.depth()} step${this.depth() === 1 ? '' : 's'} away`}`);
    if (v.foldedCount) parts.push(`${v.foldedCount} folded onto the cards of the services that use them`);
    if (v.hiddenNodes) parts.push(`${v.hiddenNodes} service${v.hiddenNodes === 1 ? '' : 's'} hidden by the health filter, with ${v.hiddenEdges} edge${v.hiddenEdges === 1 ? '' : 's'}`);
    if (this.query()) parts.push(`${this.matches().length} match${this.matches().length === 1 ? '' : 'es'} “${this.query()}”`);
    let text = parts.join('; ') + '.';
    if (this.zoomed() !== null) text += ` Shown at a readable size: drag to pan, find a node, or Fit to see it all (at ${this.zoomed()}%).`;
    if (this.mode() === 'investigate') {
      text += ` Edge figures over the last ${windowText(this.windowSeconds())}: calls per second, error rate, and p95 where recorded; “no data”: none for that edge.`;
    }
    return text;
  });
  protected readonly announce = computed(() => {
    const n = this.selectedNode();
    if (n) {
      const c = this.chain()!;
      return `${n.name}, ${n.type === 'service' ? healthOf(n.health).word : typeOf(n.type).one}: ${c.up.size} upstream, ${c.down.size} downstream drawn.`;
    }
    const e = this.selectedEdge();
    return e ? `${this.byId().get(e.source)?.name} to ${this.byId().get(e.target)?.name}, ${e.label}.` : '';
  });

  constructor() {
    afterNextRender(async () => {
      this.watchSize();
      const cytoscape = (await import('cytoscape')).default;
      // Left while the library loaded: the container is detached, and a graph made now would outlive ngOnDestroy.
      if (this.destroyed) return;
      this.cy = cytoscape({ container: this.canvas().nativeElement, wheelSensitivity: 0.3, style: this.graphStyle(), boxSelectionEnabled: false });
      this.cy.on('tap', 'node', e => this.picked.emit({ node: e.target.id(), edge: null }));
      // A "via" edge stands for a path through folded nodes, not one edge of the topology: nothing to select.
      this.cy.on('tap', 'edge[kind != "via"]', e => this.picked.emit({ node: null, edge: e.target.id() }));
      this.cy.on('tap', e => { if (e.target === this.cy) this.picked.emit({ node: null, edge: null }); });
      this.cy.on('mouseover', 'node, edge', e => { e.target.addClass('jc-hover'); this.showTip(e.target.id(), e.renderedPosition ?? e.target.renderedPosition()); });
      this.cy.on('mouseout', 'node, edge', e => { e.target.removeClass('jc-hover'); this.tip.set(null); });
      this.cy.on('pan zoom', () => this.tip.set(null));
      this.draw();
      // The box changes with the window: lay out again once the resizing settles (whether it is readable depends on the box).
      if (typeof ResizeObserver !== 'undefined') {
        this.resizeWatch = new ResizeObserver(() => {
          clearTimeout(this.resizeTimer);
          this.resizeTimer = setTimeout(() => { if (!this.destroyed) { this.drawn = ''; this.draw(); } }, 100);
        });
        this.resizeWatch.observe(this.canvas().nativeElement);
      }
    });
    // Lay out again only when what is drawn changes (nodes or edges shown); everything else restyles in place.
    effect(() => { this.view(); this.forced(); this.mode(); untracked(() => this.draw()); });
    effect(() => { this.stats(); this.windowSeconds(); this.mode(); this.view(); untracked(() => this.restyle()); });
    effect(() => { this.selected(); this.chain(); this.matches(); untracked(() => this.highlight()); });
    effect(() => {
      this.theme.resolved();
      this.theme.accent();
      untracked(() => { if (this.cy) { this.cy.style(this.graphStyle()); this.drawn = ''; this.draw(); } });
    });
  }

  private draw() {
    const cy = this.cy;
    if (!cy) return;
    const { nodes, edges } = this.view();
    const spread = this.mode() === 'investigate' ? INVESTIGATE_SPREAD : 1;
    const key = `${this.forced()}|${spread}|${nodes.map(n => n.id).join()}|${edges.map(e => e.id).join()}`;
    if (key === this.drawn) return;
    this.drawn = key;
    const layout = spreadColumns(layeredPositions(nodes.map(n => n.id), edges), spread);
    cy.resize();
    const box = this.canvas().nativeElement;
    // Unmeasured (not laid out yet, or under test): drawn; a measured box decides whether the whole graph fitted would be readable.
    const fit = box.clientWidth && box.clientHeight
      ? Math.min((box.clientWidth - 2 * PADDING) / (layout.width + CARD.width), (box.clientHeight - 2 * PADDING) / (layout.height + CARD.height))
      : 1;
    if (fit < READABLE_ZOOM && !this.forced() && nodes.length > CROWDED_NODES) {
      const selected = this.selectedNode();
      // A selection (a link to a node, say) in a graph too large: its chain, the selection kept.
      if (selected && !this.focus() && this.focusedFor !== selected.id) {
        this.focusedFor = selected.id;
        this.focus.set(true);
        return;
      }
      cy.elements().remove();
      this.hasBackEdges.set(false);
      this.crowded.set({ nodes: nodes.length, columns: layout.columns, percent: Math.round(fit * 100) });
      return;
    }
    this.crowded.set(null);
    this.hasBackEdges.set(layout.back.some(Boolean));
    const elements: ElementDefinition[] = [
      ...nodes.map(n => ({ data: { id: n.id, type: n.type, level: n.type === 'service' ? healthOf(n.health).level : 'resource' } })),
      // An edge that skips columns goes through the lanes kept for it, never behind a card; one closing a cycle is an arc.
      ...edges.map((e, i) => ({ data: {
        id: e.id, source: e.source, target: e.target, confidence: e.confidence.toLowerCase(), kind: e.kind, relation: e.label,
        ...(e.source === e.target ? { self: 'y' } : {}), ...(layout.back[i] ? { back: 'y' } : {}),
        ...(layout.bends[i] ? { routed: 'y', ...segmentsOf(layout.nodes.get(e.source)!, layout.nodes.get(e.target)!, layout.bends[i]!) } : {}) } })),
    ];
    cy.batch(() => {
      cy.elements().remove();
      cy.add(elements);
    });
    cy.layout({ name: 'preset', positions: Object.fromEntries(layout.nodes), padding: PADDING }).run();
    this.zoomed.set(null);
    this.fit();
    // Too large to read fitted (and not too many to draw): readable, from the selection or else the first column's middle.
    if (fit < READABLE_ZOOM && !this.forced()) {
      const at = this.selectedNode() && layout.nodes.get(this.selectedNode()!.id);
      const first = [...layout.nodes.values()].filter(p => p.x === Math.min(...[...layout.nodes.values()].map(q => q.x)));
      cy.zoom(READABLE_ZOOM);
      if (at) cy.pan({ x: box.clientWidth / 2 - at.x * READABLE_ZOOM, y: box.clientHeight / 2 - at.y * READABLE_ZOOM });
      else cy.pan({ x: PADDING + (CARD.width / 2 - first[0].x) * READABLE_ZOOM, y: box.clientHeight / 2 - (first.reduce((sum, p) => sum + p.y, 0) / first.length) * READABLE_ZOOM });
      this.zoomed.set(Math.round(fit * 100));
    }
    this.restyle();
    this.highlight();
  }

  /** The cards' text and colours, and the edges' figures: Overview has no edge text, Investigate each edge's figures. */
  private restyle() {
    const cy = this.cy;
    if (!cy) return;
    const stats = this.stats();
    const investigate = this.mode() === 'investigate';
    const { folded } = this.view();
    // The border says what a node is (the shape and the mark say it too); health is the tint, the mark and the word.
    const tokens: Record<string, string> = { service: 'series-1', database: 'series-4', 'messaging-destination': 'series-3' };
    cy.batch(() => {
      cy.nodes().forEach(n => {
        const node = this.byId().get(n.id());
        if (!node) return;
        n.data('label', this.label(node, folded.get(node.id) ?? []));
        n.data('color', this.color(tokens[node.type] ?? 'muted'));
      });
      cy.edges().forEach(e => {
        const s = stats?.[e.id()];
        e.data('traffic', !s ? null : s.count === 0 ? 'idle' : s.errorRate >= EDGE_BAD_ERROR_RATE ? 'bad' : s.errorRate >= EDGE_WARN_ERROR_RATE ? 'warn' : 'ok');
        e.data('figures', investigate && stats && e.data('kind') !== 'via' ? edgeFigures(s, this.windowSeconds()) : '');
      });
    });
  }

  /** The selection and its chain lit, the rest dimmed; while finding, the matches lit. */
  private highlight() {
    const cy = this.cy;
    if (!cy) return;
    const node = this.selectedNode();
    const edge = this.selectedEdge();
    const chain = this.chain();
    const matches = new Set(this.matches().map(n => n.id));
    cy.batch(() => {
      cy.elements().unselect().removeClass('jc-up jc-down jc-lit jc-dim jc-match');
      if (node && chain) {
        cy.nodes().forEach(n => { n.addClass(chain.up.has(n.id()) ? 'jc-up jc-lit' : chain.down.has(n.id()) ? 'jc-down jc-lit' : n.id() === node.id ? 'jc-lit' : 'jc-dim'); });
        cy.edges().forEach(e => { e.addClass(onChain(e.source().id(), e.target().id(), node.id, chain) ? 'jc-lit' : 'jc-dim'); });
      } else if (edge) {
        cy.elements().addClass('jc-dim');
        for (const id of [edge.id, edge.source, edge.target]) cy.getElementById(id).removeClass('jc-dim').addClass('jc-lit');
      } else if (this.query()) {
        cy.nodes().forEach(n => { n.addClass(matches.has(n.id()) ? 'jc-match' : 'jc-dim'); });
        cy.edges().addClass('jc-dim');
      }
      if (this.selected()) cy.getElementById(this.selected()!).select();
    });
  }

  /** A card: the kind's mark and the name; then the health (a service) or the kind, and what is folded onto it. */
  private label(n: GraphNode, folded: readonly { node: GraphNode }[]) {
    const second = n.type === 'service' ? `${healthOf(n.health).mark} ${healthOf(n.health).word}` : typeOf(n.type).one;
    const onIt = FOLDABLE.map(t => ({ t, k: folded.filter(f => f.node.type === t.type).length })).filter(x => x.k).map(x => `${x.t.mark}${x.k}`);
    return `${typeOf(n.type).mark} ${fitName(n.name)}\n${[second, ...onIt].join(' · ')}`;
  }

  protected mark(n: GraphNode) { return `${healthOf(n.health).mark} ${healthOf(n.health).word}`; }

  private showTip(id: string, at: { x: number; y: number }) {
    const n = this.byId().get(id);
    const e = n ? null : this.view().edges.find(x => x.id === id);
    const name = (x: string) => this.byId().get(x)?.name ?? x;
    let lines: string[] = [];
    if (n) {
      const folded = this.view().folded.get(n.id) ?? [];
      lines = [n.name, n.type === 'service' ? `Service · ${healthOf(n.health).word}` : typeOf(n.type).one];
      if (folded.length) {
        lines.push('Folded onto this card:', ...folded.slice(0, 6).map(f => `${typeOf(f.node.type).mark} ${f.node.name} (${f.relation}${f.shared ? `; ${f.shared} other user${f.shared === 1 ? '' : 's'} drawn` : ''})`));
        if (folded.length > 6) lines.push(`and ${folded.length - 6} more`);
      }
    } else if (e) {
      const s = this.stats();
      lines = e.kind === 'via' ? [`${name(e.source)} → ${name(e.target)}`, `${e.label} (folded; ${e.confidence.toLowerCase()})`, 'Unfold databases or destinations to see each edge and its figures.'] : [`${name(e.source)} → ${name(e.target)}`, `${e.label}: ${CONFIDENCE_WORDS[e.confidence.toLowerCase()] ?? e.confidence}`,
        s ? `${s[e.id] ? edgeFigures(s[e.id], this.windowSeconds()) : 'No figures for this edge'} (last ${windowText(this.windowSeconds())})` : ''].filter(Boolean);
    }
    this.tip.set(lines.length ? { x: at.x, y: at.y, lines } : null);
  }

  protected onQuery(event: Event) {
    const value = (event.target as HTMLInputElement).value;
    this.typed.set(value);
    clearTimeout(this.queryTimer);
    this.queryTimer = setTimeout(() => this.query.set(value), 200);
  }

  /** Enter in the search box: the first match is selected and centred, drawn even if a filter or folding had hidden it. */
  protected pickMatch() {
    clearTimeout(this.queryTimer);
    this.query.set(this.typed());
    const first = this.matches()[0];
    if (first) this.start(first.id, false);
  }

  /** Go to a node: select it; in a crowded graph, show its chain. */
  protected start(id: string, focus = true) {
    const node = this.byId().get(id);
    if (node?.type === 'service' && !this.health().has(node.health ?? 'Unknown')) this.health.set(new Set(ALL_HEALTH));
    if (focus || this.crowded()) { this.focusedFor = id; this.focus.set(true); }
    this.picked.emit({ node: id, edge: null });
    setTimeout(() => this.centre(id));
  }

  protected foldAll() { this.collapse.set(new Set(FOLDABLE.map(t => t.type))); }

  protected drawAnyway() { this.forced.set(true); }

  protected toggle(set: typeof this.health, ...values: string[]) {
    const next = new Set(set());
    for (const v of values) { if (next.has(v)) next.delete(v); else next.add(v); }
    set.set(next);
  }

  /** Arrow keys: right to a node it calls, left to one calling it, up and down within the column. Enter centres; Escape clears. */
  protected key(event: KeyboardEvent) {
    const cy = this.cy;
    if (!cy) return;
    if (event.key === 'Escape') { this.picked.emit({ node: null, edge: null }); event.preventDefault(); return; }
    const current = this.selectedNode() ? cy.getElementById(this.selectedNode()!.id) : null;
    if (event.key === 'Enter') { if (current?.length) this.centre(current.id()); event.preventDefault(); return; }
    if (!['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown'].includes(event.key)) return;
    event.preventDefault();
    const nodes = cy.nodes().toArray();
    if (!nodes.length) return;
    const by = (a: { position(): { x: number; y: number } }, b: { position(): { x: number; y: number } }) => a.position().y - b.position().y;
    let next;
    if (!current?.length) {
      next = [...nodes].sort((a, b) => a.position().x - b.position().x || by(a, b))[0];
    } else if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
      const neighbours = (event.key === 'ArrowRight' ? current.outgoers('node') : current.incomers('node')).nodes().toArray();
      next = neighbours.sort((a, b) => Math.abs(a.position().y - current.position().y) - Math.abs(b.position().y - current.position().y))[0];
    } else {
      const column = nodes.filter(n => n.position().x === current.position().x).sort(by);
      next = column[column.findIndex(n => n.id() === current.id()) + (event.key === 'ArrowDown' ? 1 : -1)];
    }
    if (next) { this.picked.emit({ node: next.id(), edge: null }); this.centre(next.id(), false); }
  }

  private centre(id: string, zoom = true) {
    const element = this.cy?.getElementById(id);
    if (!element?.length) return;
    if (zoom && this.cy!.zoom() < 1) this.cy!.zoom({ level: 1, position: element.position() });
    this.cy!.center(element);
  }

  /** The whole graph in view, never past its own size (a small chain isn't blown up). */
  fit() {
    const cy = this.cy;
    if (!cy) return;
    // fit() keeps within the zoom limits: 1 while fitting, so a small chain isn't blown up; zooming in by hand goes further.
    cy.maxZoom(1);
    cy.fit(undefined, PADDING);
    cy.maxZoom(4);
  }

  /** Everything back as it was: no filter, folding, search, focus or selection, Overview, the whole graph in view. */
  reset() {
    clearTimeout(this.queryTimer);
    this.typed.set('');
    this.query.set('');
    this.health.set(new Set(ALL_HEALTH));
    this.collapse.set(new Set());
    this.focus.set(false);
    this.depth.set(2);
    this.forced.set(false);
    this.focusedFor = null;
    this.mode.set('overview');
    this.picked.emit({ node: null, edge: null });
    this.drawn = '';
    this.draw();
  }

  private color(token: string) { return themeColor(token, this.canvas().nativeElement); }

  /** The graph's look, in the app's theme colours: neutral cards, the semantic colours for health and errors only. */
  private graphStyle() {
    const [text, muted, surface, selected, bad] = [this.color('text'), this.color('muted'), this.color('surface'), this.color('accent'), this.color('bad')];
    const font = getComputedStyle(this.canvas().nativeElement).fontFamily;
    this.canvas().nativeElement.dataset['font'] = font;
    const size = parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--jc-font-xs')) || 11;
    return [
      // A card: the name, then health (or kind); its border in its kind's colour. Text too small to read isn't drawn.
      { selector: 'node', style: {
        shape: 'round-rectangle', width: CARD.width, height: CARD.height, 'background-color': surface, 'border-width': 1.5, 'border-color': 'data(color)',
        label: 'data(label)', 'font-family': font, 'font-size': size, color: text, 'text-valign': 'center', 'text-halign': 'center',
        'text-wrap': 'wrap', 'text-max-width': `${CARD.width - 8}px`, 'line-height': 1.35, 'min-zoomed-font-size': 6 } },
      // A kind's shape: a barrel for a database, a cut-corner card for a destination.
      { selector: 'node[type = "database"]', style: { shape: 'barrel' } },
      { selector: 'node[type = "messaging-destination"]', style: { shape: 'cut-rectangle' } },
      // Health as a tint behind the text (the mark and the word say it too): degraded amber, failing red with a thicker border.
      { selector: 'node[level = "warn"]', style: { 'background-color': this.color('warn'), 'background-opacity': 0.14 } },
      { selector: 'node[level = "bad"]', style: { 'border-width': 3, 'background-color': bad, 'background-opacity': 0.14 } },
      { selector: 'node.jc-hover', style: { 'border-width': 3 } },
      { selector: 'node.jc-match', style: { 'border-color': selected, 'border-width': 3 } },
      { selector: 'edge', style: {
        width: 1.5, 'curve-style': 'taxi', 'taxi-direction': 'rightward', 'taxi-turn': '50%', 'taxi-radius': 8,
        'target-arrow-shape': 'triangle', 'arrow-scale': 0.9, 'line-color': muted, 'target-arrow-color': muted,
        label: 'data(figures)', 'font-family': font, 'font-size': size, color: text, 'min-zoomed-font-size': 6,
        'text-background-color': surface, 'text-background-opacity': 0.95, 'text-background-padding': '2px', 'text-background-shape': 'round-rectangle' } },
      { selector: 'edge[routed = "y"]', style: {
        'curve-style': 'segments', 'edge-distances': 'node-position', 'segment-weights': 'data(weights)', 'segment-distances': 'data(distances)',
        'segment-radius': 8 } },
      // A self-call: a loop on the card's top right.
      { selector: 'edge[self = "y"]', style: { 'curve-style': 'bezier', 'loop-direction': '0deg', 'loop-sweep': '-50deg', 'control-point-step-size': 110 } },
      // The dash alone says "inferred"; the colour stays the text-muted one (a border colour is 1.3:1 on the surface, below the 3:1 a graphic needs).
      { selector: 'edge[confidence = "inferred"]', style: { 'line-style': 'dashed', 'line-color': muted, 'target-arrow-color': muted } },
      { selector: 'edge[kind = "integration"]', style: {
        'line-style': 'dotted', width: 2, 'line-color': this.color('series-2'), 'target-arrow-color': this.color('series-2') } },
      { selector: 'edge[kind = "via"]', style: { 'line-style': 'dashed', 'line-dash-pattern': [10, 3, 2, 3], width: 1.5 } },
      { selector: 'edge[traffic = "warn"]', style: { 'line-color': this.color('warn'), 'target-arrow-color': this.color('warn'), width: 2.5 } },
      { selector: 'edge[traffic = "bad"]', style: { 'line-color': bad, 'target-arrow-color': bad, width: 2.5 } },
      { selector: 'edge[traffic = "idle"]', style: { opacity: 0.4 } },
      // The selection's chain: lit edges thicker and drawn above, the rest faded; a selected or hovered edge shows its relation.
      { selector: 'edge.jc-lit', style: { width: 2.5, 'z-index': 10 } },
      { selector: 'edge:selected, edge.jc-hover', style: { label: (e: { data(k: string): string }) => e.data('figures') || e.data('relation'), 'z-index': 11 } },
      { selector: '.jc-dim', style: { opacity: 0.18 } },
      { selector: ':selected', style: { 'line-color': selected, 'target-arrow-color': selected, 'border-color': selected, 'border-width': 3 } },
    ] as StylesheetJson;
  }

  /**
   * The canvas fills what is left of the shell's content box below its own top, so the graph starts and ends on the first screen however
   * many lines the controls wrap to (#464); never under 320px. Measured again when the box or anything above the canvas changes size.
   */
  private watchSize(): void {
    const box = this.canvas().nativeElement;
    const content = box.closest<HTMLElement>('.juice-shell__content');
    if (!content || typeof ResizeObserver === 'undefined') return;
    const fit = () => {
      const top = box.getBoundingClientRect().top - content.getBoundingClientRect().top + content.scrollTop;
      box.style.height = `${Math.max(320, Math.floor(content.clientHeight - top - 16))}px`;
    };
    this.sizeWatch = new ResizeObserver(fit);
    this.sizeWatch.observe(content);
    this.sizeWatch.observe(this.host.nativeElement);
    fit();
  }

  ngOnDestroy() {
    this.destroyed = true;
    clearTimeout(this.queryTimer);
    clearTimeout(this.resizeTimer);
    this.resizeWatch?.disconnect();
    this.sizeWatch?.disconnect();
    this.cy?.destroy();
  }
}

