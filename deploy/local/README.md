# Local single-tenant stack (roadmap Phase 1, Track A)

OpenTelemetry Collector, ClickHouse, Grafana and PostgreSQL for local development, configured as requirements §4–§5
describe: authenticated TLS ingestion, tenant strip then stamp, redaction, bounded queue and retry, per-signal retention,
read-only Grafana with a provisioned data source and dashboard.

| Component | Image (pinned) | Role |
|---|---|---|
| Collector | `otel/opentelemetry-collector-contrib:0.163.1` | OTLP receiver (TLS + bearer token), host metrics, export to ClickHouse |
| ClickHouse | `clickhouse/clickhouse-server:26.8.36.3-alpine` | traces, metrics, logs (`otel` database) |
| Grafana | `grafana/grafana:13.2.5` + `grafana-clickhouse-datasource` 4.22.1 | exploration, starter dashboard |
| PostgreSQL | `postgres:17.10-alpine` | platform database (the API migrates it) |
| Platform API | built from `Dockerfile` (profile `platform`) | `/api/v1` and the platform workers; `docker compose --profile platform up -d --build --wait` |
| Keycloak | shared, from `../../../dev-infra` | OIDC identity provider (realm `juice`), one sign-in for every Juice app; start it first (`docker compose up -d --wait` there) |

