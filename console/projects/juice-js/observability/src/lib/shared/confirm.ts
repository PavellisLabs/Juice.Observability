import { ChangeDetectionStrategy, Component, effect, input, output, signal, untracked } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';

/**
 * A destructive action in two steps, in place: the button, then "<question> [Confirm] [Keep]". The parent runs the action on `confirmed`, sets `busy`
 * while it is in flight and clears it after. `confirmed` fires once per opening, so a double click is one request. The confirm closes when `busy` goes
 * from true to false, so a failure leaves the page's own error visible and the confirm closed.
 */
@Component({
  selector: 'jc-confirm',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule],
  template: `
    @if (!open()) {
      <button mat-stroked-button type="button" [attr.data-testid]="testid()" [disabled]="disabled() || busy()"
        [attr.aria-describedby]="describedBy()" (click)="start()">{{ label() }}</button>
    } @else {
      <span class="jc-confirm" role="group" [attr.aria-label]="label()">
        @if (question()) { <span class="jc-small">{{ question() }}</span> }
        <button mat-flat-button type="button" [attr.data-testid]="testid() + '-confirm'" [disabled]="busy()" (click)="confirm()">{{ confirmLabel() || label() }}</button>
        <button mat-button type="button" [attr.data-testid]="testid() + '-keep'" [disabled]="busy()" (click)="keep()">{{ keepLabel() }}</button>
      </span>
    }`,
})
export class InlineConfirm {
  /** The first button: "End now". */
  readonly label = input.required<string>();
  /** Shown with the second step: "End this silence now?". */
  readonly question = input('');
  /** The confirming button; the label by default. */
  readonly confirmLabel = input<string>();
  readonly keepLabel = input('Keep');
  /** The parent's in-flight flag: every button is disabled while it is true. */
  readonly busy = input(false);
  /** E.g. the user lacks the role: the first button is disabled. */
  readonly disabled = input(false);
  readonly describedBy = input<string | null>(null);
  /** The buttons' `data-testid`: `<testid>`, `<testid>-confirm`, `<testid>-keep`. */
  readonly testid = input.required<string>();
  readonly confirmed = output<void>();

  protected readonly open = signal(false);
  private fired = false;
  private wasBusy = false;

  constructor() {
    effect(() => {
      const busy = this.busy();
      const disabled = this.disabled();
      untracked(() => {
        if ((this.wasBusy && !busy) || disabled) this.close();
        this.wasBusy = busy;
      });
    });
  }

  protected start() {
    if (this.disabled() || this.busy()) return;
    this.fired = false;
    this.open.set(true);
  }

  protected confirm() {
    if (this.fired || this.busy() || this.disabled()) return;
    this.fired = true;
    this.confirmed.emit();
  }

  protected keep() {
    if (!this.busy()) this.close();
  }

  private close() {
    this.open.set(false);
    this.fired = false;
  }
}
