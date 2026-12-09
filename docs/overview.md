# Overview: aggregates and the Platform page

The Console's Overview (2.2) reads health and firing alerts from the list endpoints it already used, and three aggregates those endpoints can't give
from one small read: `GET /overview`. The full platform panel moved to **Admin › Platform**. Everything here is core; nothing is AI-generated.

## `GET /api/v1/tenants/{tenantId}/overview?environment={key}`

Policy `platform.read` in the tenant group, as `/alerts`, `/incidents` and `/health`: any platform role of the route's tenant; another tenant's id is 403.
Postgres only, at most four statements, each filtered by the route tenant. No ClickHouse query, no migration.

```json
{
  "at": "2026-12-09T10:30:00+00:00",
  "alertsPerHour": [{ "hour": "2026-12-08T11:00:00+00:00", "fired": 2, "critical": 1 }, ...],
  "incidents": { "open": 3, "items": [{ "id": "...", "title": "...", "severity": "Critical", "state": "Investigating",
                 "createdAt": "...", "assigneeName": "Minh", "serviceIds": ["..."] }], "truncated": false },
  "uptime": { "ratio": 0.9987, "from": "...", "to": "...", "services": 12, "knownSeconds": 31104000 }
}
```

- **`environment`**: optional. The key is compared case-insensitively and never trimmed; an unknown key (including one with a control character) is a 200
  with zero buckets, no incidents and a null ratio. Longer than 63 characters is 400.
- **`alertsPerHour`**: always 24 UTC hours, oldest first; the last is the current, partial hour. A bucket counts the alerts whose `firedAt` falls in it,
  also those resolved or silenced since; alerts that never fired are left out. `critical` is the Critical part of `fired`. The read goes through the
  tenant's rule ids on the `(tenant_id, rule_id, fired_at)` index, as `alerts` has no `(tenant_id, fired_at)` index.
- **`incidents`**: states Open, Investigating and Mitigated. `open` counts them all; `items` holds at most 20, most severe first, then oldest, and
  `truncated` says some were left out. With an environment, an incident counts when one of its alerts is in it, or when it has no alerts. `serviceIds`
  are the services of its alerts whose subject is a service.
- **`uptime`**: service health over `[now − 30 days, now)`. Every (service, environment) health subject in the filter counts, retired services excepted.
  A subject's state at the window's start is its last transition before it. Healthy and Degraded time is up; Critical, Unhealthy and Offline time is
  down; Unknown time, and time before a subject's first transition, are left out. `ratio` = up / (up + down), weighted by time, and null when
  `knownSeconds` is under an hour. Health transitions stay in Postgres for the whole window (retention doesn't purge them), so this needs no new storage.
  A Pro SLO module can replace the Console's card through the `overview-number` slot.
- **Errors**: the database down or refusing for load is a 503 problem; the Console then shows a load error on the cards and chart this answer feeds, and
  keeps the health and alerts it read elsewhere. An older API answers 404, which the Console shows as "—".

## Admin › Platform

`ConsoleMenuGroups.Admin` (`admin`) is a menu group after Configure; external modules may put entries in it. It holds the core's **Platform** entry
(`platform`, icon `monitor_heart`, order 400), whose policy is `platform.operate`, so viewers don't see it. The page shows the workers, ingestion,
ClickHouse and disk panel that used to sit on the Overview. It reads the existing `/api/v1/platform/overview`, which enforces `platform.operate` and this
deployment's tenant itself: the group and the entry's policy only hide UI. A viewer opening `/platform` directly, or an operator the API refuses since
sign-in (403), sees "Needs the operator or admin role." and no figures. `platform` is a core route segment, and `overview` a core API segment, so no
module can take either.
