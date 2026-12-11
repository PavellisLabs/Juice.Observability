import { ChangeDetectionStrategy, Component, EffectRef, Injector, afterNextRender, effect, inject, input, output, signal, untracked } from '@angular/core';
import { JuiceButton } from '@juice-js/ui';

/**
 * Waits for a resource's reload to finish, then calls `done`: for a handler that keeps its in-flight flag until the list it changed is current again
 * (so End now or Remove can't be clicked a second time while the old row is still shown). A resource that can't reload (no request) calls `done` at once.
 */
export function afterReload(resource: { reload(): boolean; isLoading(): boolean }, injector: Injector, done: () => void): void {
  const started = resource.reload();
  if (!started && !resource.isLoading()) { done(); return; }
  let finished = false;
  const ref: EffectRef = effect(() => {
    if (resource.isLoading() || finished) return;
    finished = true;
    untracked(done);
    queueMicrotask(() => ref.destroy());
  }, { injector });
}

/**
 * A destructive action in two steps, in place: the button, then "<question> [Confirm] [Keep]". The parent runs the action on `confirmed`, sets `busy`
 * while it is in flight and clears it after. `confirmed` fires once per opening, so a double click is one request. The confirm closes when `busy` goes
 * from true to false, so a failure leaves the page's own error visible and the confirm closed. A handler that returns without ever setting `busy` (a
 * synchronous refusal) closes it too, at the next render, so it can't stay open with nothing happening.
 */
@Component({
  selector: 'jc-confirm',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [JuiceButton],
  template: `
    @if (!open()) {
      @if (primary()) {
        <button juiceButton variant="primary" type="button" class="jc-primary-action" [attr.data-testid]="testid()" [disabled]="disabled() || busy()"
          [attr.aria-describedby]="describedBy()" (click)="start()">{{ label() }}</button>
      } @else {
        <button juiceButton type="button" [attr.data-testid]="testid()" [disabled]="disabled() || busy()"
          [attr.aria-describedby]="describedBy()" (click)="start()">{{ label() }}</button>
      }
    } @else {
      <span class="jc-confirm" role="group" [attr.aria-label]="label()" (keydown.escape)="escaped($event)">
        @if (question()) { <span class="jc-small">{{ question() }}</span> }
        <button juiceButton [variant]="danger() ? 'danger' : 'primary'" type="button" [attr.data-testid]="testid() + '-confirm'" [disabled]="busy()" (click)="confirm()">{{ confirmLabel() || label() }}</button>
        <button juiceButton variant="ghost" type="button" [attr.data-testid]="testid() + '-keep'" [disabled]="busy()" (click)="keep()">{{ keepLabel() }}</button>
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
  /** The first button is the page's one emphasised next step (a flat button) rather than a quiet one. */
  readonly primary = input(false);
  /** The confirming button is the danger style: an action that can't be undone. */
  readonly danger = input(false);
  /** The buttons' `data-testid`: `<testid>`, `<testid>-confirm`, `<testid>-keep`. */
  readonly testid = input.required<string>();
  /** Escape cancels the question (Keep). Off where the host handles Escape itself (the rule editor, which then focuses its form). */
  readonly escape = input(true);
  readonly confirmed = output<void>();

  private readonly injector = inject(Injector);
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

  /** Whether the question is showing. */
  isOpen(): boolean { return this.open(); }

  /** Opens the question from the parent (a shortcut such as Esc). */
  ask(): void {
    if (this.open()) return;
    this.start();
  }

  /** After a confirmed action failed: closes the question and focuses the first button again, so the focus isn't lost with it. */
  focusButton(): void {
    this.close();
    this.focus('');
  }

  /** Closes the question without asking anything (Keep). */
  dismiss(): void { this.keep(); }

  /** Opens the question with focus on Keep, the safe answer: the button that was clicked is gone, and focus must not fall to the page. */
  protected start() {
    if (this.disabled() || this.busy()) return;
    this.fired = false;
    this.open.set(true);
    this.focus('-keep');
  }

  protected confirm() {
    if (this.fired || this.busy() || this.disabled()) return;
    this.fired = true;
    this.confirmed.emit();
    // The parent's busy flag reaches this input at the next render. If it still isn't set then, the handler did nothing (it refused, or failed at once): close.
    afterNextRender(() => { if (this.open() && !this.busy() && !this.wasBusy) this.close(); }, { injector: this.injector });
  }

  protected escaped(event: Event) {
    if (!this.escape() || event.defaultPrevented) return;
    event.preventDefault();
    this.keep();
  }

  protected keep() {
    if (this.busy()) return;
    this.close();
    // Keep brings the trigger back: focus returns to it. (After a confirmed action the row may be gone; the page decides then.)
    this.focus('');
  }

  private focus(suffix: string) {
    afterNextRender(() => (document.querySelector(`[data-testid="${this.testid()}${suffix}"]`) as HTMLElement | null)?.focus(), { injector: this.injector });
  }

  private close() {
    this.open.set(false);
    this.fired = false;
  }
}
