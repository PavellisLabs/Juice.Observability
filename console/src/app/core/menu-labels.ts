import type { Menus } from '@juice-js/core';

/**
 * The host's own names for menu entries it didn't write, by menu id. The core's Configure › Integrations keeps its name (it is the core module's name in
 * manifests, routes and docs), so the notification pages' entry of the same name reads "Delivery channels", which is what its page lists.
 * To undo it, delete the entry.
 */
export const MENU_LABELS: Readonly<Record<string, string>> = {
  'notifications-admin-integrations': 'Delivery channels',
};

const NOTIFICATIONS_PREFIX = 'notifications-admin-';

/**
 * The notification pages' menu as the host hands it to the Console, with {@link MENU_LABELS} applied. The Console puts that menu in the Alerts › Notifications
 * group and prefixes each id with `notifications-admin-`, so the entries are matched here by the ids they will end up with.
 */
export function relabelAlertNotifications(menus: Menus): Menus {
  const labels = Object.fromEntries(Object.entries(MENU_LABELS)
    .filter(([id]) => id.startsWith(NOTIFICATIONS_PREFIX)).map(([id, label]) => [id.slice(NOTIFICATIONS_PREFIX.length), label]));
  return relabelMenus(menus, labels);
}

/**
 * A new menu tree with the labels in `labels` applied by id, at any depth. The tree it is given is never changed (it belongs to a package), and an id
 * the tree doesn't have is a no-op.
 */
export function relabelMenus(menus: Menus, labels: Readonly<Record<string, string>> = MENU_LABELS): Menus {
  return menus.map(m => {
    const children = m.children ? relabelMenus(m.children, labels) : m.children;
    const label = Object.hasOwn(labels, m.id) ? labels[m.id] : m.label;
    return { ...m, label, ...(children ? { children } : {}) };
  });
}
