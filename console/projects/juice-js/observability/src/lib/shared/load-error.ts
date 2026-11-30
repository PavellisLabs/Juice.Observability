import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';

/**
 * What a panel or list shows when its read failed, in place of its rows and its empty sentence: "Couldn't load
 * <what>", the reason, and a Retry button. A failed read is not an empty one, so nothing derived from it (a count, a
 * "nothing firing") is shown next to it. Pages pass `problemText(resource.error())` as `detail` and reload on `retry`.
 */
@Component({
  selector: 'jc-load-error',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule],
  template: `
    <div class="jc-load-error" role="alert" data-testid="load-error">
      <p class="jc-error"><strong>Couldn't load {{ what() }}.</strong>@if (detail()) { <span> {{ detail() }}</span> }</p>
      <button mat-stroked-button type="button" data-testid="load-error-retry" (click)="retry.emit()">Retry</button>
    </div>`,
})
export class LoadError {
  /** The thing that failed to load, as it reads in "Couldn't load …": "service health", "alerts". */
  readonly what = input.required<string>();
  /** Why, from the request's problem text; may be empty. */
  readonly detail = input('');
  readonly retry = output<void>();
}