Keycloak is the **local and test identity provider only**: the platform itself works with any OpenID Connect provider that issues JWT access
tokens, with the role and name claims set by `Auth:RoleClaim` and `Auth:NameClaim` (see [Identity provider](../../docs/deployment.md#identity-provider)).
The isolated e2e stack (`e2e/`) also carries a second, non-Keycloak provider under the profile `oidc2`, for the journey `oidc-portability`; it
exists only in `e2e/compose.e2e.yml`, never in this compose file or the images.

## Start

Needs Docker with Compose, bash (Git Bash on Windows) and openssl.

```bash
scripts/init.sh                            # once: .env with random secrets, local CA + Collector certificate, OTLP token
docker compose --profile test up -d --wait # --profile test adds the Collector that the tests and tests/verify.sh send to
tests/verify.sh                            # ingestion security, tenant stamping, redaction, storage and Grafana checks
```

`init.sh` asks no questions: the deployment's tenant is the local stacks' tenant, `0193f0aa-0000-7000-8000-0000000000a1`, unless
`JUICE_PLATFORM_TENANT_ID=<id> scripts/init.sh` sets another. Set one per deployment when several share one identity provider, or the
provider can't tell them apart. It is the tenant's Id, a GUID (the
tenant pattern, juice-docs decision record), set once, when `.env` is created. A stack set up with a name (`local-dev`) moves to the Id
once: docs/deployment.md, "Moving to a tenant Id".

| Endpoint | Address |
|---|---|
| OTLP gRPC / HTTP | `https://localhost:4317` / `https://localhost:4318` (CA `secrets/tls/ca.crt`, a source's token, `docs/telemetry-sources.md`; the shared ones in `secrets/otlp-tokens` still work) |
| The Console | http://localhost:5180 with `--profile platform` (or `npm start` in `console/` on :4200); sign in with a demo user below |
| Grafana (optional, `--profile grafana`) | http://localhost:3000, **Sign in with Keycloak** (demo users below); dashboard **Juice › Juice overview** |
| Keycloak | http://localhost:8080 (the shared one, dev-infra), admin console user `admin`, `KEYCLOAK_ADMIN_PASSWORD` from dev-infra's `.env` |
| ClickHouse HTTPS | https://127.0.0.1:8443 (admin user `admin`, `CLICKHOUSE_ADMIN_PASSWORD`; trust `secrets/tls/ca.crt`, e.g. `curl --cacert secrets/tls/ca.crt`) |
| PostgreSQL | `127.0.0.1:5433`, database `juice_observability`, user `juice`, `POSTGRES_PASSWORD` |
| Collector self-metrics / health | http://127.0.0.1:8888/metrics, http://127.0.0.1:13133 |
| The platform's own metrics (OTLP/HTTP) | `https://127.0.0.1:4319`, token in `secrets/platform-otlp-token`; the API sends here, `tests/verify.sh` checks it |
| Integration telemetry (OTLP/HTTP) | `https://localhost:4320`, a token per instance in `secrets/integration-otlp-tokens` (`scripts/integration-token.sh`); `tests/verify.sh` checks it refuses application tokens |

`.env` and `secrets/` are generated, git-ignored and local only. `docker compose down -v` deletes all data.

### Another machine

To open the Console, Keycloak and Grafana by the machine's address instead of `localhost`, set `PUBLIC_HOST` in
`.env`, and in dev-infra's `.env` for Keycloak (for example `PUBLIC_HOST=10.10.10.147`), and recreate them:

```bash
(cd ../../../dev-infra && docker compose up -d --wait --force-recreate keycloak)
docker compose --profile platform --profile grafana up -d --wait grafana platform-api
```

- Keycloak then issues every token as `http://<PUBLIC_HOST>:8080/realms/juice`; the Console's `config.json`, Grafana's
  sign-in URLs and the Console's Grafana links follow `PUBLIC_HOST`. `localhost:5180` and `localhost:3000` keep working.
- Recreating Keycloak re-imports the realm: users and changes made in its admin console are reset.
- The Console's `config.json` sets `"requireHttps": false`, because Keycloak is plain HTTP here. Production uses HTTPS
  (`docs/deployment.md`).
- `npm start` in `console/` reads `console/public/config.json` (issuer `localhost`); with another `PUBLIC_HOST`, set its
  issuer to `http://<PUBLIC_HOST>:8080/realms/juice` too.
- The Collector certificate from `init.sh` names `PUBLIC_HOST` too, so other machines can send OTLP to it. After changing
  `PUBLIC_HOST`, run `scripts/init.sh --reissue-cert` and `docker compose restart otel-collector`. The CA stays the same, so
  hosts that already trust `ca.crt` keep working.

## Send telemetry from a Juice host

`scripts/run-sample.sh` runs the Juice sample (`samples/Juice.Samples.Observability` in the Juice repository) against
the stack. Any Juice 10.8 host does the same with the standard OpenTelemetry variables:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=https://localhost:4317            # gRPC; or :4318 with OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer <token>"
OTEL_EXPORTER_OTLP_CERTIFICATE=<path>/secrets/tls/ca.crt     # trusts the local CA (OpenTelemetry .NET 1.19)
```

The host registers `AddOtlpExporter()` on tracing, metrics and logging, with `AddJuiceInstrumentation()` before the
exporter on logging (G2). The .NET metric exporter sends every 60 s by default; `OTEL_METRIC_EXPORT_INTERVAL`
(milliseconds) shortens it.

## What the Collector does

The pipeline order is a security property (requirements §4 step 5); `collector/config.yaml` documents it inline.

1. **Authentication.** Both OTLP protocols require TLS 1.2+ and `bearertokenauth` against the token file the platform API writes in the
   `source-tokens` volume: each source's tokens, and the shared ones of `secrets/otlp-tokens` while allowed (`docs/telemetry-sources.md`).
   Changes apply without a restart. The Collector then stamps `juice.source.id` from the token (`legacy` for a shared one). Plain HTTP, a missing or unknown token, and
   an untrusted certificate are refused. The authenticator provides no `auth.*` claim used here: in single-tenant
   mode the tenant is static (§4 step 4), so no request value reaches the tenant.
2. **Strip** (`transform/strip_untrusted_tenant`): deletes `juice.platform_tenant_id`, `platform.tenant.id` and
   `tenant.id` at resource, scope and record level (span, span event, data point, log) on every signal.
3. **Stamp** (`resource/stamp_tenant`): upserts `juice.platform_tenant_id` = `JUICE_PLATFORM_TENANT_ID` from `.env`.
4. **Redact** (`transform/redact`): deletes credential-like attributes (password, secret, API key, authorization,
   cookie, bearer, access/refresh token, connection string) and, on `Juice.*` log categories, the `Payload` attribute,
   a second line behind the Juice log processor.
5. **Export** to ClickHouse with batching inside the exporter's `sending_queue` (1 s flush, 5,000–20,000 items), so it
   runs after strip and stamp; no `batch` processor. The queue is bounded at 200,000 items per signal and drops beyond
   that (`otelcol_exporter_enqueue_failed_*`); retries back off from 2 s to 30 s for up to 5 minutes.
   The queue is in memory: a Collector restart loses queued data.

Host metrics (`host_metrics`: CPU, memory, load, disk, filesystem, network, processes, process) use their own pipeline
with `resource_detection` so application telemetry never gets the Collector's host name. With Docker Desktop the
"host" is the Docker Linux VM; `JUICE_HOST_NAME` sets `host.name` (default `local-docker-host`).

## Storage

- **Tables.** The exporter creates its default tables in the `otel` database (`create_schema: true`, exporter
  v0.163.0): `otel_traces`, `otel_logs`, `otel_metrics_{sum,gauge,histogram,exponential_histogram,summary}`.
- **Tenant.** Recorded approach (§5.1): default tables, tenant stamped in
  `ResourceAttributes['juice.platform_tenant_id']`. Platform queries (Track B) must filter on it. The traces table
  does not store scope attributes.
- **Resource columns** (`clickhouse/resource-columns.sh`, Phase 11 R12): the twelve resource attributes the platform reads,
  the tenant first, are also columns of their own on the seven tables (`JuiceTenant`, `JuiceServiceNamespace`, …,
  `LowCardinality(String) MATERIALIZED` from the map), and the platform and Grafana's policy read those. Looking a key up in
  the map row by row was most of what the workers' queries cost. The `clickhouse-columns` service adds them on every start, once
  the Collector has created its tables; older parts compute them from the map, so nothing is rewritten.
- **Retention.** One exporter per signal, so each has its own TTL: traces and logs 30 days, metrics 90 days
  (`JUICE_*_TTL` in `.env`, the §9 reference profile; `0` keeps data forever). To change it, edit `.env` and
  `docker compose up -d`: the exporter sets the TTL only when it creates a table, so the `clickhouse-columns` service brings
  every existing table to `.env` on each start, the trace index included, and logs each change. It's a metadata change:
  ClickHouse's own TTL merges then drop data past the new TTL, within about 4 hours per partition. `tests/retention-drill.sh` checks both.
- **Users** (`clickhouse/init-users.sh`: run by ClickHouse on an empty volume, and by the `clickhouse-access` service each
  time it starts, which the Collectors, the API and Grafana wait for, so an existing volume gets changes too; after editing the script on a
  running stack, `scripts/apply-clickhouse-access.sh` applies it). Each run brings the users' passwords, the profile's caps,
  the grants and the row policies to what the script says; it doesn't revoke a grant or drop a policy taken out of it:

  | User | Can do |
  |---|---|
  | `otel_writer` | Collector: create tables, insert |
  | `grafana_reader` | Grafana: SELECT on `otel` only, and only this deployment's tenant (row policy `grafana_tenant`) |
  | `platform_reader` | Track B workers: SELECT on `otel` only |
  | `platform_monitor` | The platform's sampler: SELECT on a few system tables (events, asynchronous metrics, processes, query log, disks, parts) and SHOW TABLES on `otel`; no telemetry rows ([platform metrics](../../docs/platform-metrics.md)) |

  The readers (and `platform_monitor`) share the `bounded_reader` profile: `readonly = 2` (no writes or DDL), with execution time 60 s,
  result rows 1,000,000 and memory 4 GB, each capped with `MAX` so a client cannot raise it. The Grafana data source
  sets `queryTimeout` 50 s to stay under the cap.

  **Row policies.** One ClickHouse can hold more than one tenant (the test Collector writes the integration tests' tenant here), and
  Grafana's queries don't filter by tenant, so `grafana_tenant` limits `grafana_reader` to rows whose
  `JuiceTenant` (the tenant stamp, as a column) is `JUICE_PLATFORM_TENANT_ID`, on each of the seven tables that carry
  it. `all_tenants` lets the other users read every row. `clickhouse/access.xml` turns off ClickHouse's default of letting a user
  with no policy read every row, so a missing policy hides rows instead of showing them. The filter costs Grafana about 0.2 s on a month of spans (42 M on this stack).

  **Not covered: the trace-ID index.** `otel_traces_trace_id_ts` (and its materialized view `otel_traces_trace_id_ts_mv`) has no tenant column, and Grafana's trace view reads a
  trace's time range from it, so it stays readable. It holds no span content, but a Grafana user can list the trace IDs
  and start and end times of every tenant in this ClickHouse from it. That matters only where ClickHouse is shared; it's
  accepted by the owner, 12 November ([Phase 10, milestone 1](../../docs/phase-10-console.md)).
- **PostgreSQL roles** (2.2, G3). `juice` owns the schema; only the one-shot `platform-migrate` (the API's image with
  `Database:MigrateOnly=true`) connects as it, to migrate. Then `postgres-access` runs `postgres/runtime-role.sh`, which brings
  `juice_app` (password `POSTGRES_APP_PASSWORD`) to: SELECT, INSERT, UPDATE and DELETE on every table of every schema, SELECT on the
  migration histories, nothing else. The API connects as `juice_app`. Both run each time the stack starts, so an upgrade, or a schema a
  module's migration adds, is granted before the API starts ([deployment guide](../../docs/deployment.md)).
- **PostgreSQL over TLS only** (2.2, G1). `postgres/pg_hba.conf` allows the network only with TLS and a password; the certificate is
  `secrets/tls/postgres.crt` from the local CA (`scripts/init.sh`), and the API, the migrator, `postgres-access` and the tests verify it
  and the host name. Inside the container, the socket stays open (health check, backups).
- **ClickHouse over TLS only** (2.2, G1). `clickhouse/tls.xml` opens HTTPS 8443 and native TLS 9440 to the network, the plain ports on
  the container's loopback only (health check, backups); the certificate is `secrets/tls/clickhouse.crt` from the local CA, and the API,
  the Collector, Grafana, the access containers, the scripts and the tests verify it and the host name.
- **Keycloak's back channel over TLS** (2.2, G1, #319). The API and Grafana reach the shared Keycloak at `https://keycloak:8443`,
  verified with dev-infra's `secrets/tls/ca.crt`, whose absolute path `scripts/init.sh` writes to `KEYCLOAK_CA_FILE` in `.env` (set it to use
  another); the issuer stays `http://PUBLIC_HOST:8080`.
- **Backups.** `scripts/backup.sh` (PostgreSQL) and `scripts/backup-telemetry.sh` (ClickHouse `otel`) write to
  `backups/`, which git ignores. Each run is a full backup and nothing prunes old ones. See the runbook.
- **Integration test tenant.** `--profile test` adds `otel-collector-test` on `127.0.0.1:14318`, the same configuration
  stamping the integration tests' tenant Id `0193f0aa-0000-7000-8000-0000000000f1` (once `local-test`), and the tests get their tokens from the Keycloak client `juice-platform-test`. What
  they write stays out of the tenant the running API works on. `tests/verify.sh` and `tests/load.sh` send to it too. Only
  `tests/breach-to-alert.sh` sends to the main Collector, because it waits for the running API's alert, so each run leaves
  a `breach-<id>` service in the Console.
- **Browser RUM (off by default, W-83, W-84).** `JUICE_RUM_ENABLED=true` in `.env` and `--profile rum` add the RUM Gateway (HTTPS on
  `127.0.0.1:4330` with `secrets/tls/rum-gateway.crt` from `scripts/init.sh`; `JUICE_RUM_GATEWAY_BIND` to publish it further), the public
  ingest point for browsers: it checks the app key and origin against the registrations the API writes to its `rum-gateway` volume
  (read-only to it; it refuses everything without them), limits rate per client (an IPv6 client is its /64) and per key, enforces size, schema, item times (a day back to ten minutes ahead) and sample rate,
  rebuilds the identity and masks personal data, then forwards under the source token the API issued it. Behind a proxy, list it in
  `JUICE_RUM_GATEWAY_KNOWN_PROXIES` (IPs or CIDRs) so its `X-Forwarded-For` counts; otherwise the client is the socket peer (on Docker
  Desktop every client then looks like the Docker host). A Collector of its own (`collector/rum.yaml`, `rum-collector`, 4321 TLS) admits only
  RumGateway tokens (`rum-gateway-tokens` in a volume of its own, `rum-collector-tokens`; neither RUM service mounts the backend token volume),
  and a database of its own: `clickhouse/rum-tables.sh` makes `rum` and `rum_writer` (`CLICKHOUSE_RUM_PASSWORD`, nothing on `otel`),
  gives `platform_reader` read access, Grafana none. Raw rows keep their registration's retention (1–90 days, 7 by default); the
  rollup keeps `JUICE_RUM_ROLLUP_TTL` (2160h). Without the profile nothing of it runs and no `rum` database exists.

## Grafana

The data source (`grafana/provisioning/datasources`) and the **Juice overview** dashboard are provisioned from files.
They are read-only in the UI. Anonymous access and sign-up are off.

### Sign-in (OIDC)

People sign in through Keycloak (realm `juice`, confidential client `grafana`, authorization code with PKCE). The
username/password form is hidden. Grafana roles come from the `grafana` client roles, which Keycloak puts in the
`roles` claim. Grafana re-reads the role at every sign-in.

| Demo user | Client role | Grafana |
|---|---|---|
| `alice` | `admin` | Admin of the organization (not Grafana server admin) |
| `erin` | `editor` | Editor |
| `victor` | `viewer` | Viewer |
| `nora` | none | refused (`role_attribute_strict`) |
| `adam` | none (platform `admin` only) | refused; a second platform admin, for the agents module's approvals that need a second person |

All demo users share the password `KEYCLOAK_DEMO_PASSWORD` from `.env`. To add a person, create the user in the
Keycloak admin console and assign a `grafana` client role.

- **Dev mode, shared.** Keycloak is the dev infrastructure's (`../../../dev-infra`, 19 Nov 2026): one realm `juice` for
  Observability, Juice.Notifications and the juice-layout demo, so one sign-in opens each (alice is also a Notifications platform
  admin; tess, a Notifications tenant admin, is an Observability viewer). It runs `start-dev` with its built-in database, and
  `dev-infra/keycloak/juice-realm.json` is imported when the container is created. Users added in the console are lost when the
  container is recreated, so put lasting changes in the realm file. Placeholders like `${GRAFANA_OIDC_CLIENT_SECRET}` in that file are
  filled from dev-infra's `.env`, whose `scripts/init.sh` takes them from this `.env` and says if the two differ.
  Users in the file have fixed ids. Grafana links each account to the token's `sub`, so a new id on re-import would
  lock the user out with `user.sync ... user not found`.
- **Separate clients, separate tokens.** The same realm serves the platform API: client `juice-platform` (the audience,
  with roles `viewer`, `operator`, `admin`) and `juice-platform-cli` (password grant, local only). Every client
  carries only its own roles (`fullScopeAllowed: false`). Without that, Keycloak adds the audience of every client
  whose roles a user holds, and a Grafana token would carry `aud: juice-platform`. `tests/verify.sh` checks this.
- **Two URLs for one issuer.** The browser reaches Keycloak at `localhost:8080`, and Grafana calls the token and
  userinfo endpoints at `https://keycloak:8443` on the compose network (verified with Keycloak's CA). `KC_HOSTNAME` keeps the issuer as
  `http://localhost:8080/realms/juice` for both.
- **The local `admin` account remains.** Its password is `GRAFANA_ADMIN_PASSWORD`. Use it for the API (basic auth),
  the test scripts, and break-glass access. Password sign-in through `/login` is refused (`auth.client.notConfigured`); only
  HTTP basic auth on the API accepts it.

The dashboard has these panels:

- **Traffic, from traces:** server and consumer spans, failures, and a p50/p95 table per operation.
- **Juice metrics:** `juice.mediator.*` requests and errors, `juice.messaging.consumed` by result, and outbox delivery outcomes.
- **Logs:** warnings and errors, with the correlation id and a link to the trace.
- **Host:** memory used and load average.

The service variable is presentation only, not a security control (§5.2). To change the dashboard, edit
`grafana/build-dashboard.mjs`, run `node grafana/build-dashboard.mjs`, then `docker compose restart grafana`.

**Explore access (§5.2).** Explore and ad-hoc queries are open to Editor and Admin. Viewers see dashboards only,
Grafana's default (`viewers_can_edit` off). Every query, from a dashboard, Explore or the API, runs as
`grafana_reader`:

- it can only read the `otel` database;
- time, rows and memory are capped by a profile the client cannot raise;
- it can't write, and it can't read `system.users`.

This instance and its ClickHouse credentials serve one deployment. The tenant boundary is the ClickHouse row policy
above, not a dashboard filter: it holds for every query Grafana sends, from a dashboard or Explore, except on the trace-ID
index (above).

## Tests

| Script | Checks |
|---|---|
| `tests/verify.sh` | Plain HTTP refused; missing and unknown token give 401; untrusted certificate refused. Forged tenant at resource, scope and record level, on traces, metrics and logs, is stored as only the trusted tenant. Redaction. TTL present. `grafana_reader` cannot write or read `system.users`, can't see this run's records of the integration tests' tenant or any other tenant in the last hour, and every table with the tenant stamp has both row policies; `platform_reader` still reads every tenant. The platform's own telemetry: `platform_monitor` can't read or write telemetry; the platform receiver refuses no token and an application token; the platform's and the Collector's metrics arrive under `juice-platform`, none under the deployment's tenant, with only allowlisted attribute keys; discovery doesn't list them as services; `grafana_reader` sees none of it. Grafana data source healthy; anonymous access refused. OIDC sign-in, run headless with curl through Keycloak: alice → Admin, erin → Editor, victor → Viewer, nora and a wrong password refused, no OIDC user is server admin; a Grafana access token carries no platform audience or roles. Prints this run's ingestion freshness. |
| `tests/verify.sh --outage` | Also: ClickHouse stopped, a record accepted and held in the exporter queue, then stored after ClickHouse returns. |
| `tests/verify.sh --rum` | Also, with `--profile rum`: each receiver refuses the other's tokens; a caller's tenant is replaced and a record without a 32-hex `juice.source.id` dropped; `rum_writer` can't touch `otel`, `grafana_reader` can't read `rum`, `platform_reader` reads every tenant; retention per row; the rollup's columns; `rum-tables.sh` run twice at once; backend ingest while the RUM Collector is down. Through the Gateway (needs the API with RUM on): a registration made over the API; a spoofed identity stored as the registration's; a canary (password, e-mail, bearer, query token, card number, raw user agent) stored without any of it; one 403 for a wrong key or origin; the Gateway's own token refused by the backend collector; spans dated 1970 or 2100 dropped; a 10 MB chunked body refused at once; refusals in `rum.gateway_metrics_sum`; a flood on one key refused while backend ingest stays fresh, another client of the key still admitted, and a forged `X-Forwarded-For` ignored; 503 without the snapshot and back after the worker's pass; 503 with the RUM Collector down; neither RUM container mounts the backend token volume, and `/rum` files are 0640, read through the Gateway's group. `e2e/run-all.sh` with `RUM=1` runs it. |
| `tests/breach-to-alert.sh [runs]` | Through the running platform: sends a failing service and times rule `service-error-rate` firing after its ForDuration (§9: ≤ 2 min). |
| `node tests/api-latency.mjs [seconds]` | Platform API reads at 20 requests/s, p50/p95 (§9: p95 ≤ 500 ms). |
| `tests/restore-drill.sh` | Backs up the platform database and the telemetry database, restores each into a scratch database, compares tables, reports the time. |
| `tests/load.sh [duration]` | telemetrygen v0.163.0 at the §9 reference rates (1,000 spans/s, 10,000 metric points/s, 1,000 logs/s) over authenticated TLS, with a freshness probe every 10 s. Reports p50/p95 freshness, stored counts, and Collector refused/dropped counts. Fails if p95 > 30 s. |

### Every browser journey and gated stack test, on a stack of its own

`e2e/run-all.sh` brings up an isolated stack (own compose project, free ports, own Keycloak, own secrets; the API with the test plugin `sample.jobs`),
runs every `console/e2e/*.mjs` journey and the `HostCollector_*` and `SampleService_*` tests against it, writes a summary and tears it down with
`down -v`. The shared stack is never touched. See [e2e/README.md](e2e/README.md).

### The scale steps, in a fresh checkout

`scale/steps.sh` (and `scale/run.sh`) sign in to the **shared** Keycloak as `victor` and `erin` with `KEYCLOAK_DEMO_PASSWORD` from `.env`. A checkout's own
`scripts/init.sh` writes a new random one, which the shared Keycloak does not know: every token then fails and the report says "no data" for the API reads and
the breach-to-alert runs. Put dev-infra's value in this checkout's `.env` (`KEYCLOAK_DEMO_PASSWORD=` in `../../../dev-infra/.env`), and run `npm ci` in `console/`
once, for the query mix (it needs `playwright-core`). `SCALE_PORT_OFFSET=<n>` runs the scale stack beside the working stack (every port n higher; the shared
Keycloak stays on 8080). `steps.sh`, `run.sh` and `seed-history.sh` refuse to start (exit 2) without either or without Keycloak's CA file, and `seed-history.sh` also without the
baselines config (`node scale/config.mjs --baselines --out ../../build/scale/baselines-config`).

### Measured (2026-10-30)

Hardware: Windows 11 developer workstation, Docker Desktop 29.9.1.

- **Idle:** `tests/verify.sh` freshness 1.5 s (three OTLP posts, then poll until queryable).
- **60 s load at reference rates:** freshness p50 0.86 s, p95 1.36 s (target p95 ≤ 30 s). Stored 60,010 spans, 593,263
  metric points and 60,007 logs. 0 refused, 0 enqueue failures, 0 send failures. This is a short run on one
  workstation, not the 30-minute release acceptance run.

## Not covered here

- **Forged-attempt counting.** A `count` connector before the strip step (§4 step 3) is optional and not configured.
  Forged values are deleted silently.
- **Collector self-metrics** are on the Prometheus endpoint (`:8888`), and scraped every 15 s into ClickHouse under the reserved tenant
  `juice-platform` with the platform's own metrics (Phase 11, [platform metrics](../../docs/platform-metrics.md)).
- **Persistent queue.** The queue is not on `file_storage`, and the Collector is not highly available.
- **Production deployment.** HTTPS for Grafana and Keycloak, Keycloak on a real database, OIDC for OTLP clients, credential rotation, real certificates, backups and an SBOM belong to the
  deployable profile.
