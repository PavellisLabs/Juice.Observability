# Pavellis Observability 2.2: release notes (draft)

## Added

- **`GET /alerts` filters by subject** (#390): `subjectType` (instance, service, application, host, integration; an unknown type
  is a 400) and `subjectId`, alone or with `state`, `rule` and `environment`. The service page asks for its own firing alerts with
  them, instead of reading the whole environment's every 15 s and picking its own in the browser.

## Changed

- **A resolved alert no longer adds an inbox item** (#439). The firing alert's item already shows that it resolved. Email, chat and
  webhooks still get the resolved notice. `observability.alert.resolved` is declared with `Inbox = false`, which makes it a new
  type version. A tenant who customised the resolved template keeps that customisation on the old version (as with #444): copy it to
  the new version to keep using it.
- **Juice.Notifications 0.5.0** (embedded; was 0.2.1 in 2.1), with `@juice-js/notifications-admin` 0.5.2. Its two migrations run on
  start: `AddPriorityLabel` (two nullable columns) and `AddTypeInbox` (a bool, default true, so existing types keep the inbox).
  It brings Juice.* 10.17.2 and EF Core 10.0.16.

## Fixed

- **OTLP/HTTP exports no longer fail now and then at the 60 s mark** (#287). The Collector's OTLP HTTP receivers (`otlp`,
  `otlp/platform`, `otlp/integrations`) now keep an idle connection for 120 s, not the default 60 s. Clients commonly keep a
  connection that long (.NET's pool, the OpenTelemetry SDK's metric export interval), so a client could reuse a connection just as
  the Collector closed it, and the request ended prematurely. A deployment that keeps its own copy of the Collector config should add
  `idle_timeout: 120s` to each OTLP HTTP receiver.

## Breaking for hosts

- **juice-layout 3.2.1 required.** `@juice-js/observability` 2.2 peers `@juice-js/core`, `layout`, `ui`, `icons` and `design-tokens`
  at `^3.2.1` (2.1: `^3.0.0`). The pages use 3.2's split panel and its page and detail primitives, so on layout 3.0 or 3.1 they would
  fail at runtime; npm now warns at install instead. 3.2.1 makes a scroll box (the trace's span detail, a table) a tab stop and a named
  region only while it scrolls. A host on layout 3.0 or 3.1 stays on `@juice-js/observability` 2.1.x until it moves.
