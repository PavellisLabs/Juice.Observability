# Pavellis Observability 2.2: release notes

2.2 hardens the deployment for Zero Trust: PostgreSQL and ClickHouse take TLS only, the API runs as a runtime role beside a one-shot
migrator, each telemetry source gets OTLP tokens of its own, Keycloak's back channel uses TLS, and TLS keys are no longer world-readable.
A self-hosted deployment has steps to take, listed first below. 2.2 also adds the new Overview and the Admin › Platform page, trace
findings, the release's before/after comparison, operations grouped by kind, a rebuilt dependency graph, security events, and Browser
RUM (off by default). The API is additive for HTTP callers. A .NET host that references the packages has a few breaking changes,
listed under [Breaking for hosts](#breaking-for-hosts).

## Deployment: breaking changes and steps

Take these in one step, in this order, with this release's `deploy/local` (compose file, scripts and Collector configs). Every step
keeps the data; [deployment: upgrading and rolling back](deployment.md#upgrading-and-rolling-back) has the rollback for each.

1. **Run `scripts/init.sh` first.** It's safe to re-run, and keeps existing secrets. For 2.2 it adds:
   - `POSTGRES_APP_PASSWORD` to `.env`, for the runtime role;
   - `JUICE_GID` to `.env`, for the key group;
   - `secrets/tls/postgres.crt` and `secrets/tls/clickhouse.crt`, issued from the local CA;
   - mode 640 on the TLS keys (600 on the CA key), which fixes an older install's 644 keys.

   An install whose CA came from elsewhere is told which files to provide.
2. **The API runs as a runtime role; a one-shot migrator migrates** (ZT-1 G3, W-70, #301). The `platform-migrate` service applies the
   migrations as `juice` and exits. `postgres-access` creates `juice_app` and grants it what exists. The API then connects as
   `juice_app`, which can't change the schema.
   - **Step:** after step 1, start the stack as usual.
   - A host layered over `platform-api` needs its own `platform-migrate` in the same step.
3. **PostgreSQL takes TLS only** (ZT-1 G1, W-73, #318). A connection without TLS is refused (28000, "no encryption"). Every client
   verifies the server (`verify-full` against `secrets/tls/ca.crt`).
   - **Step:** upgrade every client in the same step. A host layered over `platform-api` inherits the connection string and the CA mount.
   - Anything else that connects over the compose network needs `Host=postgres`, `SSL Mode=VerifyFull;Root Certificate=<the CA>`, and
     `secrets/tls/ca.crt` mounted.
   - A tool on the published port needs `sslmode=verify-full` and the CA.
4. **ClickHouse takes TLS only** (ZT-1 G1, W-75, #329). The API, the Collector, Grafana and the access containers reach it over TLS.
   - **The published port moves from 8123 (HTTP) to 8443 (HTTPS).** A tool of yours on it needs `https://` and the CA, for example
     `curl --cacert secrets/tls/ca.crt`.
   - Anything else on the compose network needs `Port=8443;Protocol=https` and the CA, or native `clickhouse:9440` with TLS.
   - A host layered over `platform-api` inherits its connection strings, `ClickHouse:CaFile` and the CA mount.
5. **Keycloak's back channel uses TLS** (ZT-1 G1, W-76, #319, #333). The API and Grafana reach Keycloak at `https://keycloak:8443`.
   - **Step:** the shared Keycloak must serve 8443 first. In dev-infra: `git pull`, `scripts/init.sh`, `docker compose up -d --wait`.
     Then start the stack.
   - With another identity provider, set `Auth:Authority` to its HTTPS address and `Auth:CaFile` (or `KEYCLOAK_CA_FILE`) to its CA.
     Leave the CA empty when the system already trusts it.
6. **Per-source OTLP tokens** (ZT-1 G2, W-71, #309, #425); see [telemetry sources](telemetry-sources.md).
   - Each app or host that sends telemetry gets a source with tokens of its own, `jot_<source>_<secret>`, issued by an admin through
     `/api/v1/tenants/{tenantId}/telemetry/sources`. The token is shown once.
   - Tokens expire within a year (`Otlp:SourceTokens:MaxDays`), at most two are active per source, and a revocation applies without a
     Collector restart.
   - The Collector stamps `juice.source.id` from the token and deletes any `juice.source.*` the sender set.
   - **Step:** none is needed to keep running. init.sh's shared tokens (`secrets/otlp-tokens`) are still accepted in 2.2, stamped
     `juice.source.id=legacy` and counted.
   - Move each sender to a source token: create the source, issue a token, set `OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer jot_…"`.
     Then set `JUICE_ALLOW_LEGACY_OTLP_TOKENS=false` (`Otlp:SourceTokens:AllowLegacy`) and recreate the stack.
   - **Shared tokens are planned to be removed in 2.3.**
   - The token file now lives in the `source-tokens` volume, which the API writes and the Collectors read, not a bind mount.
7. **TLS private keys are no longer world-readable** (W-87, #418). The services that read a key join the key's group (`JUICE_GID`)
   and keep their own user. ClickHouse copies its key in as its own user with mode 600, as PostgreSQL does.
   - **Step:** step 1, then `docker compose up -d`.
   - On Windows bind mounts, which carry no file modes, nothing changes.
8. **A `JUICE_*_TTL` change in `.env` now reaches existing ClickHouse tables** (#315, #331). Before, the exporter set the retention only
   when it created a table, so editing `JUICE_TRACES_TTL`, `JUICE_LOGS_TTL` or `JUICE_METRICS_TTL` silently kept the old one.
   - The `clickhouse-columns` step now compares each of the 8 tables' TTL with `.env` on every start, and alters only what differs. It's
     a metadata change, and old parts go in the normal TTL merges.
   - **Step:** none.
   - Check that `.env` holds the retention you want before you start 2.2: a value that was edited and never applied takes effect now.
     A value ClickHouse can't take (`30d`) fails the step.
   - The manual `ALTER TABLE … MODIFY TTL` from the README is no longer needed.
9. **Database migrations**, applied on start by `platform-migrate`:
   - `ScrapedInstanceLink`: a scrape target linked to its process;
   - `TelemetrySourceTokens`: sources and their tokens;
   - `RumSeams`: the service and source kinds;
   - `RumInitial`: the `rum` module's own schema, only with RUM on;
   - the embedded Notifications' `AddPriorityLabel` (two nullable columns) and `AddTypeInbox` (a bool, default true).

   A site that migrates outside the app applies them before it starts 2.2.
10. **Collector configs:** use this release's `collector/config.yaml` (and `rum.yaml` with RUM). They add the source-token stamping,
    `idle_timeout: 120s` on the OTLP HTTP receivers (#287), and the detailed telemetry level with views that counts refused tokens (#467).
    A deployment that keeps its own copy carries those changes over.

The quickstart stays plaintext and keeps working without these steps (#323, #433).

## Breaking for hosts

For .NET hosts that reference the packages, and for apps that host the Console library.

- **The platform's self-monitoring types moved** to the new package and namespace `Juice.Observability` (the Api split, #447, #451).
  Their names and members are unchanged:
  - `PlatformSampler`
  - `HeartbeatWriter`, `PlatformStatus`, `PlatformStatusService`
  - `PlatformOverview`, `PlatformOverviewService`
  - `PlatformTelemetry`, `TelemetryOptions`
  - `CollectorMetrics`

  `PlatformStatusEndpoints` is now `Juice.Observability.Api.Endpoints.PlatformStatusEndpoints`. Code inside a `Juice.Observability.*`
  namespace needs no change; other code changes one `using`. There are no type forwards, so a binary built against 2.1 must be rebuilt.
- **Five response DTOs gained positional parameters**, which changes their constructors and `Deconstruct`:
  - `InstanceDto` gained `Scraped` and `ScrapeTarget` (optional);
  - `TraceSummaryDto` gained `RootPath` and `RootStatusCode` (optional);
  - `LogDto` gained `Sampled` (optional);
  - `DependencyStatsDto` gained `P95Ms` (optional);
  - `OperationDto` gained `Group` (required).

  The four optional ones break binaries only: rebuild. `OperationDto`'s `Group` also breaks source that constructs it. The JSON only
  gains fields.
- **`ContextBar.lookup()` is removed** from `@juice-js/observability` (#314, #368). Go to ID moved to the shell's top bar: use the
  shell's go-to. It was the context bar's own template handler, so this is a documented exception without a major version, as
  juice-layout 3.2.0's was.
- **juice-layout 3.2.1 required.** `@juice-js/observability` 2.2 peers `@juice-js/core`, `layout`, `ui`, `icons` and `design-tokens`
  at `^3.2.1` (2.1: `^3.0.0`). The pages use 3.2's split panel and its page and detail primitives, so on layout 3.0 or 3.1 they would
  fail at runtime; npm now warns at install instead. 3.2.1 makes a scroll box (the trace's span detail, a table) a tab stop and a
  named region only while it scrolls. A host on layout 3.0 or 3.1 stays on `@juice-js/observability` 2.1.x until it moves.
- **`platform` is a reserved Console segment** (#349): a module can't register a page at `/platform`.

## New

- **Overview** (#347, #350; [overview](overview.md)): a status line, four numbers (healthy services, firing alerts, open incidents,
  30-day service uptime), "Needs your attention", a health bar that links to the filtered Services list, and a 24-hour alerts chart with
  release markers. It reads the new `GET /api/v1/tenants/{tenantId}/overview?environment=`, which uses PostgreSQL only. A module can
  supply the fourth number (`overview-number` slot).
- **Admin › Platform** (#349): the workers, ingestion, ClickHouse and disk panel moves to its own page, for operators and admins.
- **Trace findings** (#267, #321, #324, #328; [trace findings](trace-findings.md)):
  - `GET …/telemetry/traces/{traceId}/findings` returns a summary of the root against its usual time, and deterministic findings
    (slow, gap, cold start, error origin, failed and hidden failures, logs, secrets, sampling), each pointing to its span or log line.
  - The trace page shows them in a Findings card above the waterfall.
  - No model is involved.
- **The release's before/after comparison** (#232, #233, #234; [releases](releases.md)):
  - `GET …/releases/{releaseId}/comparison?window=15m|30m|1h|6h` measures the service and its direct dependencies before and after
    the rollout. It returns values, samples and evidence references, with no verdict.
  - The release page shows it as a table with charts.
- **Operations by kind** (W-86, #392, #407):
  - `GET …/telemetry/operations` lists every entry span with a `group` of `request`, `message` or `background`.
  - RabbitMQ deliveries fold into their processing span, and background roots no longer count as requests.
  - The Operations tab groups them, with a message card.
- **The dependency graph, rebuilt** (#249, #303, #304, #305):
  - a deterministic layered layout with cycles routed over the top;
  - Overview and Investigate modes, Find, health filters, and focus by depth and blast radius;
  - databases and queues can be folded onto the services that use them;
  - a guided start on large graphs.
- **Security events** (ZT-1 G5, W-69, W-72, #299, #311, #467):
  - Authentication and authorization refusals are audit records (outcome Denied, no token values) and count on
    `juice.security.refusals`.
  - Refused OTLP tokens at the Collector are counted too.
  - The records are purged after `Retention:SecurityEventsDays` (default 90, 7 to 3650) while retention is on.
- **Browser RUM, off by default** (ADR-034 to ADR-039, W-79 to W-84, #370, #371, #375, #395):
  - a public RUM Gateway and the `@juice-js/observability-rum` SDK (page views, timings, errors, web vitals, consent first);
  - browser app registrations and keys;
  - Browser views (apps, pages, vitals, errors, API calls) and rule templates (`rum.lcp-p75`, `rum.inp-p75`, `rum.cls-p75`,
    `rum.js-error-rate`, `rum.api-p95`).

  Turn it on with `JUICE_RUM_ENABLED=true` in `.env` and `--profile rum` (deploy/local README). Off, nothing changes.
- **Forget an unused service** (#386): an admin can forget a service that sent nothing for 7 days, from its page.
  - Its instances, dependencies, health history and baselines go.
  - Rules, alerts, incidents and the audit log stay.
  - The Rules page filters by `?service=`.
- **`GET /alerts` filters by subject** (#390, #469): `subjectType` (instance, service, application, host, integration; an unknown
  type is a 400) and `subjectId`, alone or with `state`, `rule` and `environment`. The service page asks for its own firing alerts with
  them, instead of reading the whole environment's every 15 s.
- **Traces show the HTTP status and the request path** (#252, #263, #273): `RootPath` and `RootStatusCode` on trace summaries, for
  route-template span names.
- **A log line whose request wasn't sampled says so** (#312, #325), instead of linking a missing trace (`Sampled` on logs).
- **Scrape targets** (#253, #264): a scrape target is linked to the process on its host, which is listed once (`Scraped`,
  `ScrapeTarget` on instances).
- **The Console:**
  - the service page keeps itself current (#401), and shows health and firing alerts side by side (#452);
  - the Services page keeps health current (#387);
  - select operations by row, open their traces by name, and copy trace IDs (#388);
  - a span's related logs, and warnings that open their span (#389);
  - a resizable waterfall and detail split on the trace page (#443), and a second one between its findings, logs and usage and
    its spans; every pane fills the page (#480);
  - `Loading` (`jc-loading`) and `goToId` are exported for module pages (#346, #368).
- **The quickstart bundle** for a standalone public quickstart repository (#396, #399, #403).

## Changed

- **A resolved alert no longer adds an inbox item** (#439). The firing alert's item already shows that it resolved. Email, chat and
  webhooks still get the resolved notice. `observability.alert.resolved` is declared with `Inbox = false`, which makes it a new type
  version. A tenant who customised the resolved template keeps that customisation on the old version (as with #444): copy it to the
  new version to keep using it.
- **An alert's severity is its notification priority** (#444). Inbox titles no longer start with "[Severity]".
- **Juice.Notifications 0.5.0** (embedded; was 0.2.1 in 2.1), with `@juice-js/notifications-admin` 0.5.4. Its migrations are in
  [step 9](#deployment-breaking-changes-and-steps). It brings Juice.* 10.17.2 and EF Core 10.0.16.
- **No tenant reaches a local deployment's user** (W-60 slice C, #248). The Console and the API's problem texts say "this
  deployment", not "tenant". Status codes, problem codes and the checks are unchanged.
- **Page composition** (#307): one page header, a filter toolbar, and New behind a button on every list page. Go to ID is in the
  shell's top bar (#314, #368).
- **The Pavellis brand**: the favicon and Console header mark, the loaders, and the Overview tiles (#298, #345, #356).
- **.NET 10.0.16** for CVE-2026-128145 (GHSA-jhxf-6qff-p2jg), as in 2.1.1 (#380).
- **2.2.1: the notification pages on Juice UI** (`@juice-js/notifications-admin` 0.6.1, Juice.Notifications #111). Alerts ›
  Notifications uses the same fields, selects, buttons and icons as the rest of the Console, and the Console no longer ships Angular
  Material, its theme bridge or the Material Icons font. A refused save focuses the first refused field, a select included, and a
  proxy's HTML error page reads "The service is unavailable (503)." A host of `@juice-js/observability` that also hosts these pages
  drops its Material bridge and density rules ([the package's changelog](https://github.com/PavellisLabs/Juice.Notifications/blob/release/0/console/projects/juice-js/notifications-admin/CHANGELOG.md)).

## Deprecated

- `seriesColors()`, `onThemeChange()` and the `jc-card`, `jc-table` and `jc-grid-2/3` fallback styles, deprecated in 2.1, are still
  there in 2.2. They are removed in a later release: move to `chartTheme(element).series`, the `ThemeService` signals, `[juiceCard]`,
  `[juiceTable]` and `<juice-grid>` now.

## Fixed

- **OTLP/HTTP exports no longer fail now and then at the 60 s mark** (#287). The Collector's OTLP HTTP receivers (`otlp`,
  `otlp/platform`, `otlp/integrations`) keep an idle connection for 120 s, not the default 60 s. Clients commonly keep a connection
  that long (.NET's pool, the OpenTelemetry SDK's metric export interval), so a client could reuse a connection just as the Collector
  closed it.
- **platform-api no longer crashes now and then at start** (#453, #458). Npgsql 10's GSS encryption probe could crash the process
  (SIGSEGV) on the Alpine image. Every Platform connection, the embedded Notifications' included, now sets
  `GSS Encryption Mode=Disable` unless its connection string sets it.
- **A message is counted once when RabbitMQ also reports its delivery** (#405), in health, rules and releases.
- **An instance turned Inactive while healthy turns Offline** (#357, #360).
- **A dependency whose target is retired mid-read is left out of the comparison** (#337, #340).
- **Forgetting a service is no longer refused for its "traffic stopped" alert** (#386). An open alert whose rule finds no data
  (as a silent service's always does) resolves with the forget, as `service_forgotten`, and notifies as any resolve. An alert still
  evaluated on data refuses it, and the refusal names its rule.
- **A notification for an alert closed without a measured recovery gives the reason in words** ("Rule disabled", "Rule changed",
  "Service forgotten"), not its code. A module's own reason reads as it gave it.
- **The Console:**
  - figures don't wrap, and the trace page's lists stay in their cards at every width (#361, #415, #423);
  - the trace page keeps its waterfall when findings, logs and usage are open, and doesn't scroll the window (#342, #345, #420);
  - service page polish (#394, #402, #416);
  - "1 query running" in the platform panel (#409);
  - Overview's platform summary opens with its details (#385);
  - buttons beside a labelled field sit on its input's line (#358);
  - a rule's open-alert links have the touch target size (#219, #228);
  - "too many unhealthy instances" (#218, #230);
  - accessibility lows, and Escape closes every inline confirm (#428, #429, #430, #437);
  - the Trace span-open floor, request order, round ticks and a wrapping title (#457);
  - the dependency graph sized by the shell's content area (#465);
  - stacked firing alerts are capped, with the chart legend clear of the top gridline (#462);
  - the shrunk Findings card shows its Details line whole (#463);
  - chart, alert and graph polish from the #441 UX check (#471);
  - from the 2.2 UX check: Overview's status text shows whole at every width; Dependencies shows each service's health with no
    environment chosen, Offline among the health groups, and spreads its columns when investigating; a release page names its
    service and links back to it; a log's links stay readable on a hovered row in Dark.
- **The quickstart starts again** since per-source tokens and since Browser RUM (#316, #323, #433).

## Upgrade steps

1. **Deployment:** follow [the deployment steps](#deployment-breaking-changes-and-steps), in order.
2. **Settings:** new and optional, with defaults:
   - `Otlp:SourceTokens:AllowLegacy` (true) and `Otlp:SourceTokens:MaxDays` (365);
   - `Retention:SecurityEventsDays` (90);
   - `Rum:Enabled` (false) and the `Rum:*` settings that go with it.

   None is renamed or removed.
3. **.NET hosts:** rebuild against 2.2, and change the `using` for the moved types ([breaking for hosts](#breaking-for-hosts)).
4. **Hosts of the Console library:** juice-layout 3.2.1, then `@juice-js/observability` 2.2. Drop any call to `ContextBar.lookup()`.
   The Console image needs no step of its own.

## 2.2 adoption order

1. **Juice UI:** juice-layout 3.2.1 or later.
2. **Notifications:** Juice.Notifications 0.5.0 and `@juice-js/notifications-admin` 0.5.4. The admin pages' peers accept layout 3.x.
3. **Core:** this release, with the deployment steps above.
4. **The Pro and Agent hosts:** rebuild against 2.2's packages and move to layout 3.2.1.
