import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { NeedsRole, OBSERVABILITY_CAN_ADMIN, OBSERVABILITY_CAN_OPERATE } from '@juice-js/observability';

@Component({
  imports: [NeedsRole],
  template: `<jc-needs-role role="operator" id="why-op" /><jc-needs-role role="admin" id="why-admin" />`,
})
class Host {}

function render(allowed: boolean): HTMLElement {
  TestBed.configureTestingModule({
    providers: [
      { provide: OBSERVABILITY_CAN_OPERATE, useValue: () => allowed },
      { provide: OBSERVABILITY_CAN_ADMIN, useValue: () => allowed },
    ],
  });
  const fixture = TestBed.createComponent(Host);
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('NeedsRole', () => {
  it('leaves no role or id attribute on the host (an input named role must not become an invalid ARIA role)', () => {
    const el = render(false);
    const hosts = Array.from(el.querySelectorAll('jc-needs-role'));
    expect(hosts.length).toBe(2);
    for (const h of hosts) {
      expect(h.hasAttribute('role')).toBe(false);
      expect(h.hasAttribute('id')).toBe(false);
    }
  });

  it('shows the reason on the inner span when the role is missing', () => {
    const el = render(false);
    expect(el.querySelector('#why-op')?.textContent).toContain('Needs the operator or admin role.');
    expect(el.querySelector('#why-admin')?.textContent).toContain('Needs the admin role.');
  });

  it('renders nothing when the user has the role', () => {
    expect(render(true).querySelectorAll('[data-testid="needs-role"]').length).toBe(0);
  });
});
