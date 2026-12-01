import { TestBed } from '@angular/core/testing';
import { AuthGuard } from '@juice-js/auth';
import { NOTIFICATIONS_PAGES, routes } from './app-routing.module';
import { Menus } from '@juice-js/core';
import { ALERT_NOTIFICATIONS_MENU_ID, OBSERVABILITY_OPTIONS, OBSERVABILITY_ROUTES, ObservabilityLinks, observabilityMenus } from '@juice-js/observability';
import { NOTIFICATIONS_ADMIN_PAGES, NOTIFICATIONS_ADMIN_ROUTES, notificationsAdminMenus } from '@juice-js/notifications-admin';

const flat = (menus: Menus): Menus => menus.flatMap(m => [m, ...flat(m.children ?? [])]);

describe('Alerts › Notifications (phase 5, M48)', () => {
  const notifications = notificationsAdminMenus('/alerts/notifications', 1, NOTIFICATIONS_PAGES);
  const menus = observabilityMenus('/', 1, notifications);

  it('offers the embedded pages less the escalation policies, as the core server does', () => {
    expect(NOTIFICATIONS_PAGES).toEqual(NOTIFICATIONS_ADMIN_PAGES.embedded.filter(p => p !== 'escalation-policies'));
    expect(NOTIFICATIONS_PAGES).not.toContain('escalation-policies');
    expect(NOTIFICATIONS_PAGES).toContain('routes');
  });

  it('adds one group after Alerts with the offered pages in one level, and no escalation page in Configure', () => {
    const ids = menus.map(m => m.id);
    expect(ids.indexOf(ALERT_NOTIFICATIONS_MENU_ID)).toBe(ids.indexOf('alerts') + 1);
    const group = menus.find(m => m.id === ALERT_NOTIFICATIONS_MENU_ID)!;
    expect(group.children!.every(c => !c.children?.length)).toBe(true);
    expect(group.children!.map(c => c.id.replace('notifications-admin-', ''))).toEqual([...NOTIFICATIONS_PAGES]);
    expect(group.children!.every(c => String(c.routerLink).startsWith('/alerts/notifications'))).toBe(true);
    expect(group.routerLink).toBe(group.children![0].routerLink);
    // Neither the core's selection entry nor the pipeline's policy page: both come with the escalation module.
    expect(flat(menus).some(m => m.id === 'escalation' || m.id === 'notifications-admin-escalation-policies')).toBe(false);
    expect(flat(menus).some(m => m.id === 'notifications')).toBe(false);
    expect(observabilityMenus('/').some(m => m.id === ALERT_NOTIFICATIONS_MENU_ID)).toBe(false);
  });

  it('guards the group like its children, so a user who sees no child sees no group (the group has a link, which keeps it otherwise)', () => {
    const group = menus.find(m => m.id === ALERT_NOTIFICATIONS_MENU_ID)!;
    expect(Array.isArray(group.canDisplay) && group.canDisplay.length > 0).toBe(true);
    expect(group.canDisplay).toEqual(group.children![0].canDisplay);
  });

  it('keeps every menu id and go-to key unique across both menus', () => {
    const all = flat(menus);
    const ids = all.map(m => m.id);
    expect(new Set(ids).size).toBe(ids.length);
    const keys = all.map(m => m.shortcut).filter(Boolean);
    expect(new Set(keys).size).toBe(keys.length);
  });

  it('mounts the notification pages before the observability routes (alerts/:id would take them), each behind sign-in', () => {
    const children = routes[0].children!;
    const paths = children.map(r => r.path);
    expect(paths.indexOf('alerts/notifications')).toBeLessThan(paths.indexOf('alerts/:id'));
    const mounted = children.find(r => r.path === 'alerts/notifications')!.children!;
    expect(mounted.length).toBe(NOTIFICATIONS_ADMIN_ROUTES.length);
    expect(mounted.every(r => r.canActivate?.[0] === AuthGuard)).toBe(true);
  });
});

describe('Alerts › links to the notifications admin (M50)', () => {
  const links = (notificationsLink: string | null) => {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ providers: [{ provide: OBSERVABILITY_OPTIONS, useValue: { apiBase: '', basePath: '/', notificationsLink } }] });
    return TestBed.inject(ObservabilityLinks);
  };

  it('links the correlation of an alert under the mounted pages, `go` picking the tenant', () => {
    expect(links('/alerts/notifications').correlation('alert:0193')).toEqual({ route: ['/alerts/notifications', 'go', 'correlations', 'observability', 'alert:0193'] });
  });

  it('keeps a configured absolute console base as written: mixed-case host, port and trailing slashes', () => {
    expect(links('https://Console.Example.COM:8443/Admin//').correlation('alert:0193'))
      .toEqual({ href: 'https://Console.Example.COM:8443/Admin/go/correlations/observability/alert%3A0193' });
  });

  it('gives no link without a mounted base or a key', () => {
    expect(links(null).correlation('alert:1')).toBeNull();
    expect(links('/n').correlation(undefined)).toBeNull();
  });

});
