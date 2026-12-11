import { ChangeDetectionStrategy, Component, DestroyRef, ElementRef, inject, input, signal, viewChild } from '@angular/core';
import { JuiceIcon } from '@juice-js/icons';
import { JuiceIconButton, JuiceTooltip } from '@juice-js/ui';
import { copyText } from './format';
import { OBSERVABILITY_ICON_PROVIDERS } from './icons';

/**
 * A button that copies an ID (a trace's, say) without opening what its row links to. Where the browser has no clipboard API (plain HTTP at a LAN
 * address), it shows the ID selected instead and says to press Ctrl+C (⌘C on a Mac). The outcome is said politely and shows ("Copied", with no tooltip over the row meanwhile), and clears after a moment.
 */
@Component({
  selector: 'jc-copy-id',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceIcon, JuiceIconButton, JuiceTooltip],
  providers: OBSERVABILITY_ICON_PROVIDERS,
  template: `
    <button juiceIconButton type="button" [attr.aria-label]="'Copy ' + what()" [juiceTooltip]="'Copy ' + what()" [juiceTooltipDisabled]="state() === 'copied'" data-testid="copy-id" (click)="copy($event)">
      <juice-icon [name]="state() === 'copied' ? 'check' : 'content_copy'" />
    </button>
    <span #shown class="jc-mono jc-small" [class.jc-sr-only]="state() !== 'selected'">{{ value() }}</span>
    <!-- Seen too, in a width kept for it, so the row doesn't shift when it shows and clears. -->
    <span class="jc-small jc-copy-done" aria-hidden="true">{{ state() === 'copied' ? 'Copied' : '' }}</span>
    <span class="jc-sr-only" role="status" data-testid="copy-id-status">{{ state() === 'copied' ? 'Copied' : state() === 'selected' ? 'Selected: press Ctrl+C / ⌘C to copy' : '' }}</span>`,
})
export class CopyId {
  readonly value = input.required<string>();
  /** What the ID is, for the label: "trace ID". */
  readonly what = input('ID');
  protected readonly state = signal<'' | 'copied' | 'selected'>('');
  private readonly shown = viewChild.required<ElementRef<HTMLElement>>('shown');
  private timer?: ReturnType<typeof setTimeout>;
  constructor() { inject(DestroyRef).onDestroy(() => clearTimeout(this.timer)); }

  protected async copy(event: Event) {
    event.stopPropagation();
    this.state.set(await copyText(this.value(), this.shown().nativeElement));
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.state.set(''), 4000);
  }
}
