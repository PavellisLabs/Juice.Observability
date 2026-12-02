import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';

/** A body past this many lines, or this many characters, is shown clamped with a Show more button. */
export const LOG_BODY_LINES = 3;
export const LOG_BODY_CHARS = 240;

/** Whether a message body is long enough to be clamped (more than {@link LOG_BODY_LINES} lines, or {@link LOG_BODY_CHARS} characters). */
export function isLongBody(body: string | null | undefined): boolean {
  const text = body ?? '';
  return text.length > LOG_BODY_CHARS || text.split('\n').length > LOG_BODY_LINES;
}

let nextId = 0;

/**
 * A log message: a few lines, and for a longer one a real Show more / Show less button (keyboard operable, aria-expanded) that opens the whole body in
 * place. There is no inner scroll box: the open body wraps (a long unbroken token too) and the page scrolls. The text stays selectable either way.
 */
@Component({
  selector: 'jc-log-body',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `<pre class="jc-body" [id]="uid" [class.jc-body-clamped]="long() && !open()">{{ body() }}@if (truncated()) {…}</pre>
    @if (long()) {
      <button type="button" class="jc-link-button" data-testid="log-body-toggle" [attr.aria-expanded]="open()" [attr.aria-controls]="uid"
        [attr.aria-label]="(open() ? 'Show less of' : 'Show more of') + ' this log message'" (click)="toggle($event)">{{ open() ? 'Show less' : 'Show more' }}</button>
    }`,
})
export class LogBody {
  readonly body = input.required<string>();
  /** The API cut the body at its limit: an ellipsis follows it. */
  readonly truncated = input(false);
  protected readonly uid = `jc-log-body-${++nextId}`;
  protected readonly open = signal(false);
  protected readonly long = computed(() => isLongBody(this.body()));
  /** Opens or closes the body; the click stops here, so a row that selects on click (the trace's logs) does not select for it. */
  protected toggle(event: Event) { event.stopPropagation(); this.open.update(o => !o); }
}
