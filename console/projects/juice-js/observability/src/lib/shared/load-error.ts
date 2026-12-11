import { ChangeDetectionStrategy, Component, DestroyRef, inject, input, output } from '@angular/core';
import { JuiceButton } from '@juice-js/ui';

/**
 * What a panel or list shows when its read failed, in place of its rows and its empty sentence: "Couldn't load
 * <what>", the reason, and a Retry button. A failed read is not an empty one, so nothing derived from it (a count, a
 * "nothing firing") is shown next to it. Pages pass `problemText(resource.error())` as `detail` and reload on `retry`.
 */
@Component({
  selector: 'jc-load-error',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton],
  template: `
    <div class="jc-load-error" role="alert" data-testid="load-error">
      <p class="jc-error"><strong>Couldn't load {{ what() }}.</strong>@if (detail()) { <span> {{ detail() }}</span> }</p>
      <button juiceButton type="button" data-testid="load-error-retry" (click)="retried = true; retry.emit()">Retry</button>
    </div>`,
})
export class LoadError {
  /** The thing that failed to load, as it reads in "Couldn't load …": "service health", "alerts". */
  readonly what = input.required<string>();
  /** Why, from the request's problem text; may be empty. */
  readonly detail = input('');
  readonly retry = output<void>();
  /** Where focus goes when a Retry worked and took this, its button with it, away (a heading with tabindex -1); else it would fall to the page. */
  readonly focusAfter = input<HTMLElement | null>(null);
  protected retried = false;

  constructor() {
    inject(DestroyRef).onDestroy(() => {
      const to = this.focusAfter();
      if (this.retried && to) setTimeout(() => { if (!document.activeElement || document.activeElement === document.body) to.focus(); });
    });
  }
}
