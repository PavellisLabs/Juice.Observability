import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { InlineConfirm } from '../../projects/juice-js/observability/src/lib/shared/confirm';

// Escape cancels an inline question, as Keep does (#430); a host that handles Escape itself turns it off.

@Component({
  imports: [InlineConfirm],
  template: `<jc-confirm label="End now" question="End this silence now?" testid="end" [escape]="escape()" />`,
})
class Host { readonly escape = signal(true); }

async function open(escape: boolean) {
  const f = TestBed.createComponent(Host);
  f.componentInstance.escape.set(escape);
  document.body.appendChild(f.nativeElement); // focus needs a page
  f.detectChanges();
  const q = (id: string) => (f.nativeElement as HTMLElement).querySelector<HTMLElement>(`[data-testid="${id}"]`);
  q('end')!.click();
  f.detectChanges(); await f.whenStable();
  const key = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
  q('end-keep')!.dispatchEvent(key);
  f.detectChanges(); await f.whenStable();
  return { f, q, key };
}

describe('inline confirm: Escape', () => {
  it('cancels the open question and returns focus to its button', async () => {
    const { f, q, key } = await open(true);
    expect(q('end-confirm')).toBeNull();
    expect(document.activeElement).toBe(q('end'));
    expect(key.defaultPrevented).toBe(true);
    f.nativeElement.remove();
  });

  it('is left to the host when turned off', async () => {
    const { f, q, key } = await open(false);
    expect(q('end-confirm')).not.toBeNull();
    expect(key.defaultPrevented).toBe(false);
    f.nativeElement.remove();
  });
});
