import { ChangeDetectionStrategy, Component, effect, inject, input, linkedSignal } from '@angular/core';
import type { Meta, StoryObj } from '@storybook/angular';
import { ThemeService } from '@juice-js/ui/theme';
import { DependencyGraph, GraphPick } from '../../projects/juice-js/observability/src/lib/shared/dependency-graph';
import * as f from './topology-fixtures';

/** The graph as the Dependencies page hosts it: the selection held here (the page keeps it in the URL), the theme from the toolbar. */
@Component({
  selector: 'sb-graph',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [DependencyGraph],
  template: `
    <jc-dependency-graph [nodes]="fixture().nodes" [edges]="fixture().edges" [stats]="fixture().stats" [windowSeconds]="3600"
      [selected]="selected()" [notices]="notices()" (picked)="pick($event)" />
    <p class="jc-muted jc-small" data-testid="story-selected">Selected: {{ selected() ?? 'nothing' }}</p>`,
})
class GraphStory {
  readonly fixture = input.required<f.Fixture>();
  readonly initial = input<string | null>(null);
  readonly notices = input<string[]>([]);
  readonly mode = input<'light' | 'dark'>('light');
  protected readonly selected = linkedSignal(() => this.initial());
  private readonly theme = inject(ThemeService);

  constructor() {
    effect(() => this.theme.setMode(this.mode()));
  }

  protected pick(p: GraphPick) { this.selected.set(p.node ?? p.edge); }
}

const meta: Meta<GraphStory> = {
  title: 'Observability/Dependency graph',
  component: GraphStory,
  parameters: { layout: 'fullscreen' },
  // The toolbar's mode goes to ThemeService, as the Console's theme switch does.
  render: (args, context) => ({ props: { ...args, mode: context.globals['mode'] } }),
  decorators: [story => ({ ...story(), styles: [':host { display: block; padding: 12px 20px; }'] })],
};
export default meta;
type Story = StoryObj<GraphStory>;

const of = (fixture: f.Fixture, extra: Partial<GraphStory> = {}): Story => ({ args: { fixture, ...extra } as never });

export const Linear = of(f.linear());
export const Branching = of(f.branching());
export const MultipleUpstream = of(f.multipleUpstream(), { initial: 'payments' } as never);
export const MultipleDownstream = of(f.multipleDownstream());
export const Complex40 = of(f.layered(40, 3));
export const Cyclic = of(f.cyclic());
export const MixedHealth = of(f.mixedHealth());
export const LongNames = of(f.longNames());
export const SharedDatabase = of(f.sharedDatabase());
export const Deep = of(f.deep());
export const Wide = of(f.wide());
export const Empty = of(f.empty());
export const Nodes10 = of(f.layered(8, 5));
export const Nodes50 = of(f.layered(38, 5, { cycles: 1 }));
export const Nodes100 = of(f.layered(75, 5, { cycles: 2 }));
/** Too large to read when fitted: the graph offers ways in instead of an unreadable picture. */
export const Nodes200 = of(f.layered(150, 5, { cycles: 3 }));
/** A link to a node in a graph too large: its chain is drawn, the selection kept. */
export const Nodes200Selected = of(f.layered(150, 5, { cycles: 3 }), { initial: 'svc-070' } as never);
export const Truncated = of(f.layered(30, 9), {
  notices: ['Incomplete topology: only the most recently seen edges were returned, so older dependencies (and nodes seen only through them) are missing. Choose an environment to narrow it.'],
} as never);
