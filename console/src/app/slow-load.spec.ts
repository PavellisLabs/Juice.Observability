import { TestBed } from '@angular/core/testing';
// Through the library's public API: Pro and Agent pages use the same loader.
import { Loading } from '@juice-js/observability';

// #211: a telemetry read in flight says after 5 s that the store is slow, not silent for the whole time limit.
// Loaders: a first load (nothing on screen) is the brand spinner; a refresh above shown data keeps the thin bar.
describe('#211: jc-loading', () => {
  afterEach(() => vi.useRealTimers());
  it('a first load is the centred spinner and a refresh the bar; only a telemetry read (given its request) has the status line', () => {
    const f = TestBed.createComponent(Loading);
    f.detectChanges();
    const el = f.nativeElement as HTMLElement;
    expect(el.querySelector('.jc-loading-area juice-spinner')!.getAttribute('data-variant')).toBe('brand'); // page loading: the brand loader
    expect(el.querySelector('juice-progress')).toBeNull();
    expect(el.querySelector('[data-testid="loading-status"]')).toBeNull();
    f.componentRef.setInput('refresh', true);
    f.detectChanges();
    expect(el.querySelector('.jc-loading-bar')).not.toBeNull();
    expect(el.querySelector('juice-spinner')).toBeNull();
  });
  it('says nothing for 5 s, then "Still working" in a status line, whichever loader shows', () => {
    vi.useFakeTimers();
    const f = TestBed.createComponent(Loading);
    f.componentRef.setInput('request', { q: 1 });
    f.detectChanges();
    const status = () => (f.nativeElement as HTMLElement).querySelector('[data-testid="loading-status"]')!.textContent!.trim();
    expect(f.nativeElement.querySelector('juice-spinner')).not.toBeNull();
    vi.advanceTimersByTime(4999);
    f.detectChanges();
    expect(status()).toBe('');
    vi.advanceTimersByTime(1);
    f.detectChanges();
    expect(status()).toContain('Still working');
  });
  it('a new request while still loading starts the 5 s again', () => {
    vi.useFakeTimers();
    const f = TestBed.createComponent(Loading);
    f.componentRef.setInput('request', { q: 1 });
    f.detectChanges();
    const status = () => (f.nativeElement as HTMLElement).querySelector('[data-testid="loading-status"]')!.textContent!.trim();
    vi.advanceTimersByTime(4000);
    f.componentRef.setInput('request', { q: 2 });
    f.detectChanges();
    vi.advanceTimersByTime(4000);
    f.detectChanges();
    expect(status()).toBe('');
    vi.advanceTimersByTime(1000);
    f.detectChanges();
    expect(status()).toContain('Still working');
  });
});
