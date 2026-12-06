import { TestBed } from '@angular/core/testing';
import { Loading } from '../../projects/juice-js/observability/src/lib/shared/telemetry';

// #211: a telemetry read in flight is a bar, and after 5 s also a status line, not a silent bar for the whole time limit.
describe('#211: jc-loading', () => {
  afterEach(() => vi.useRealTimers());
  it('says nothing for 5 s, then "Still working" in a status line; the bar is there throughout', () => {
    vi.useFakeTimers();
    const f = TestBed.createComponent(Loading);
    f.detectChanges();
    const status = () => (f.nativeElement as HTMLElement).querySelector('[role="status"]')!.textContent!.trim();
    expect(f.nativeElement.querySelector('.jc-loading-bar')).not.toBeNull();
    vi.advanceTimersByTime(4999);
    f.detectChanges();
    expect(status()).toBe('');
    vi.advanceTimersByTime(1);
    f.detectChanges();
    expect(status()).toContain('Still working');
  });
  it('a new request while the bar is up starts the 5 s again', () => {
    vi.useFakeTimers();
    const f = TestBed.createComponent(Loading);
    f.componentRef.setInput('request', { q: 1 });
    f.detectChanges();
    const status = () => (f.nativeElement as HTMLElement).querySelector('[role="status"]')!.textContent!.trim();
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
