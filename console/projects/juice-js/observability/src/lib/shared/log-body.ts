import { ChangeDetectionStrategy, Component, computed, input, signal } from '@angular/core';
import { KeyValueTable } from './ui';

/** A body past this many lines, or this many characters, is shown clamped with a Show more button. */
export const LOG_BODY_LINES = 3;
export const LOG_BODY_CHARS = 240;
/** A filled body is cut at this many characters: the values come from telemetry, and many placeholders must not multiply them. */
export const LOG_FILL_MAX = 4096;

/** Whether a message body is long enough to be clamped (more than {@link LOG_BODY_LINES} lines, or {@link LOG_BODY_CHARS} characters). */
export function isLongBody(body: string | null | undefined): boolean {
  const text = body ?? '';
  return text.length > LOG_BODY_CHARS || text.split('\n').length > LOG_BODY_LINES;
}

/**
 * Fills the `{Name}`, `{Name:format}` and `{Name,align}` placeholders of a message template from the log's attributes, in one pass (a value is never
 * scanned again). An unknown key (exact, case-sensitive) or an unclosed token stays as written, and a body with nothing to fill is returned unchanged
 * (a JSON body is not a template). Once something is filled, `{{` is a literal brace, and so is `}}` after one. The result is cut at {@link LOG_FILL_MAX}.
 */
export function fillTemplate(body: string, attributes: Record<string, string>): string {
  let out = '';
  let filled = false;
  let escaped = false;
  for (let i = 0; i < body.length; i++) {
    const c = body[i];
    if (body[i + 1] === c && (c === '{' || (c === '}' && escaped))) { out += c; escaped = true; i++; continue; }
    const end = c === '{' ? body.indexOf('}', i) : -1;
    if (end > 0) {
      const key = body.slice(i + 1, end).split(/[:,]/, 1)[0];
      if (Object.hasOwn(attributes, key)) {
        out += attributes[key]; filled = true; i = end;
        if (out.length > LOG_FILL_MAX) return `${out.slice(0, LOG_FILL_MAX)}… (truncated)`;
        continue;
      }
    }
    out += c;
  }
  return filled ? out : body;
}

let nextId = 0;

/**
 * A log message: a few lines, and for a longer one a real Show more / Show less button (keyboard operable, aria-expanded) that opens the whole body in
 * place. There is no inner scroll box: the open body wraps (a long unbroken token too) and the page scrolls. The text stays selectable either way.
 * The body's `{Name}` placeholders are filled from the attributes, and an Attributes button lists them all.
 */
@Component({
  selector: 'jc-log-body',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [KeyValueTable],
  template: `<pre class="jc-body" [id]="uid" [class.jc-body-clamped]="long() && !open()">{{ text() }}@if (truncated()) {…}</pre>
    @if (long()) {
      <button type="button" class="jc-link-button" data-testid="log-body-toggle" [attr.aria-expanded]="open()" [attr.aria-controls]="uid"
        [attr.aria-label]="(open() ? 'Show less of' : 'Show more of') + ' this log message'" (click)="toggle($event)">{{ open() ? 'Show less' : 'Show more' }}</button>
    }
    @if (count() > 0) {
      <button type="button" class="jc-link-button" data-testid="log-attrs-toggle" [attr.aria-expanded]="attrsOpen()" [attr.aria-controls]="attrsId"
        [attr.aria-label]="'Attributes (' + count() + ') of this log message'" (click)="toggleAttrs($event)">Attributes ({{ count() }})</button>
      @if (attrsOpen()) { <div [id]="attrsId" data-testid="log-attrs"><jc-kv [values]="attributes()" /></div> }
    }`,
})
export class LogBody {
  readonly body = input.required<string>();
  /** The API cut the body at its limit: an ellipsis follows it. */
  readonly truncated = input(false);
  /** The log's attributes: they fill the body's placeholders and are listed under Attributes. */
  readonly attributes = input<Record<string, string>>({});
  protected readonly uid = `jc-log-body-${++nextId}`;
  protected readonly attrsId = `${this.uid}-attrs`;
  protected readonly open = signal(false);
  protected readonly attrsOpen = signal(false);
  protected readonly text = computed(() => fillTemplate(this.body(), this.attributes()));
  protected readonly count = computed(() => Object.values(this.attributes()).filter(v => v).length);
  protected readonly long = computed(() => isLongBody(this.text()));
  /** Opens or closes the body; the click stops here, so a row that selects on click (the trace's logs) does not select for it. */
  protected toggle(event: Event) { event.stopPropagation(); this.open.update(o => !o); }
  protected toggleAttrs(event: Event) { event.stopPropagation(); this.attrsOpen.update(o => !o); }
}
