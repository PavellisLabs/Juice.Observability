import { ChangeDetectionStrategy, Component, ElementRef, computed, effect, inject, input, output, signal, untracked } from '@angular/core';

/**
 * A live list's reserved line for newer rows: "3 new traces · show" instead of rows sliding in under the reader. Screen readers hear
 * it when it first appears and when it reaches the cap, not on every refresh. After "show" the focus stays on the line, which says
 * the list is the latest.
 */
@Component({
  selector: 'jc-new-rows',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { class: 'jc-new-rows', tabindex: '-1' },
  template: `
    @if (count()) {
      <button type="button" class="jc-link-button" [attr.data-testid]="testid()" (click)="reveal()">{{ text() }} · show</button>
    } @else if (shown()) { <span class="jc-muted">Showing the latest.</span> }
    <span class="jc-sr-only" role="status">{{ said() }}</span>`,
})
export class NewRows {
  readonly count = input.required<number>();
  /** The most one read returns: at it, the count reads "200+". */
  readonly cap = input.required<number>();
  /** Singular and plural, e.g. ['trace', 'traces']. */
  readonly noun = input.required<readonly [string, string]>();
  readonly testid = input('');
  readonly show = output<void>();

  private readonly host: HTMLElement = inject(ElementRef).nativeElement;
  protected readonly shown = signal(false);
  protected readonly said = signal('');
  protected readonly text = computed(() => {
    const n = this.count();
    return `${n}${n >= this.cap() ? '+' : ''} new ${this.noun()[n === 1 ? 0 : 1]}`;
  });

  constructor() {
    let before = 0;
    effect(() => {
      const n = this.count();
      untracked(() => {
        if (n && (!before || (n >= this.cap() && before < this.cap()))) this.said.set(`${this.text()}.`);
        if (!n) this.said.set('');
        if (n) this.shown.set(false);
        before = n;
      });
    });
  }

  protected reveal(): void {
    this.shown.set(true);
    this.host.focus();
    this.show.emit();
  }
}
