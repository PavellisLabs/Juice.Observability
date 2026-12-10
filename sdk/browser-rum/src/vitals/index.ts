import type { Attributes } from '@opentelemetry/api';
import { onCLS, onFCP, onINP, onLCP, onTTFB, type Metric } from 'web-vitals';
import { RumAttributes } from '../attributes.js';

/** Core Web Vitals, FCP and TTFB as web-vitals reports them: milliseconds, and CLS as its unitless score. */
export function watchVitals(emit: (attributes: Attributes) => void): void {
  const report = (m: Metric) => emit({ [RumAttributes.VitalName]: m.name, [RumAttributes.VitalValue]: m.value, [RumAttributes.VitalRating]: m.rating });
  for (const on of [onLCP, onINP, onCLS, onFCP, onTTFB]) on(report);
}
