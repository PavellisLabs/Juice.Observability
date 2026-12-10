import { describe, expect, it, vi } from 'vitest';

type Report = (m: { name: string; value: number; rating: string }) => void;
const reporters: Record<string, Report> = {};
vi.mock('web-vitals', () => Object.fromEntries(['LCP', 'INP', 'CLS', 'FCP', 'TTFB'].map(n => [`on${n}`, (r: Report) => { reporters[n] = r; }])));

const { watchVitals } = await import('../src/vitals/index');
const { errorAttributes, mask } = await import('../src/errors/index');

describe('vitals', () => {
  it('vital_values_in_milliseconds_cls_unitless', () => {
    const seen: Record<string, unknown>[] = [];
    watchVitals(a => seen.push(a));
    // web-vitals reports LCP, INP, FCP and TTFB in milliseconds and CLS as a unitless score: the SDK sends them as they are.
    reporters.LCP({ name: 'LCP', value: 2512.4, rating: 'needs-improvement' });
    reporters.CLS({ name: 'CLS', value: 0.12, rating: 'needs-improvement' });
    reporters.TTFB({ name: 'TTFB', value: 180, rating: 'good' });
    expect(seen).toEqual([
      { 'juice.rum.vital.name': 'LCP', 'juice.rum.vital.value': 2512.4, 'juice.rum.vital.rating': 'needs-improvement' },
      { 'juice.rum.vital.name': 'CLS', 'juice.rum.vital.value': 0.12, 'juice.rum.vital.rating': 'needs-improvement' },
      { 'juice.rum.vital.name': 'TTFB', 'juice.rum.vital.value': 180, 'juice.rum.vital.rating': 'good' },
    ]);
    expect(Object.keys(reporters).sort()).toEqual(['CLS', 'FCP', 'INP', 'LCP', 'TTFB']);
  });
});

describe('errors', () => {
  it('masks credentials and personal data in messages', () => {
    const jwt = 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl';
    expect(mask(`GET https://api.example.com/x?token=abc#frag failed: Authorization: Bearer abcdefgh123 ${jwt} from 10.0.0.12 key a1b2c3d4e5f6a7b8c9d0e1f2a3 by jane.doe@example.com`, 1024))
      .toBe('GET https://api.example.com/x failed: Authorization: Bearer *** ***jwt*** from ***ip*** key ***token*** by ***email***');
    expect(mask('handleSubmitButtonClickEventListener', 1024)).toBe('handleSubmitButtonClickEventListener');
    expect(mask('x'.repeat(2000), 1024)).toHaveLength(1024);
  });

  it('describes an error, a rejection and a thrown value', () => {
    const error = new TypeError('bad');
    expect(errorAttributes('error', error)).toMatchObject({ 'juice.rum.error.kind': 'error', 'exception.type': 'TypeError', 'exception.message': 'bad' });
    expect(errorAttributes('error', error)['exception.stacktrace']).toContain('TypeError: bad');
    expect(errorAttributes('unhandledrejection', 'nope')).toEqual({ 'juice.rum.error.kind': 'unhandledrejection', 'exception.type': 'string',
      'exception.message': 'nope' });
    expect(errorAttributes('error', new Error('x'.repeat(10000)))['exception.stacktrace']).toHaveLength(8192);
  });
});
