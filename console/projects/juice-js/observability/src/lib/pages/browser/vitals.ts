import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';

/** Core Web Vitals thresholds (web.dev): good at or under the first, poor over the second. */
const THRESHOLDS: Record<string, [number, number]> = { lcp: [2500, 4000], inp: [200, 500], cls: [0.1, 0.25] };

export type VitalRating = 'good' | 'needs-improvement' | 'poor';

export function rateVital(vital: string, value: number | null | undefined): VitalRating | null {
  const t = THRESHOLDS[vital];
  if (value == null || !t) return null;
  return value <= t[0] ? 'good' : value <= t[1] ? 'needs-improvement' : 'poor';
}

/** A vital's p75 as text: ms for LCP and INP, a plain score for CLS, a dash for none. */
export function formatVital(vital: string, value: number | null | undefined): string {
  if (value == null) return '—';
  return vital === 'cls' ? value.toFixed(2) : `${Math.round(value)} ms`;
}

export const RATING_TEXT: Record<VitalRating, string> = { good: 'Good', 'needs-improvement': 'Needs improvement', poor: 'Poor' };
/** The badge class of a rating, as health badges colour states; the rating's text is always beside it. */
export const RATING_CLASS: Record<VitalRating, string> = { good: 'jc-health-healthy', 'needs-improvement': 'jc-health-degraded', poor: 'jc-health-unhealthy' };

/** A vital's p75 with its rating in words (never colour alone). */
@Component({
  selector: 'jc-vital',
  changeDetection: ChangeDetectionStrategy.OnPush,
  template: `{{ text() }} @if (rating(); as r) { <span [class]="'jc-badge ' + ratingClass[r]" data-testid="vital-rating">{{ ratingText[r] }}</span> }`,
})
export class VitalValue {
  readonly vital = input.required<string>();
  readonly value = input<number | null>(null);
  protected readonly text = computed(() => formatVital(this.vital(), this.value()));
  protected readonly rating = computed(() => rateVital(this.vital(), this.value()));
  protected readonly ratingText = RATING_TEXT;
  protected readonly ratingClass = RATING_CLASS;
}
