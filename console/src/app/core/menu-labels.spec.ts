import type { Menus } from '@juice-js/core';
import { MENU_LABELS, relabelMenus } from './menu-labels';

const tree = (): Menus => [
  { id: 'configure', label: 'Configure', order: 1, children: [
    { id: 'integrations', label: 'Integrations', routerLink: '/integrations' },
    { id: 'notifications', label: 'Notifications', children: [
      { id: 'notifications-admin-integrations', label: 'Integrations', routerLink: '/n/integrations' },
      { id: 'notifications-admin-routes', label: 'Routes', routerLink: '/n/routes' },
    ] },
  ] },
] as unknown as Menus;

describe('relabelMenus (UX2 O: two-integrations)', () => {
  it('relabels a nested id and leaves the core Integrations entry alone', () => {
    const out = relabelMenus(tree());
    const flat = (m: Menus): Menus => m.flatMap(x => [x, ...flat(x.children ?? [])]);
    const labels = flat(out).map(m => `${m.id}:${m.label}`);
    expect(labels).toContain('integrations:Integrations');
    expect(labels).toContain('notifications-admin-integrations:Delivery channels');
    expect(flat(out).filter(m => m.label === 'Integrations').length).toBe(1);
    expect(flat(out).filter(m => m.label === 'Delivery channels').length).toBe(1);
  });

  it('never changes the tree it is given', () => {
    const input = tree();
    const before = JSON.stringify(input);
    const out = relabelMenus(input);
    expect(JSON.stringify(input)).toBe(before);
    expect(out).not.toBe(input);
    expect(out[0].children).not.toBe(input[0].children);
  });

  it('an id the tree does not have is a no-op', () => {
    const input = tree();
    expect(JSON.parse(JSON.stringify(relabelMenus(input, { 'no-such-id': 'x' })))).toEqual(JSON.parse(JSON.stringify(input)));
  });

  it('does not match inherited names as ids', () => {
    const input = [{ id: 'constructor', label: 'Keep' }] as unknown as Menus;
    expect(relabelMenus(input, MENU_LABELS)[0].label).toBe('Keep');
  });
});
