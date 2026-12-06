import { formatSpan, formatTime, formatValue, humanise, isIsoTimestamp, templateLabel, templateUnit } from './format';

/** One line of an alert's evidence: what to show as its name and value; `key` is the API's own key, kept as the row's title. */
export interface EvidenceRow { key: string; label: string; value: string }

/** The keys that come first, in this order; every other key follows, A to Z. */
// A baseline alert's (W-53) after the threshold: its normal and how far from it, then how it was learned.
const FIRST = ['template', 'condition', 'value', 'threshold', 'recoveryThreshold', 'centre', 'spread', 'k', 'floor', 'direction', 'bucket', 'timeZone',
  'seasonality', 'history', 'baselineSamples', 'baselineComputedAt', 'window', 'from', 'to'];
/** Keys whose row label isn't the key in words. */
const LABELS: Record<string, string> = { centre: 'Normal', spread: 'Spread', k: 'Deviations', history: 'Learned over (days)', baselineSamples: 'Learned from (values)', baselineComputedAt: 'Normal computed', thresholdSource: 'Threshold from' };

/** A whole number with thousands separators; anything else as it was given. */
function grouped(text: string): string {
  return /^\d{1,15}$/.test(text.trim()) ? Number(text).toLocaleString('en-US') : text;
}

/** A number the API wrote in text, with its unit; text that isn't a finite number is '—' (no data is not zero). */
function measured(text: string, unit: ReturnType<typeof templateUnit>): string {
  return text.trim() === '' ? '—' : formatValue(Number(text), unit);
}

/**
 * An alert's evidence (the rule evaluator's `evidence` map) as rows a person reads: the template by its name, the numbers with their unit
 * (`metricUnit` for a MetricThreshold rule), the window as a duration, the times with their zone. Unknown keys are kept, humanised, with their value as given.
 */
export function evidenceRows(evidence: Record<string, string> | null | undefined, metricUnit?: string | null): EvidenceRow[] {
  const map = evidence ?? {};
  const unit = templateUnit(map['template'] ?? '', metricUnit);
  const rank = (key: string) => { const i = FIRST.indexOf(key); return i < 0 ? FIRST.length : i; };
  return Object.keys(map)
    .sort((a, b) => rank(a) - rank(b) || a.localeCompare(b))
    .map((key): EvidenceRow => {
      const raw = String(map[key] ?? '');
      let value: string;
      switch (key) {
        case 'template': value = templateLabel(raw); break;
        case 'threshold': case 'recoveryThreshold': case 'value': case 'centre': case 'spread': case 'floor': value = measured(raw, unit); break;
        case 'window': case 'grace': value = formatSpan(raw) === '—' ? raw : formatSpan(raw); break;
        case 'condition': case 'kind': case 'direction': case 'seasonality': case 'thresholdSource': value = humanise(raw); break;
        case 'samples': case 'baselineSamples': value = grouped(raw); break;
        default: value = isIsoTimestamp(raw) ? formatTime(raw, 'second') : raw;   // from, to, lastEvidence, lastSuccess: the viewer's zone
      }
      return { key, label: LABELS[key] ?? humanise(key), value };
    });
}
