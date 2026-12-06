import { TestBed } from '@angular/core/testing';
import { PluralPipe } from '../../projects/juice-js/observability/src/lib/shared/format';

// #209: "1 services" in the Overview and the Trace header; every count's noun now comes from the locale's plural rule.
describe('#209: jcPlural', () => {
  const pipe = () => TestBed.runInInjectionContext(() => new PluralPipe());
  it('one is singular; zero, many and a missing count are plural; an irregular plural is given', () => {
    expect([1, 0, 2, null].map(n => pipe().transform(n, 'service'))).toEqual(['service', 'services', 'services', 'services']);
    expect(pipe().transform(3, 'entry', 'entries')).toBe('entries');
  });
});
