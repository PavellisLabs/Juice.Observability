import { loadErrorText, problemText } from '../../projects/juice-js/observability/src/lib/shared/telemetry';

// #210: only a 429 reads as rate limiting; a bare 503 (a proxy, or the API down behind it) says the service is unavailable.
describe('#210: bare status wording', () => {
  it('429 is load, a bare 503 is unavailable, and the API\'s own problem title wins over both', () => {
    for (const read of [problemText, loadErrorText]) {
      expect(read({ status: 429 })).toContain('Busy, try again');
      expect(read({ status: 503 })).toBe('Service unavailable: try again in a moment.');
      expect(read({ status: 503, error: { title: 'Busy, try again' } })).toContain('Busy, try again');
    }
  });
});
