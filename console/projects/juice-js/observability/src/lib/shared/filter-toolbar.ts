import { ChangeDetectionStrategy, Component, TemplateRef, input, output, signal } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { JuiceButton } from '@juice-js/ui';

/** An active filter, as a removable chip. `value` tells apart the chips of a filter with several values (one per attribute). */
export interface FilterChip { key: string; label: string; value?: string }

/**
 * A page's filters (page composition, pattern 3): the main search field first and widest, a few filters inline, the rest under
 * "More filters" (a row that opens under the toolbar; the button shows how many of them are set), and every active filter as a chip that removes it, with Clear all. The page
 * applies a change as it happens (no Search button) and keeps every filter in the URL.
 *
 *     <jc-filter-toolbar label="Filter traces" [more]="more" [moreCount]="n" [chips]="chips()" (remove)="…" (clear)="…">
 *       <input jcFilterSearch juiceInput type="search" …>   the main search
 *       <juice-select …>…</juice-select>                     inline filters
 *     </jc-filter-toolbar>
 *     <ng-template #more>…fields…</ng-template>
 */
@Component({
  selector: 'jc-filter-toolbar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton, NgTemplateOutlet],
  template: `
    <div class="jc-ft" role="search" [attr.aria-label]="label()">
      <div class="jc-ft-search"><ng-content select="[jcFilterSearch]" /></div>
      <ng-content />
      @if (more()) {
        <button juiceButton variant="ghost" type="button" data-testid="filters-more" aria-controls="jc-ft-more" [attr.aria-expanded]="open()" (click)="open.set(!open())">
          {{ open() ? 'Fewer filters' : 'More filters' }}@if (moreCount() && !open()) {<span class="jc-ft-count"> · {{ moreCount() }}</span>}</button>
      }
    </div>
    @if (open() && more(); as panel) { <div class="jc-ft-more" id="jc-ft-more"><ng-container [ngTemplateOutlet]="panel" /></div> }
    @if (chips().length) {
      <div class="jc-ft-chips" data-testid="filter-chips">
        @for (c of chips(); track c.key + '=' + (c.value ?? '')) {
          <span class="jc-chip" data-testid="filter-chip">{{ c.label }}<button type="button" [attr.aria-label]="'Remove ' + c.label" (click)="remove.emit(c)">×</button></span>
        }
        <button juiceButton variant="ghost" size="sm" type="button" data-testid="filters-clear" (click)="clear.emit()">Clear all</button>
      </div>
    }`,
})
export class FilterToolbar {
  /** The search landmark's name, e.g. "Filter traces". */
  readonly label = input.required<string>();
  /** The fields under "More filters"; none: no button. */
  readonly more = input<TemplateRef<unknown> | null>(null);
  /** How many of those are set, shown on the button. */
  readonly moreCount = input(0);
  readonly chips = input<FilterChip[]>([]);
  readonly remove = output<FilterChip>();
  readonly clear = output<void>();
  protected readonly open = signal(false);
}
