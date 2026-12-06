import { LOCALE_ID } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { PluralPipe } from '../../projects/juice-js/observability/src/lib/shared/format';

// #209: "1 services" in the Overview and the Trace header. The nouns are English, so the English rule picks them, whatever the app's locale.
describe('#209: jcPlural', () => {
  const pipe = () => TestBed.runInInjectionContext(() => new PluralPipe());
  it('one is singular; zero, many and a missing count are plural; an irregular plural is given', () => {
    expect([1, 0, 2, null].map(n => pipe().transform(n, 'service'))).toEqual(['service', 'services', 'services', 'services']);
    expect(pipe().transform(3, 'entry', 'entries')).toBe('entries');
  });
  it('a French or Russian locale does not change English nouns (fr: "0 service", ru: "21 service")', () => {
    for (const locale of ['fr', 'ru']) {
      TestBed.resetTestingModule();
      TestBed.configureTestingModule({ providers: [{ provide: LOCALE_ID, useValue: locale }] });
      expect([0, 21, 1].map(n => pipe().transform(n, 'service'))).toEqual(['services', 'services', 'service']);
    }
  });
});
