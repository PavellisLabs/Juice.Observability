import { ChangeDetectionStrategy, Component, computed, forwardRef, input, signal } from '@angular/core';
import { AbstractControl, ControlValueAccessor, NG_VALIDATORS, NG_VALUE_ACCESSOR, ValidationErrors, Validator } from '@angular/forms';
import { MatFormFieldModule } from '@angular/material/form-field';
import { MatInputModule } from '@angular/material/input';

export type DurationUnit = 's' | 'min' | 'h' | 'd';
const FACTOR: Record<DurationUnit, number> = { s: 1, min: 60, h: 3600, d: 86_400 };
const UNIT_WORDS: Record<DurationUnit, string> = { s: 'seconds', min: 'minutes', h: 'hours', d: 'days' };
/** A plain decimal number, with an optional exponent: what `Number()` reads, less its "Infinity", hex and blank forms. */
const DECIMAL = /^[+-]?(\d+\.?\d*|\.\d+)(e[+-]?\d+)?$/i;

/**
 * A duration typed as a number and a unit. The form's value is SECONDS (a number, or null when empty or not a number). A value shows in the largest unit
 * that divides it exactly (120 is "2 min", 90 is "90 s"); changing the unit keeps the number typed ("5 s" to "5 min" is 300). Each field names itself
 * with `name`, which is the `data-field` the form's error summary focuses, and `describedBy` is the id of the form's message under it.
 */
@Component({
  selector: 'jc-duration',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatFormFieldModule, MatInputModule],
  providers: [
    { provide: NG_VALUE_ACCESSOR, useExisting: forwardRef(() => DurationInput), multi: true },
    { provide: NG_VALIDATORS, useExisting: forwardRef(() => DurationInput), multi: true },
  ],
  template: `
    <mat-form-field subscriptSizing="dynamic" class="jc-field-md jc-duration-field">
      <mat-label>{{ label() }}</mat-label>
      <input matInput type="text" inputmode="decimal" autocomplete="off" [name]="name()" [attr.data-field]="name()" [attr.data-testid]="testid()"
        [value]="text()" [disabled]="disabled()" (input)="typed($any($event.target).value)" (blur)="onTouched()"
        [attr.aria-invalid]="invalid() || error() ? 'true' : null" [attr.aria-describedby]="described()">
      <select matSuffix class="jc-duration-unit" [attr.aria-label]="label() + ' unit'" [disabled]="disabled()"
        (change)="unitChanged($any($event.target).value)">
        @for (u of choices(); track u) { <option [value]="u" [selected]="u === unit()">{{ u }}</option> }
      </select>
    </mat-form-field>
    @if (error()) { <div class="jc-field-error" role="alert" [id]="ownErrorId()" data-testid="duration-error">{{ error() }}</div> }`,
})
export class DurationInput implements ControlValueAccessor, Validator {
  readonly label = input.required<string>();
  readonly name = input.required<string>();
  readonly min = input(0);
  readonly units = input<readonly DurationUnit[]>(['s', 'min', 'h']);
  readonly invalid = input(false);
  readonly describedBy = input<string | null>(null);
  readonly testid = input<string | null>(null);

  protected readonly text = signal('');
  protected readonly unit = signal<DurationUnit>('s');
  protected readonly disabled = signal(false);
  protected readonly error = signal<string | null>(null);
  protected readonly choices = computed(() => [...this.units()].sort((a, b) => FACTOR[a] - FACTOR[b]));
  protected readonly ownErrorId = computed(() => `err-${this.name()}-duration`);
  protected readonly described = computed(() => [this.describedBy(), this.error() ? this.ownErrorId() : null].filter(Boolean).join(' ') || null);

  private current: number | null = null;
  private onChange: (v: number | null) => void = () => {};
  protected onTouched: () => void = () => {};
  private onValidatorChange: () => void = () => {};

  writeValue(seconds: number | null | undefined): void {
    const value = typeof seconds === 'number' && Number.isFinite(seconds) ? seconds : null;
    // The value this field just sent out is not news: what was typed stays (0.1 min is 6 s; showing "6 s" would move the field under the typist).
    if (value === this.current && (value !== null || this.text().trim() === '' || this.error())) return;
    this.current = value;
    this.error.set(null);
    if (value === null) { this.text.set(''); this.unit.set(this.choices()[0] ?? 's'); }
    else {
      const unit = (value === 0 ? undefined : [...this.choices()].reverse().find(u => value % FACTOR[u] === 0)) ?? this.choices()[0] ?? 's';
      this.unit.set(unit);
      this.text.set(String(value / FACTOR[unit]));
    }
    this.onValidatorChange();
  }

  registerOnChange(fn: (v: number | null) => void): void { this.onChange = fn; }
  registerOnTouched(fn: () => void): void { this.onTouched = fn; }
  setDisabledState(disabled: boolean): void { this.disabled.set(disabled); }
  registerOnValidatorChange(fn: () => void): void { this.onValidatorChange = fn; }
  validate(_: AbstractControl): ValidationErrors | null { return this.error() ? { duration: this.error() } : null; }

  protected typed(text: string) {
    if (this.disabled()) return;
    this.text.set(text);
    this.emit();
  }

  protected unitChanged(unit: string) {
    if (this.disabled() || !Object.hasOwn(FACTOR, unit)) return;
    this.unit.set(unit as DurationUnit);
    this.emit();
  }

  private emit() {
    const text = this.text().trim();
    let value: number | null = null;
    let error: string | null = null;
    if (text !== '') {
      const n = DECIMAL.test(text) ? Number(text) : Number.NaN;
      const seconds = Math.round(n * FACTOR[this.unit()]) + 0;   // + 0: no -0
      if (Number.isFinite(seconds) && n >= this.min()) value = seconds;
      else error = `Enter a number of ${UNIT_WORDS[this.unit()]}.`;
    }
    this.error.set(error);
    this.current = value;
    this.onChange(value);
    this.onValidatorChange();
  }
}
