# Deployment guide (single-tenant)

One deployment serves one customer organization (requirements §2.1). Everything runs from `deploy/local`, the pinned
reference configuration. A production install uses the same files with real certificates, credentials and backups.

## Components

| Component | Version (pinned) | Role |
|---|---|---|
| OpenTelemetry Collector contrib | 0.163.1 | the only ingestion point: OTLP over TLS with bearer tokens |
| ClickHouse | 26.8.36.3 | telemetry storage (traces 30 d, logs 30 d, metrics 90 d) |
| PostgreSQL | 17.10 | platform state: inventory, health, rules, alerts, audit |
| Platform API and the Console | this repository (`Dockerfile`) | `/api/v1`, the discovery, health, rule and notification workers, and the Console (the product UI) on the same origin |
| Keycloak | 26.7.5 | OIDC for the Console, the API and Grafana (replace with the customer's IdP) |
| Grafana + ClickHouse plugin (optional) | 13.2.5 + 4.22.1 | only for customers who use Grafana: `docker compose --profile grafana` |

## Install

```bash
cd deploy/local
scripts/init.sh                                     # .env secrets, local CA and Collector certificate, OTLP token
docker compose --profile platform --profile test up -d --build --wait
tests/verify.sh                                     # ingestion, tenant stamping, redaction, Grafana, OIDC checks
docker compose --profile test stop otel-collector-test
```

The API's image restores every package from nuget.org (`nuget.config`) and needs no token.

`init.sh` takes the tenant Id from `JUICE_PLATFORM_TENANT_ID`, without asking: the tenant's Id from juice-tenants, a GUID (the tenant
pattern, juice-docs decision record). Without it, it is the local stacks' tenant, `0193f0aa-0000-7000-8000-0000000000a1`. Deployments that
share one identity provider each need their own `JUICE_PLATFORM_TENANT_ID`, or the provider's tokens can't tell them apart. Set `PUBLIC_HOST` before it runs, or run
`scripts/init.sh --reissue-cert` after changing it, so the Collector certificate names the address hosts send to.
`tests/verify.sh` sends through the test Collector, so its records stay out of the deployment's tenant.

The API creates the tenant from `JUICE_PLATFORM_TENANT_ID`, and refuses to start against a database that belongs to another tenant.

**Two PostgreSQL roles (2.2, G3).** The API connects as `juice_app`, which reads and writes rows and nothing else: it can't create, alter or
drop anything, and it reads the migration history without writing it. Each time the stack starts, two one-shot services run before it:
`platform-migrate` (the API's image as the schema's owner, `juice`, with `Database:MigrateOnly=true`) applies every migration (the
platform's, the notification pipeline's and each module's) and exits before any worker starts; then `postgres-access` runs
`postgres/runtime-role.sh`, which creates or updates `juice_app` (password `POSTGRES_APP_PASSWORD`, which `scripts/init.sh` adds to an
existing `.env`) and grants it every schema, including one a module's migration just added. Only `platform-migrate` holds the owner's
password. A file that layers another host over `platform-api` (its image, its module settings) gives `platform-migrate` the same, or the
module's migrations don't run and the API stops, naming the module and the migration. Started without `Database:Migrate` against a database
the migrator hasn't migrated, or as a role the script hasn't granted, the API stops and says which of the two to run. A host outside compose
does the same in order: the host with `Database:MigrateOnly=true` and the owner's connection string, `postgres/runtime-role.sh` as the owner,
then the host with the runtime role's. To rotate `juice_app`'s password, change `POSTGRES_APP_PASSWORD` and start the stack: the script sets
it again. `scripts/run-api.sh` (the API outside Docker, for development) still migrates on start as the owner (`Database:Migrate`).

**PostgreSQL takes TLS only (2.2, G1).** Over the network, PostgreSQL accepts a connection only with TLS and a password
(`postgres/pg_hba.conf`); one without TLS is refused. Its certificate, `secrets/tls/postgres.crt`, comes from the local CA (`scripts/init.sh`,
for `postgres`, `localhost`, `127.0.0.1` and `PUBLIC_HOST`), and every client checks it against `secrets/tls/ca.crt` and the host name
(`SSL Mode=VerifyFull;Root Certificate=...` for Npgsql, `PGSSLMODE=verify-full` for psql): the API, the migrator, `postgres-access`,
`scripts/run-api.sh` and the integration tests. A tool of yours that connects to the published port does the same. With your own PKI,
put PostgreSQL's certificate and key in `secrets/tls/postgres.crt` and `.key`, and your CA in `secrets/tls/ca.crt`. The quickstart
stays plaintext, like the rest of that demo. `tools/tls-groups.sh <project>` reports the key exchange each hop the API opens
negotiates. The API offers post-quantum X25519MLKEM768 first, but PostgreSQL 17 settles on classical `prime256v1`.

**ClickHouse takes TLS only (2.2, G1).** Over the network, ClickHouse listens on HTTPS 8443 and native TLS 9440 only (`clickhouse/tls.xml`);
its plain ports answer on the container's loopback alone, for its own tools (the health check, the backup scripts), and its MySQL,
PostgreSQL and interserver listeners are closed. Its certificate, `secrets/tls/clickhouse.crt`, comes from the local CA like PostgreSQL's,
and every client checks it and the host name against `secrets/tls/ca.crt`: the API over HTTPS (`Protocol=https` in its connection strings
and `ClickHouse:CaFile`, which it trusts for ClickHouse only), the Collector's exporters and Grafana over native TLS (`tls.ca_file`;
`secure` with `tlsCACert`), `clickhouse-access` and `clickhouse-columns` (`clickhouse/client-tls.xml`), and the scripts and tests on the
published port, now `127.0.0.1:8443`. With your own PKI, put ClickHouse's certificate and key in `secrets/tls/clickhouse.crt` and
`.key`. The quickstart stays plaintext here too.

**Keycloak's back channel over TLS (2.2, G1, #319).** The API and Grafana fetch Keycloak's metadata, signing keys, tokens and userinfo from
`https://keycloak:8443` on the `juice-dev` network, and check its certificate and host name against Keycloak's CA: the shared dev-infra
Keycloak's `secrets/tls/ca.crt` (its `scripts/init.sh` issues both), or the file `KEYCLOAK_CA_FILE` in `.env` names. The API trusts that CA
for the provider's calls only (`Auth:CaFile`), and requires HTTPS metadata again. The issuer and the browser's address stay
`http://PUBLIC_HOST:8080`: the sign-in page itself over TLS is a separate step (G4). The quickstart keeps its own Keycloak on plain HTTP.

The Juice.Notifications pipeline is embedded in the API, and it is the only way the platform sends (2.0): its tables are the platform
database's `notifications` schema, migrated right after the platform's when `Database:Migrate` is on (`Notifications:Database:Migrate`
overrides it). Alert transitions and acknowledgements become its requests, in the same transaction (an action request's notices are the agents module's); silences hold
escalations (`Notifications:HoldPassInterval`, 15 s, for silences that start or end by time; what a silence held is decided every
`Notifications:ReleasePassInterval`, 2 s).

**Upgrading from a build with escalation selection and chat (core 2.0 M5, D3).** Escalation selection and the Slack and Teams providers are the escalation module's. With
no module, the upgrade changes no data (no migration; `escalation_policies` stays, unread, and `/api/v1/modules` lists `escalation` in `unclaimed`), but behaviour changes:
no alert escalates from this build on (an escalation already running continues until its alert is acknowledged or resolved), a Slack or Teams integration reads unavailable and
its deliveries fail with "provider not installed", and the pipeline's Escalation policies page and the core's selection endpoints are gone. Add the module to get them back
(it adopts the table as it is); a provisioning file that names a chat integration keeps working, and should hold its URL in `addressRef`. The old
`Modules:escalation:Internal` switch is removed and ignored.

**Upgrading to a build with integration instances (the `integrations` module).** The module owns the database schema `integrations`
(its own `__ef_migrations_history`), migrated with the platform's when `Database:Migrate` is on. A site that applies migrations outside
the app (`Database:Migrate` false) can't start the new build until that schema exists, and the refusal names the module and the
migration. Apply `deploy/migrations/integrations.sql` first, in the same step as the upgrade: it is idempotent (`psql -d <database> -f
deploy/migrations/integrations.sql`), so it is safe to run again at the next upgrade. The module's tables are new and nothing of the
core's is touched. A core-only install (no plugin) then holds two empty tables. External references, mappings and relationship evidence
(integration core I2) add three more tables in the same schema (`external_refs`, `entity_mappings`, `relationship_evidence`) with migration
`IntegrationsRefsMappings`, in the same script: run it again at that upgrade. **Rolling back** past it needs nothing: an older build ignores the tables
(there is nothing to delete), and upgrading again finds its rows as they were.

**Integration plugins and secrets.** Plugins are trusted code compiled into the host (W-15). An instance holds secret *references*
(`env:` names with the prefix `Modules:integrations:SecretEnvPrefix`, default `JUICE_INTEGRATION_`, or `file:` paths inside the one
folder `Modules:integrations:SecretDirectory`, links resolved). Resolved values are removed from the text the core stores or logs (whole values, in their raw, URL-encoded, JSON-escaped and base64 forms), but
not a value inside a larger encoded blob, a partial echo, or one the plugin splits or hashes, and a plugin that injects its own `ILogger<T>`
instead of using the context's logger bypasses it. Do not give a plugin a secret you would not give its author.

An integration run that is abandoned without releasing its claim (a crash, a SIGKILL after the host's stop timeout, or a host stop slower than the 5 s grace) counts as one failed
run when its claim expires; three in a row (`FailedAfter`) make the instance Failed and fire the `integration-health` alert. A graceful stop or a lease handover releases the claim and counts nothing.

**Upgrading from 1.x** (the whole upgrade, with and without the private modules, is [below](#upgrading-from-1x-to-20)). 2.0 removes the legacy webhooks, the shadow run and the migration tool on purpose, so nothing in the old
configuration is ignored: each of these refuses the start, with a message that names the key that replaces it.

| Refused | Use instead |
|---|---|
| any `Webhooks:*` key (`Webhooks:File` included, and an empty value too) | endpoints, routes and the allowlist in the provisioning file (`Notifications:Provisioning:Path`, below); the other keys in the table that follows |
| `Actions:NotifyEndpoints` | a route in the provisioning file for the `observability.action.request.*` types (the agents module's) |
| `Notifications:Pipeline` other than `new` (`legacy`, `shadow`, empty) | remove it; `new` only logs that the key is obsolete |

| 1.x key | 2.0 |
|---|---|
| `Webhooks:File`, `Webhooks:Endpoints`, `Webhooks:Allowlist` | `Notifications:Provisioning:Path`: the provisioning file |
| `Webhooks:ConsoleUrl` | `Notifications:ConsoleUrl` |
| `Webhooks:Smtp:*` | `Notifications:Delivery:SmtpServers:<name>` (`Host`, `Port`, `Security`, `Username`, `PasswordRef`), named by an email integration |
| `Webhooks:AllowHttpToAllowlisted` | `Notifications:Delivery:AllowHttpToAllowlisted` |
| `Webhooks:ApiSecretEnvPrefix`, `Webhooks:ApiSecretDirectory` | `Notifications:Delivery:ApiSecretEnvPrefix`, `Notifications:Delivery:ApiSecretDirectory` |
| `Webhooks:AdditionalChatHosts` | an allowlist entry for the host |
| `Webhooks:MaxAttempts`, `RetryBase`, `RetryMax`, `ConnectTimeout`, `RequestTimeout`, `MaxResponseBytes` | `Notifications:Delivery:*`, the same names |
| `Webhooks:Enabled`, `Interval`, `BatchSize`, `MaxParallel` | `Notifications:Stages:<stage>:*` |

The database upgrades itself (migration `RemoveLegacyNotifications`): the legacy tables (`webhook_endpoints`, `webhook_allowlist`,
`webhook_deliveries`, `webhook_attempts`, `alert_escalations`, `shadow_comparisons`, `shadow_differences`) and an escalation policy's
`steps` and `stop_on_acknowledge` are dropped. Nothing is migrated: 1.x had no deployments to move. A database that still holds what a
shadow run kept is settled first: an undecided hold kept for a pipeline that hadn't started, and an unreplayed parked send, both from
`shadow` mode, are closed as `kept_in_shadow` (legacy had sent them); a silence's hold and an acknowledgement are left as they are.

### The provisioning file

`Notifications:Provisioning:Path` names a file of the pipeline's endpoints, routes and allowlist, keyed by the platform's tenant Id
(`Platform:TenantKey`, the same GUID as `JUICE_PLATFORM_TENANT_ID`). It is applied at start, in one transaction; the rows it lists are
`ManagedBy=config`, so the admin pages show them read-only; what it no longer lists is handed back to the admin pages (disabled). A file
that names any other tenant stops the pipeline's start (readiness `notifications` is unhealthy) and writes nothing; the platform runs on.
Secrets are `env:NAME` or `file:/path`, never in the file. A route's `match` uses the producer's labels: `type`
(`observability.alert.firing`, `observability.alert.resolved`, and the agents module's `observability.action.request.*`), `rule`, `environment` and `severity`
(`info`, `warning` or `critical`).

```json
{
  "tenants": {
    "0193f0aa-0000-7000-8000-0000000000a1": {
      "integrations": {
        "ops-webhook": {
          "channel": "webhook", "kind": "webhook", "secretRef": "env:OPS_WEBHOOK_SECRET",
          "targets": { "ops": { "address": "https://hooks.example.com/juice" } }
        }
      },
      "routes": {
        "critical-production": {
          "match": { "type": "observability.alert.*", "labels": { "environment": "production", "severity": "critical" } },
          "targets": ["ops"]
        }
      },
      "allowlist": [ { "destination": "10.20.0.0/16", "ports": [8443] } ]
    }
  }
}
```

A chat integration (the escalation module's channels, `slack` and `teams`) is declared the same way, with its secret webhook URL behind `addressRef`, never `address`
(a core-only site keeps it and reads it as unavailable, "provider not installed"; the escalation module's providers check the URL when they send):

```json
"ops-slack": {
  "channel": "slack", "kind": "slack-webhook", "settings": {},
  "targets": { "ops-chat": { "addressRef": "env:OPS_SLACK_WEBHOOK_URL" } }
}
```

`Notifications:ConsoleUrl` is the Console's address for the links in notifications: an absolute `http` or `https` URL with no user
information, query, fragment, whitespace or control character, at most 2,048 characters; a value that isn't refuses the start (the message never
repeats it). The link is the address as written, without its trailing `/`, then `/` and the page (`https://Console.Example.com:443/alerts/<id>`):
it is not normalised.

### The Console's bell (the embedded inbox)

Off by default: with `Notifications:Inbox:Enabled` unset the host is what it was, nothing is mapped, and no alert names a person. Set it, and
the people who sign in to the Console with a role get an inbox item for each alert that fires, in the bell of the Console's header. There is no
preferences page, no push, and no backfill.

| Key | Default | Notes |
|---|---|---|
| `Notifications:Inbox:Enabled` | `false` | maps the inbox API and hub under `/notifications` (`/notifications/api/v1/tenants/{id}/me/inbox…`, `/notifications/hubs/inbox`) |
| `Notifications:Inbox:Roles` | `["operator", "admin"]` when the key is absent | the roles that get an item for each firing alert; any of `viewer`, `operator`, `admin`, in lowercase, each once. A list you set replaces the default (`["viewer"]` is exactly the viewers). A key that is there and empty (`"Roles": []`) refuses the start: it is not the default |
| `Notifications:ConsoleUrl` | none | required when the inbox is on: an item links to its alert in the Console |
| the Console's `config.json` `inbox` | `false` | `true` puts the bell in the header, for a host whose inbox is on |

How it works, and what it does not do:

- **A person is whoever signed in.** When someone calls their inbox (the bell does on load) or connects to the hub, the host records them (their
  subject and name, from their own token) and the Console roles the token carries. An alert then names the configured roles, and each person
  recorded with one of them within the last 30 days gets an item. Nobody is asked of the identity provider: there is no service account or secret.
- **Someone who has never signed in gets nothing,** and no item is added for them later. Slack, email and the routes stay the guarantee; the
  inbox is for people who are using the Console. A role not seen on a sign-in for 30 days stops counting, so someone whose role was removed drops
  out without signing in.
- **Only this deployment's people.** The token's `platform_tenant` claim must be this deployment's tenant key (as the admin pages and
  `/api/v1/platform/status` require it), the token must be a person's (a client's own token, whose `client_id` is its `azp`, never is one), and
  it needs a subject and at least one Console role. Only `viewer`, `operator` and `admin` are ever recorded.
- **Acknowledging** the alert (in the Console, or by the API) updates every item of it, and so does its resolving. An item has no acknowledge
  or action button of its own here, since nothing in the host answers it; a viewer reads their items and cannot act on the alert.
- **The hub's token is in its URL.** A browser cannot set a header on a WebSocket, so the Console's session passes its token as `?access_token=`.
  The host reads it only on `/notifications/hubs/inbox`, and only when the query holds one value; on any other path it is ignored. A request log
  would write that query, so while the inbox is on the host does not log `Microsoft.AspNetCore.Hosting.Diagnostics` (its "Request starting" and
  "Request finished" lines) below `Warning`, for every logging provider whatever the `Logging` configuration says. Nothing else of the host
  may record that path's query string either: `UseHttpLogging` or W3C logging with the query fields, a reverse proxy or load balancer, or
  AspNetCore tracing instrumentation that records `url.query` (the platform's own telemetry has none).
- **Turning it off** is safe at any time: a notice a silence was holding, or one waiting for the pipeline to start, is sent to its routes without
  the role recipients; items that exist stay in the table, and are no longer served.
- **Several replicas** each tell their own hub sessions: a session on another replica sees a change on reload or reconnect.

The pipeline's other settings are the `Notifications` section's (`Stages`, `Delivery`, `Retention`, …).

If the pipeline's start fails (its migration or provisioning), `/health/ready` reports it (check `notifications`) and the platform runs on.
What the platform would have sent is kept and sent once a restart brings the pipeline up.

## Configuration

| What | Where | Notes |
|---|---|---|
| Tenant | `.env` `JUICE_PLATFORM_TENANT_ID` | the tenant's Id (a GUID); stamped by the Collector, provisioned by the API; a deployment named before the tenant pattern moves to its Id once (below) |
| OTLP clients | a source and its tokens, issued by the API (`telemetry-sources.md`); shared tokens in `secrets/otlp-tokens` still accepted in 2.2 | the Collector stamps `juice.source.id`; issuing and revoking need no restart |
| Integration instances | `secrets/integration-otlp-tokens`, one `jit_<plugin>_<instance>_<secret>` per line (`scripts/integration-token.sh`) | the Collector reads the instance and kind from the token on port 4320; restart after a change (runbook, `integrations-ingest.md`) |
| Rules | `rules.json` (`Rules:File`), or the API and Console | validated at start; an invalid rule stops the API; every change audited |
| Endpoints, routes and allowlist | the provisioning file (`Notifications:Provisioning:Path`), or the Notifications admin pages | secrets as `env:NAME` or `file:/path`, never in the file; the file's rows are read-only on the pages |
| Secrets for delivery channels (the pipeline's integrations) set on the admin pages (Console: Alerts, Alert notifications, **Delivery channels**; not Configure, Integrations, which is the core's integration instances) | environment variables named `Notifications:Delivery:ApiSecretEnvPrefix` (default `NOTIFICATIONS_SECRET_`) + a name, or files directly in `Notifications:Delivery:ApiSecretDirectory` | the pages refuse any other reference, so an admin can't name other secrets on the host; the file may name any |
| Email channels | `Notifications:Delivery:SmtpServers:<name>`: `Host`, `Port` (587), `Security` (`StartTls`, `SslOnConnect`, `None`), `Username`, `PasswordRef` | an email integration names the server; without it, email is refused |
| Slack and Teams | The integration's URL behind a secret reference (`addressRef`, never `address`) | the escalation module's providers send them (they post only to Slack and Teams hosts, plus what the allowlist lists); a core-only site keeps such an integration but reads it as unavailable ("provider not installed"), and still starts |
| Links in notifications | `Notifications:ConsoleUrl` | optional; unset means no links; checked at start; required when the inbox is on |
| The Console's bell | `Notifications:Inbox:Enabled` (off), `Notifications:Inbox:Roles` (`operator`, `admin`), and `"inbox": true` in the Console's `config.json` | opt-in; people recorded from their own sign-in; see [the Console's bell](#the-consoles-bell-the-embedded-inbox) |
| Health policy | `Health` section (environment `Health__…`) | grace, thresholds, critical dependencies, service weights |
| Retention of finished rows | `Retention` section (environment `Retention__…`): `Enabled` (**off until enabled**), `Interval` (1 h), `Batch` (500), `MaxBatchesPerPass` (200), `SilencesDays` (90), `IncidentsDays` (365), `NotificationHoldsDays` (30), `SecurityEventsDays` (90) | see [Retention](#retention-of-finished-rows); out-of-range values refuse the start, naming the key |
| Incident notices | `Incidents:Notifications` section: `Enabled` (true), `PollInterval` (5 s), `MaxAge` (24 h), `Batch` (100) | core `observability.incident.opened`, `assigned` and `resolved` notices, sent from the incident's own events by a leased worker; they hold no note text and have no actions. Escalating an incident is not a core feature |
| Users and roles | the IdP | Console and API: client `juice-console` (public, PKCE) issuing tokens for `juice-platform` with roles `admin`, `operator`, `viewer` and the `platform_tenant` claim; Grafana (optional): client `grafana` roles `admin`, `editor`, `viewer` |
| Console sign-in | `wwwroot/config.json` in the API image | `{"apiBase": "", "auth": {"issuer": "<IdP>", "clientId": "juice-console", "scope": "openid profile email"}}`; mount your own file over it. `auth.requireHttps` (default `"remoteOnly"`: plain HTTP only for localhost) is `false` only for a local stack. `auth.roleClaim` must match the API's `Auth:RoleClaim`; see [Identity provider](#identity-provider) |
| Grafana links | `Integrations:Grafana:BaseUrl` | optional; unset means no links |
| The platform's status | `/health/platform` (anonymous, `ok`/`degraded`, 503 when degraded) and `/api/v1/platform/status` (operators); `Telemetry:CollectorHealthUrl` to include the Collector | for alerting probes, not liveness or readiness (every replica answers the same); see [the platform's status](platform-metrics.md#the-platforms-status) |
| The Overview's platform panel | `/api/v1/platform/overview` (operators); `Telemetry:CollectorMetricsUrl` (the Collector's own metrics page, `http://otel-collector:8888/metrics`) for the ingestion figures | the capacity view and its `Capacity:CalibrationFile` belong to the capacity module (core 2.0 M5); without it the panel judges ClickHouse's CPU at fixed shares (see [the panel](platform-metrics.md#the-overviews-platform-panel-and-the-capacity-view)) |
| The platform's own metrics | `Telemetry:Otlp:Endpoint` (the Collector's platform receiver, `https://otel-collector:4319`), `Telemetry:Otlp:TokenFile` (`secrets/platform-otlp-token`), `Telemetry:Otlp:CaFile`; `ClickHouse:MonitorConnectionString` (user `platform_monitor`) | on by default (`Telemetry:Enabled`); stored under the reserved tenant `juice-platform`, never the deployment's; see [platform metrics](platform-metrics.md) |
| The API's ClickHouse queries | `ClickHouse:Api`: `MaxConcurrent` (8 per replica), `QueueTimeout` (5 s), `MaxExecutionSeconds` (20), `MaxThreads` (2) | searches and the Console's other telemetry pages; past `MaxConcurrent` a query waits up to `QueueTimeout`, then the API answers 503 "Busy, try again" with `Retry-After`; so does a query ClickHouse cuts or refuses under load, and (since 2.0) a query whose client timeout runs out after the connection opened: it was a 500 before. A timeout while connecting is "Telemetry store unavailable" (503, `Retry-After: 15`). `MaxConcurrent` × `MaxThreads` (16) is the most of ClickHouse's cores searches take from one replica, so ingest and the workers keep the rest; with more replicas, divide. The workers' queries aren't bounded here |
| Discovery of metrics-only resources | `Discovery:MetricsInterval` (5 min; 0 reads the metric tables every pass) | discovery reads spans and logs every `Discovery:Interval` (30 s), and the metric tables, most of the rows, on their own checkpoint every `MetricsInterval`. A resource seen only through metrics appears, and its last-seen time moves, up to this much later; keep it well under `Discovery:InstanceInactiveAfter` (15 min). At 30 s each metric point was read about 20 times, about half a ClickHouse core at 1× ingest |
| Health liveness reads | `Health:LivenessOverlap` (1 min) | the health worker remembers each resource's last-seen time across passes and reads only from the previous pass's end less this, instead of its whole 5-minute window every 30 s. When ingestion runs late, the read reaches back further by as much as the newest row remembered trails the previous end, so a backlog widens the read instead of losing rows; a runner without memory (a restart or a change of leader) reads the whole window, and so does a pass at least every `Health:LivenessFullRead` (2 min), so one service whose rows are all stored late (long spans: a span is written when it ends) is still seen if it is less late than `FreshnessGrace` less this, less `Lag` and a pass (about 2.5 min). The whole reads raise health's liveness reads from about 3 to about 5 a row (10 before Phase 11) |
| Collector export concurrency | `sending_queue.num_consumers` (16 per exporter) and the ClickHouse driver's pool, `connection_params: max_open_conns` and `max_idle_conns` (32), in `collector/config.yaml` | an exporter sends about min(pool, consumers × the tables an export inserts at once) × batch ÷ the insert's wait: the pool caps the inserts in flight. At the driver's default of 10 the metrics export stopped near 110,000 points/s at the ingest ceiling, with 32 consumers as with 16; at 32 connections it stored 99.6 % at 20× (about 200,000/s), at the new cap. Raise the pool with the consumers. Each exporter has its own pool: up to 96 connections, against ClickHouse's `max_concurrent_queries` (1000 in the image's config; the inserts, searches and workers together stay far below it). The insert's wait: each returns only after ClickHouse's async insert flushes it, about 200 ms (its busy timeout). At 4 the metrics exporter stopped near 85,000 points/s at 10× load and refused the rest; at 16 it took all 100,000/s, the queue at a sixth of its bound. Async insert gathers concurrent inserts into one part, so more consumers don't make more parts |
| Platform database connection | `ConnectionStrings:Platform` (Npgsql) | GSS encryption is turned off unless the string sets `GSS Encryption Mode`: Npgsql's default probes Kerberos through the native GSSAPI library on every new connection, and that probe crashed the API in a burst of new connections. Set it only if the database really uses Kerberos encryption |
| Notification planning at once | `Messaging:Local:MaxConcurrency` (8) | how many alert transitions a replica plans notifications for at once, each with a PostgreSQL connection; a burst (an incident opening many alerts) waits its turn. Keep this, `Rules:MaxConcurrency`, the pipeline stages' `Notifications:Stages:<stage>:MaxParallel` and the API's requests within the connection pool (Npgsql's `Maximum Pool Size`, 100 by default), and the pools of every replica, plus one connection per leased worker, within PostgreSQL's `max_connections` (100 by default) |
| Restarting the API | the container's restart policy (`restart: unless-stopped` in the compose file) or the service manager's | a crashed API is started again; without one every worker stays down until someone notices |
| Grafana's data | ClickHouse user `grafana_reader` with the row policy `grafana_tenant` (`clickhouse/init-users.sh`, applied by the `clickhouse-access` service, which the Collectors, the API and Grafana wait for; needs `JUICE_PLATFORM_TENANT_ID`) | Grafana sees only this deployment's tenant, even when one ClickHouse holds more than one; except on the trace-ID index (`otel_traces_trace_id_ts`), which Grafana's trace view needs and which has no tenant: from it a Grafana user can list every tenant's trace IDs and times (no span content), so share one ClickHouse between deployments only if that is acceptable; `tests/verify.sh` checks every table with the tenant stamp has the policy |

Every one of these files lives in version control (requirements §6.1). Changes take effect on the next API start, with
an audit record for each. What the API creates lives in the platform database instead, also audited: the [runbook](runbook.md#change-rules-endpoints-or-the-allowlist) says which side owns what.

### Service down

`rules.json` ships `service-down`, enabled: a Critical alert for each service and environment whose health is Offline, about 10 minutes after its last telemetry (the 5-minute
freshness grace, then `ForDuration` 5 minutes), resolved after 2 minutes of telemetry. It reads the health states in the platform database and runs no ClickHouse query. Only `Offline`
counts: every other state, `Unknown` included, reads as up. The alert page says why, with the time of the last telemetry. An outage also raises **Service traffic stopped**; that is expected while the service is down.

Safety rules hold the alert rather than fire or resolve it (whitebook W-51):

- Health that was not evaluated within the rule's window (5 minutes) is no data: nothing fires or resolves, and the alert shows `held`. This is also what a stopped health runner or an unreadable
  ClickHouse looks like (the health pass fails before it writes, so every state goes stale): the Critical rule `platform-health-stalled` fires instead, 5 minutes after the last successful pass (see below).
- When no service in an environment has fresh telemetry, the unscoped rule raises one alert for the environment (`environment:<environment>`) and holds that environment's per-service alerts. A dead Collector
  therefore raises one alert per environment, not a Critical per service. This can hide one service's outage while its whole environment is silent: the environment alert is the signal then.
  A rule that names a service (`"Service": "<name>"`) does not apply this hold: it alerts for that service when it is Offline, even alone in its environment.
- A service that has been Offline for more than 1 day opens no new alert, and an environment whose Offline services are all past that day opens none either. An open alert, a service's or the environment's, is held
  (neither fires nor resolves) until telemetry returns or the services are retired (after `Discovery:ServiceRetireAfter`, 14 days by default), which closes it. An upgrade with long-dead services stays quiet.

A service that is meant to stop (an on-demand site, an IIS application pool's idle timeout) shows as Offline too, and alerts. A rule's scope is one service and/or one environment, so to leave such services out
set `"Enabled": false` on `service-down` in your copy of `rules.json` and add one rule per service you do want watched (`"Service": "<name>"`), or one per environment (`"Environment": "production"`).
A site that keeps its own copy of `rules.json` adds the entry by hand. A Critical alert reaches people through a route that matches `severity: critical` (the provisioning file above); there is no default route.
An environment's alert is keyed `environment:<environment>` (the previous build keyed it `service:*@<environment>`, which a service named `*` shares): on upgrade an alert still open under the old key is resolved at the next evaluation, and the environment's alert opens again under the new key if it is still silent.
Rolling back to a build before the `ServiceDown`, `ScrapeTargetDown` or `HealthStalled` templates: disabling their rules is not enough, because the older build fails to read a rule row it doesn't know (even a disabled one) and does not start. First delete the three rules and their alerts (the alerts' transitions go with them; an incident that links one of those alerts has to be unlinked first), and remove the three entries (`service-down`, `scrape-target-down`, `platform-health-stalled`) from your `rules.json`, which the older build can't bind:
`DELETE FROM alerts WHERE rule_id IN (SELECT id FROM rules WHERE key IN ('service-down', 'scrape-target-down', 'platform-health-stalled')); DELETE FROM rules WHERE key IN ('service-down', 'scrape-target-down', 'platform-health-stalled');`
Upgrading again seeds them from `rules.json`.

### Scrape target down

`rules.json` ships `scrape-target-down`, enabled: a Warning alert for each Prometheus target ([prometheus.md](prometheus.md)) whose scrapes all failed (`up` 0) in a 1-minute window, for 3 minutes. It names the job
and the target (`instance`), one alert each, and resolves 1 minute after a scrape succeeds again. It reads one ClickHouse query a minute on the receiver's `up` points, and it fires only for a target that is still being
scraped: a target that is removed from the scrape configuration, or a stopped Collector, leaves no points, which is no data, so an open alert stays as it is until the target is scraped again. A stopped Collector
is what the environment alert of **Service down** is for. Nothing alerts when no site scrape is configured.

**Ending an alert for a target you stopped scraping for good:** an alert that is open when the target goes away stays open (held) and no alert resolves by itself while the job still has other targets. It closes
when the job has sent nothing for `Discovery:ServiceRetireAfter` (14 days by default), which retires its service: that is the case of a job's only target. A target removed from a job that keeps reporting has no such
end yet (an open gap): disable `scrape-target-down` to close its alerts (that closes every target's, so add a rule scoped to the job, `"Service": "<job>"`, for the targets you still want watched). Rolling back to a build before this one: delete the rule and its alerts first, as described under **Service down** (disabling it is not enough).

### Platform health stalled

`rules.json` ships `platform-health-stalled`, enabled: one Critical alert for the deployment when no health pass has completed for 5 minutes (it resolves after 2 minutes of passes less than 1 minute old). A
successful pass stamps every health state in one transaction and a failed one writes nothing, so the age of the newest state in PostgreSQL is the time since the last success: an unreadable ClickHouse or a stopped
health worker raises it, and it holds **Service down** meanwhile. It reads PostgreSQL only, so it works when ClickHouse is the problem. A dead Collector with ClickHouse up is not this alert: passes continue and
**Service down** raises the environment alert. No health states yet (a fresh install) is no data: it never fires and an open alert keeps its state. A site that runs no health pass anywhere (`Health:Enabled=false` on every replica)
disables this rule, or it pages once on the old states. The age is measured from the start of a pass, so passes that always take over 1 minute keep the age in the 1 to 5 minute band (a fired alert never resolves) and
passes over 5 minutes long fire it every time.

It does not see the rules worker itself dying: nothing evaluates it then. Watch `juice.observability.worker.since_last_pass{worker="rules"}` from your own monitor. A dead-man cause for the rules worker is a follow-up.
Opt out by setting `"Enabled": false` on `platform-health-stalled` in your copy of `rules.json`. For the health interval plus one minute (90 seconds by default) after a host starts, on that host's own clock, it holds, so a restart after a long outage doesn't page before the first health pass has written. Rolling back to a build before this one: delete the rule and its alerts first, as described under **Service down** (disabling it is not enough).

### Retention of finished rows

Silences, incidents and the core's notification rows (`notification_holds`, `notification_parked_calls`) otherwise grow for ever. A leased
worker, `retention` (one replica at a time), deletes only what is finished and unreferenced, per tenant, in batches. **It is off until
`Retention:Enabled` is true** (one setting; the default is the owner's to change). With it off nothing is deleted and the worker isn't started.

| Kind | Deleted when | Default age |
|---|---|---|
| Silences | cancelled, or ended and not repeating weekly, that long ago, and no hold names it | `SilencesDays` 90 |
| Incidents | resolved that long ago (their alert links and events go with them) | `IncidentsDays` 365 |
| Holds | decided that long ago | `NotificationHoldsDays` 30 |
| Parked calls | replayed that long ago | `NotificationHoldsDays` 30 |
| Security events | refusals (audit records with the outcome Denied, which hold the caller's address) that long ago; the other audit records stay | `SecurityEventsDays` 90 |

- **Never deleted:** active, future or weekly-repeating silences (until cancelled), a silence an undecided or recent hold names, open
  incidents, undecided holds and unreplayed parked calls. The engine's own deliveries keep `Notifications:Retention` (90 days, in-flight ones never purged).
- **Batches.** Each batch deletes at most `Batch` rows in one transaction, takes rows with `FOR UPDATE SKIP LOCKED` (a row someone is changing is left for the next pass)
  and checks the age and state again in the `DELETE`. A pass runs at most `MaxBatchesPerPass` batches per tenant and kind; a bigger backlog continues at the next `Interval`.
- **Audit.** Every batch writes one `retention.purge` audit record (actor `system:retention`, the kind and the count) in the batch's transaction, and counts
  `juice_retention_purged_total{kind}` ([metrics](platform-metrics.md)). The audit says how many rows went, never which.
- **The first pass after enabling** deletes everything already older than the limits, in batches of `Batch`. Purged history is gone; take a database backup first if you may want it.
- **Schema.** With `Retention:Enabled` and `Database:Migrate` false, a pending migration stops the host (apply the migrations, or start once with `Database:Migrate=true`).
- **A host that publishes incident events** to a module gets `IncidentChangedEvent` with change `purged` (state `Resolved`) for each incident retention deletes.

### Upgrading and rolling back

- **Hardening H1** (migration `H1Hardening`, additive): incidents gain an assignee (`assignee_subject`, `assignee_name`, `assigned_at`), incident events gain `assignee_subject`
  and `noticed_at` (set to the event's time for every existing event, so the first start sends no notices for history), and silences gain `subject_keys`. Retention is off after the upgrade:
  nothing is deleted until you set `Retention:Enabled=true`. The migration backfills `incident_events.noticed_at` while holding the table's lock, so on a very large table readers on old-build replicas wait during the upgrade. **Rolling back:** an older build ignores the new columns, which can stay, but it also ignores every silence's subject keys, and that
  can fail open in two ways. A silence that names only subject keys has no other scope there, so it matches nothing and its notifications are sent. Worse, a silence that combines a
  subject key with a rule key, a service, host, environment or maximum severity (what **Silence this instance** saves: rule `integration-health` plus `integration:<id>`) keeps those and loses the subject narrowing, so on the
  older build it holds **every** matching alert, here every integration instance's health alerts, with no warning (silences with no subject key are unaffected). Before rolling back, list the silences that carry subject keys and cancel them
  (or re-create them by service, which an older build understands):
  `SELECT id, tenant_id, rule_keys, subject_keys, starts_at, ends_at, repeat_weekly FROM silences WHERE subject_keys <> '{}' AND cancelled_at IS NULL AND (repeat_weekly OR ends_at > now());`
  The ones still in effect are the ones that matter (cancelled and ended silences are harmless). Cancel each in the Console (Silences) or with
  `DELETE /api/v1/tenants/<tenant id>/silences/<id>`.

SLOs are the `slos` module's now, not the core's: the core keeps their tables and their burn rules' keys, and a site with no module for them leaves both as they are (`GET /api/v1/modules` lists `slos` under `unclaimed` while it holds rows).

- **Rolling back to a build without burn alerts** (before Phase 9 milestone 2): that build can't read the `SloBurn` template, and its
  rule scheduler would fail on every tick; nothing in it would resolve an open burn alert either. Before rolling back:
  1. Stop counting on every replica of the module that raises burn alerts, and restart them. With no replica counting, the module resolves
     the open burn alerts at startup and says so in its log; resolves are notified as usual. While any replica still counts, it leaves them,
     since they're still being judged.
  2. Set the three rules aside:
     `UPDATE rules SET template = 'ErrorRate', enabled = false, definition = jsonb_set(definition, '{Template}', '"ErrorRate"') WHERE managed_by = 'platform' AND key IN ('slo-fast-burn', 'slo-slow-burn', 'slo-slow-burn-3d');`
  3. Roll back. Upgrading again puts the rules back as they were (the module that raises burn alerts restores a rule only in exactly this shape: platform-managed,
     disabled, template `ErrorRate`, one of the three burn keys; any other rule holding a burn key stays as it is and is reported as a conflict); their alerts keep their history either way.
- **Rolling back below integration instances** (before integration core I1): that build doesn't know the `IntegrationHealth` template or the `Integration`
  health subject, and an unknown enum value fails it when it reads a rule or an alert. The rule is made only when the first instance fails, so a
  deployment that never ran an integration has nothing to remove. Otherwise, before rolling back, delete the `integration-health` rule and its alerts
  (an incident that links one of those alerts has to be unlinked first; the alerts' transitions go with them):
  `DELETE FROM alerts WHERE rule_id IN (SELECT id FROM rules WHERE key = 'integration-health'); DELETE FROM rules WHERE key = 'integration-health';`
  The `integrations` schema can stay, since an older build never reads it. Upgrading again makes the rule the next time an instance fails.
- **Upgrading to the resource columns** (1.3.0, Phase 11 R12): the platform reads twelve resource attributes (tenant, service namespace, environment, instance and version, host name and id, process id, container id, pod uid, namespace and name) from columns of their own, `JuiceTenant` and the like, instead of looking each up in `ResourceAttributes` row by row. That cut the workers' ClickHouse CPU by about 72 %, for about 0.07 cores at insert and in merges at 1× ([scale tests](scale-tests.md), Phase 11 fixes §8). The `clickhouse-columns` service adds them to the Collector's seven tables (`clickhouse/resource-columns.sh`) on every start, after the Collector has created its tables; the API and Grafana wait for it. Grafana's row policy `grafana_tenant` reads `JuiceTenant` too. Nothing is rewritten: each column is `MATERIALIZED` from the map, so ClickHouse fills it on insert, and a part written before the upgrade computes it from the map when read, with the same answers. Adding them is a metadata change, quick on any amount of data. On a running stack after an update of the scripts, `scripts/apply-clickhouse-access.sh` applies both. `tests/verify.sh` checks them. **Rolling back:** an older build reads the map and ignores the columns, which can stay; its `init-users.sh` sets Grafana's policy back to the map.

- **Upgrading to two PostgreSQL roles** (2.2, G3): run `scripts/init.sh` (it adds `POSTGRES_APP_PASSWORD` to `.env`), then start the stack as
  usual: `platform-migrate` migrates, `postgres-access` creates `juice_app` and grants it what exists, and the API starts as it. Nothing in the
  data changes. A host layered over `platform-api` needs its `platform-migrate` in the same step (above). **Rolling back:** an older build's
  compose file connects as `juice` again and migrates on start; `juice_app` can stay, or `DROP OWNED BY juice_app; DROP ROLE juice_app;`.
- **Upgrading to PostgreSQL's TLS** (2.2, G1): run `scripts/init.sh`, which issues `secrets/tls/postgres.crt` from the local CA (an install
  whose CA came from elsewhere is told to put one there), then start the stack: PostgreSQL restarts with TLS on and the clients connect with
  it. Nothing in the data changes. A client without TLS is refused from then on, so upgrade every
  client in the same step. A host layered over `platform-api` inherits its connection string and CA mount; anything else that reaches this
  PostgreSQL over the compose network (another stack's API on its database, say) needs `Host=postgres` (a name the certificate holds),
  `SSL Mode=VerifyFull;Root Certificate=<the CA>` in its connection string and `secrets/tls/ca.crt`
  mounted; a tool that connects to the published port, `sslmode=verify-full` and the CA. **Rolling back:** an older build's compose file
  starts PostgreSQL without TLS and with the data folder's own `pg_hba.conf`, as before.
- **Upgrading to ClickHouse's TLS** (2.2, G1): run `scripts/init.sh`, which issues `secrets/tls/clickhouse.crt` the same way, then
  start the stack: ClickHouse restarts with TLS on the network, and the API, the Collector, Grafana and the access containers reach it over
  TLS. Nothing in the data changes. The published port moves from 8123 (HTTP) to 8443 (HTTPS): a tool of yours on it needs `https://`
  and the CA (`curl --cacert secrets/tls/ca.crt`). A host layered over `platform-api` inherits its connection strings, `ClickHouse:CaFile`
  and CA mount; anything else on the compose network needs `Port=8443;Protocol=https` and the CA, or native `clickhouse:9440` with TLS.
  **Rolling back:** an older build's compose file starts ClickHouse with its plain ports, as before.
- **Upgrading to Keycloak's TLS back channel** (2.2, G1, #319): the shared Keycloak must serve 8443 first (dev-infra after its PR #7: `git
  pull`, `scripts/init.sh`, `docker compose up -d --wait`). Then start the stack: the API and Grafana move to `https://keycloak:8443`. With
  another provider, set `Auth:Authority` to its HTTPS address and `Auth:CaFile` (or `KEYCLOAK_CA_FILE`) to its CA, or leave it empty when
  the system trusts it. **Rolling back:** an older build's compose file goes back to `http://keycloak:8080`, which the shared Keycloak still serves.

### A webhook endpoint

An endpoint is an integration with a target, and a route that sends the platform's alerts to it, in the provisioning file (see the sample
above), or the same on the Notifications admin pages.

- **Allowlist.** Private receivers need an allowlist entry (a CIDR or a host name, and its ports; none is 443 only), and plain `http`
  to one needs `Notifications:Delivery:AllowHttpToAllowlisted`. Loopback, link-local and cloud-metadata addresses are never reachable.
- **Signing.** Requests are signed with HMAC-SHA256 in the Standard Webhooks form:
  - headers `webhook-id`, `webhook-timestamp` and `webhook-signature: v1,<base64>`;
  - the signed content is `{id}.{timestamp}.{body}`.
- **Receiving.** Receivers should:
  - verify the signature with a constant-time comparison;
  - reject timestamps more than 5 minutes off;
  - deduplicate on `webhook-id`, since delivery is at least once.
- **The body** is the one 1.x sent, byte for byte (proved by `BodyParityTests`, against a frozen copy of the 1.x formatter): `id`, `type`
  (`alert.firing`, `alert.resolved`), `occurredAt`, `tenant`, `escalation`, `alert` and `links`.
- **Action requests** are the agents module's (core 2.0 M5, W-29): a route for `observability.action.request.*` gets their notices from the module, signed the same way; the module's guide has the bodies.

### Escalation

Escalation, with the Slack and Teams channels that go with it, is the escalation module's (core 2.0 M5, W-29; the private Pro distribution). A core-only
site has none of it:

- **Nothing escalates.** An alert still fires, sends and resolves exactly as before; the alert types' `escalate` step finds no `escalationPolicy` label (the core never sets
  it) and the engine notes that at Debug, not as a warning per notification. Escalations that were already running in the pipeline continue until the alert is acknowledged or
  resolved.
- **No policy page.** The pipeline's Escalation policies admin page is not offered: its endpoints answer 404, `GET /notifications/api/v1/access` doesn't list it, and the
  Console's menu has no entry for it. The core's own selection endpoints (`/api/v1/tenants/{id}/escalation-policies`) and the Console's escalation page are gone.
- **The data stays.** The `escalation_policies` table and its rows are kept, never read, and listed in `/api/v1/modules` `unclaimed` while they hold rows; no migration
  drops it. Add the escalation module and it adopts them as they are.
- **Chat integrations stay.** A provisioning file (or the admin pages' rows) naming a Slack or Teams integration is kept: it reads unavailable ("provider not installed"), a
  delivery to it fails with that reason, and the host starts and is ready. Keep its secret URL in `addressRef`.

With the module, which policy an alert escalates by is the module's selection (its own routes and Console page); the pipeline's policy (its steps, who is told after how
long, whether acknowledging stops it) is made on the Notifications admin pages as before. A silence still holds an alert's escalation (the pipeline's hold). One alert's
notifications, deliveries and escalation are read on the admin page of its correlation, `alert:{id}` (`GET /api/v1/tenants/{id}/alerts/{alertId}/notifications` returns that key,
the silences covering it and its incidents).

### The notification pipeline's dead-man alarm

The API watches the embedded pipeline and posts to one endpoint of its own when the
pipeline stops getting notifications out. The alarm never goes through the pipeline it watches.
- **Configure** `Notifications:DeadMan`:
  - `Url` and `SecretRef` (`env:NAME` or `file:/path`); without a `Url` there is no alarm;
  - `Allowlist` (`Destination`, `Ports`) and `AllowHttpToAllowlisted` for a private receiver, as for webhooks;
  - thresholds: `DueThreshold` (5 min; at least 2 min, twice the longest step and twice the stages' poll, or the API refuses to start),
    `FailingThreshold` (10) with `FailingFor` (10 min), `MinFailedAttempts` (5), `UndeliveredThreshold` (30 min), `KeptThreshold`
    (10 min), `ReadTimeout` (5 s), `ResendAfter` (15 min).
- **Causes:**
  - `stalled`: work due and not taken past `DueThreshold`, on two reads in a row;
  - `failing`: a stage's rows failing their steps, on two reads `FailingFor` apart;
  - `no-success`: failed attempts and none that got out in the last 15 minutes, on two reads `FailingFor` apart;
  - `stuck-in-retry`: a delivery in flight past `UndeliveredThreshold`;
  - `unreadable`: the pipeline's health can't be read, on two reads in a row;
  - `not-started`: the pipeline didn't start (its migration or provisioning failed), for as long as that stands. Its health alone can read
    quiet then: what the platform sends is kept for it, so nothing is due or failing;
  - `kept`: a call or notification the platform kept for the pipeline while it was down, not handed over past `KeptThreshold`.
- **Body:** `type` (`observability.deadman.firing` or `.resolved`), `cause`, `detail`, `since`, `occurredAt`, `tenant`, `reconcile`, and
  `pipeline` (the stages and the sends, for diagnosis). Signed as webhooks are: verify it the same way.
- **Receiving.**
  - A cause is posted at most once per `ResendAfter`, while it stands and also when it clears and comes back (a resolve doesn't restart
    the wait), and resolved when it clears.
  - A cause that recurs within `ResendAfter` (15 minutes) of its last firing reaches the receiver only once it has stood out the rest of that window, though readiness shows it at once.
  - **Reconcile:** whichever replica takes the alarm's lease (at start, or on a failover) first tells every cause as it stands, `firing` or
    `resolved`, with `reconcile: true`. A `resolved` for a cause that isn't open is a no-op, so a receiver can always act on it.
  - Each post has a fresh `webhook-id`: dedupe on it, as for webhooks.

## Images

Two kinds of image carry 2.0. Neither holds a secret, and neither loads code at run time: the host lists its modules in code, so what an image
runs is what was compiled into it.

| Image | Holds | Where | Who can pull |
|---|---|---|---|
| **Core image** | the public core, no modules | `ghcr.io/pavellislabs/juice-observability` | anyone |
| **Distribution image** | the core plus the private modules of the editions you license, compiled in | a private package of the edition's registry | licensed customers |

**Tags.** A stable release carries `X.Y.Z`, `X.Y` and `latest`; `latest` and `X.Y` move only when that release is the newest stable one, so
a patch of an older line never takes them back. A prerelease (`2.0.0-rc.1`) carries only its exact version. The release notes of each release give its
image digests, and a production deployment should pin the digest, not a tag.

**Verify before you run.** The core image is built from the commit of its `api-*` release tag by the release workflow and signed keyless with
cosign: the signature names that workflow and tag, not a person or a key.

```bash
cosign verify ghcr.io/pavellislabs/juice-observability:2.0.0 \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-identity-regexp '^https://github\.com/PavellisLabs/Juice\.Observability/\.github/workflows/release\.yml@refs/tags/api-[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$'
```

**Reruns.** A release run reuses an image already on ghcr for that exact version only if it verifies as this workflow's, at the same commit, with its
provenance; it never signs a digest it did not build. If a run pushed the image but failed before signing, every rerun of that version fails until the
owner deletes that version on ghcr.

The SBOM (SPDX) and the build provenance (SLSA) are attached to the image and can be read from the registry:

```bash
docker buildx imagetools inspect ghcr.io/pavellislabs/juice-observability:2.0.0 --format '{{ json .SBOM }}'
docker buildx imagetools inspect ghcr.io/pavellislabs/juice-observability:2.0.0 --format '{{ json .Provenance }}'
```

A distribution image is signed with a key the edition publishes (a keyless signature would name a private repository in a public log), so it is
verified with `cosign verify --key <the edition's public key> <image>`; the key comes with your licence (`TBD (owner)`: where it is published).
Its labels give the version of every component, the core's included: read them with `docker inspect --format '{{ json .Config.Labels }}' <image>`.

**What the images share.** Both run as a non-root user, listen on 8080, serve the Console from the same origin and answer `/health/ready`. The
image is the API and its workers; ClickHouse, PostgreSQL, the Collector and the identity provider stay outside it, as in [Install](#install).
A site mounts its own `wwwroot/config.json` over the Console's ([configuration](#configuration)). `GET /api/v1/modules` says which image it is: the core
image lists no module but `core` and `integrations`.

Building the image yourself from this repository is `docker build .` at the root. The build needs no credentials; the published core image is built from stable pins only.

## Upgrading from 1.x to 2.0

2.0 removes features from the public core on purpose (see the [release notes](release-notes-2.0.md)), so there are two ways to upgrade a 1.x
installation, and the choice is whether it uses what moved: SLOs, correlation suggestions, the capacity view and load runs, escalation with Slack and
Teams, and agents. Both keep every row of the platform database.

**Before either:** take a backup (`scripts/backup.sh` and `scripts/backup-telemetry.sh`), read the table of refused 1.x keys under
[Install](#install) and fix your configuration, run `scripts/init.sh` for the integration token file ([below](#upgrading-to-20-the-integration-token-file)), and
read [Upgrading and rolling back](#upgrading-and-rolling-back). The API applies its migrations on start (`Database:Migrate`), and a database that belongs to another
tenant is refused.

**Before the modules, carry two settings over.** 1.x's compose file gave the core `Slos__File` (with `slos.json` mounted at `/config/slos.json`) and
`Capacity__CalibrationFile`; 2.0's does not, because the slos and capacity modules read them now. Put both in the settings and mounts of the host that runs the
modules. Without `Slos:File` the slos module **retires every SLO** the file no longer lists, which is all of them (the rows and their history stay, marked
retired); `Capacity:CalibrationFile` is where the capacity module reads its calibration.

### With the modules

Run a **distribution image** from the edition you license, or your own host that adds the modules' packages (`builder.AddObservabilityModule<T>()`,
[extensibility](extensibility.md)). A module declares the core versions it supports, and a host outside the range refuses to start before it is built.

- Each module's first migration **adopts** the tables 1.x created, keeping their names and data. It does nothing to a table that exists and creates it when it
  doesn't, so the same migration serves an upgrade and a fresh install. Ownership of the tables moves to the module; the bytes don't.
- `GET /api/v1/modules` lists the modules, and `unclaimed` is empty.
- **Agents.** Agents already enrolled keep working against a distribution that includes the agents module: the agent protocol and its port are the
  module's and unchanged, so there is no re-enrolment.
- **Settings keep their names.** `Capacity:*`, `Agents:*`, `ActionApproval:*` and `Notifications:*` mean what they meant. The `Modules:<name>:Internal` switches of
  the 2.0 alphas are removed and ignored.
- **URLs.** The API routes of the moved features changed ([release notes](release-notes-2.0.md#url-changes)); the Console's routes did not.

### Without the modules

Run the **core image**, or a host built from the core's packages alone. It starts and runs, and leaves the moved features' tables untouched:

- **Nothing is dropped, read or changed.** `slos`, `slo_versions`, `slo_buckets`, `slo_days`, `slo_hours`, `correlation_decisions`, `load_runs`,
  `escalation_policies`, `agents`, `agent_enrollment_tokens`, `agent_enrollment_failures`, `agent_commands`, `agent_bundles` and `action_requests` stay as 1.x left them.
- **`unclaimed`.** `GET /api/v1/modules` lists each moved feature that has rows under `unclaimed` (`slos`, `correlation`, `capacity`, `escalation`, `agents`),
  and the log says so once at start, naming the tables. The list is null until the check at start has answered, and when the database could not be read: unknown, not empty.
- **Rules of a template no module runs** (an SLO burn rule, for example) are kept, shown as *template not installed*, and not evaluated; their open alerts are
  held as they are. Route or silence them, or add the module.
- **Escalation and chat.** No alert escalates, and a Slack or Teams integration reads unavailable ("provider not installed") and fails its deliveries;
  see [Escalation](#escalation).
- **Agents: the refusal.** A host with `Agents:Enabled=true` and no agents module **refuses to start**, so an enrolled agent is never left half-trusted. The
  message reads: *Agents:Enabled is true and this host has no 'agents' module. Install and add the agents module, or set Agents:Enabled to false.* Take
  `Agents:Enabled` out of the configuration, or add the module. See [Juice Agents](#juice-agents).
- **Approvals** in the Console's inbox answer `interaction_unhandled`; pending action requests stay pending.

Adding a module later is the first path: the module adopts the rows as they are. Going the other way costs no data either, but the moved features stop.

### Rolling back to 1.x

Roll back by restoring the backup you took before upgrading. 2.0's migrations drop the legacy notification tables (`RemoveLegacyNotifications`,
[above](#install)), so a 1.x build can't run on an upgraded database. 1.x stays MIT, and the 1.x support window is `TBD (owner)` (recommendation: six
months of security fixes after 2.0.0, from the last 1.x branch).

## Upgrading to 2.0: the integration token file

2.0 mounts `secrets/integration-otlp-tokens` into the Collector as a file. On an existing deployment, run `scripts/init.sh` (or
`scripts/integration-token.sh init`) **before** `docker compose up`. Without it Docker creates a directory at that path, the Collector doesn't
start, and application ingest stops with it. If that happened: `docker compose down`, run `scripts/integration-token.sh init` (it removes the empty
directory and writes the file), then `up` again. `tests/verify.sh` stops with this message when the path is a directory.

## Moving to a tenant Id

A deployment installed before the tenant pattern names its tenant (`local-dev`, say). The pattern makes the tenant its Id from juice-tenants,
a GUID that doesn't depend on the name (owner, 24 November 2026). The API refuses a name as `Platform:TenantKey`. To move, once per
deployment:

1. **Back up:** `scripts/backup.sh` and `scripts/backup-telemetry.sh`.
2. **In `.env`:** set `JUICE_PLATFORM_PREVIOUS_TENANT_ID` to the old name, and `JUICE_PLATFORM_TENANT_ID` to the tenant's Id.
3. **Keycloak:** the platform's clients issue `platform_tenant` from `JUICE_PLATFORM_TENANT_ID`, so update the shared Keycloak's realm the
   same way. A token still naming the old tenant gets 403 until then.
4. **Restart:** `docker compose up -d`, every API replica together. A replica still running with the old name finds no tenant once the
   rename lands.
   - The Collector stamps the Id from now on, and Grafana's row policy follows it.
   - The API renames the tenant at start. It is the same row, so every rule, SLO, alert and audit record stays, and the rename is recorded
     as `tenant.rekey`.
5. **Rewrite the stamped telemetry, right after the restart:** `scripts/rekey-tenant.sh <old name> <Id>` rewrites the telemetry stamped
   with the old name, on every table that carries the stamp.
   - Until it has run, the workers (rules, health, discovery) see no history under the Id: rules may fire on missing data, and services
     may look silent. On a large deployment, turn the workers off until it's done.
   - Traces, logs and metrics reappear when it finishes, so run it right after the restart.
   - A second run finds nothing to do.
6. **Agents:** an agent that holds the old tenant is told the new one by the agents module (the private Agent repository), which also says when
   `JUICE_PLATFORM_PREVIOUS_TENANT_ID` can go: its guide has the check. The core no longer reads the agent tables, so it no longer warns at start
   while agents are left; with the module on, keep the old name set until its guide says every active agent reports the Id.
7. **Backups taken before the move:** these still carry the old name. Restore one, then run `rekey-tenant.sh` again.

## Connecting a Juice service

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=https://<collector>:4317
OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer <token>"
OTEL_EXPORTER_OTLP_CERTIFICATE=<ca.crt>
OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=production,service.namespace=<application>
```

The service registers `AddOtlpExporter()` on tracing, metrics and logging. On logging, `AddJuiceInstrumentation()`
comes first. `deploy/local/scripts/run-sample.sh` shows a complete host. Services, instances, hosts and dependencies
appear without registration within about a minute.

**Sampling.** An app that samples traces (`OTEL_TRACES_SAMPLER=parentbased_traceidratio`, `OTEL_TRACES_SAMPLER_ARG=0.5`) exports no spans
for the requests it drops, but its logs still carry their trace ids. The Console marks those lines "Not sampled" and links their logs rather
than a trace (#312). Sample everything (the default) to keep every log → trace link.

The Console shows log, span and span-event attributes and exception stack traces to the tenant's readers. The Collector deletes credential-like attribute keys (whitebook W-49), keeping flags about them such as `hasAuthorization` or `is_token_expired` (#313), and, since 2.1, masks bearer tokens (`Bearer ***`) and JWTs (`***jwt***`) in any attribute value and log body (W-67, #265). Other secrets in values, such as a password inside a message, are not scrubbed: keep them out of logs. Rows stored before the upgrade are not rewritten; purge them if an app logged tokens.

## Watching other hosts, and a service that isn't .NET

**The host Collector.** The HostMemory, HostCpu and HostDisk rules read what a Collector's `hostmetrics` receiver sends. The platform's own
Collector scrapes its machine; for every other machine run the shipped one, `deploy/host-collector/config.yaml` (the `memory`, `cpu` and
`filesystem` scrapers), which forwards over OTLP to the platform Collector. The platform Collector stamps the tenant, so the host
Collector needs only an endpoint, the CA and a token. Give it **its own token**: a source per machine with its token (`telemetry-sources.md`), put in a file for the host Collector, so one
machine's token can be revoked alone. The host Collector mounts
the host's root filesystem **read-only** (`/:/hostfs:ro`); it needs nothing else from the machine and runs as the image's non-root user.
`deploy/host-collector/README.md` has the `docker run` line, the variables and the filesystems it leaves out. A host appears under the name
the operating system gives it (or `JUICE_HOST_NAME`), the name the agent on that machine reports, so the two link.

**One scraper per host: never run both for the same host.** A host reported by two scrapers shows as two series under one `host.name`, and a MetricThreshold rule with Subject=Host sums them, doubling the value. The platform Collector already scrapes its own machine, so the host Collector is for other machines.

The local stack has one (`host-collector` in `deploy/local/docker-compose.yml`) in the opt-in profile `host`, off by default because the platform Collector covers the local machine: `docker compose --profile host up -d host-collector`, and only with `host_metrics` turned off on the platform Collector.

**A service that isn't .NET.** Any OpenTelemetry SDK that sends to the platform Collector (section *Connecting a Juice service*, without
the Juice parts) is discovered, and its own metrics can be alerted on with a MetricThreshold rule. `deploy/local/tests/sample-service` is a
Python and Flask service on the stock SDK: `docker compose --profile sample up -d --build sample-service` starts it, and it sends spans and
four metrics (a gauge, a counter, an up-down counter and a histogram). The `sample-queue-depth` rule in `deploy/local/rules.json` alerts on
its gauge.

**A service that speaks Prometheus.** A service with a `/metrics` page and no OpenTelemetry can be scraped by the platform Collector (an optional
second configuration file, which stamps the deployment's tenant): [Prometheus data through the Collector](prometheus.md).

## Identity provider

The platform works with any OpenID Connect provider that issues **JWT access tokens**. Nothing in the API or the Console is specific to
Keycloak, which is only the local and test provider (`deploy/local`). The API validates every token's signature, issuer, audience and lifetime
the same way for every provider; the settings below only say which claims to read.

### The token contract

| What | Setting | Rule |
|---|---|---|
| Provider | `Auth:Authority` | the issuer URL. The API reads `<Authority>/.well-known/openid-configuration` and the signing keys from it, and the token's `iss` must equal the document's `issuer` exactly (mind a trailing slash). HTTPS is required; `Auth:RequireHttpsMetadata=false` is only for a local stack |
| Provider's CA | `Auth:CaFile` (empty) | a PEM file of the CA that signed the provider's certificate, trusted for its metadata and keys only; empty: the system's trust store |
| Audience | `Auth:Audience` (`juice-platform`) | the token's `aud` must contain it (a string or an array). Most providers need an API or resource registered with this identifier |
| Roles | `Auth:RoleClaim` (`roles`) | a top-level claim holding `viewer`, `operator` or `admin`, as one string or an array. The value is compared case-insensitively and exactly: `Admin` is `admin`, `administrator` is nothing. There is no mapping table, so a provider whose groups are named otherwise renames or maps them on its side. A nested claim (for example Keycloak's `realm_access.roles`) is not read |
| User name | `Auth:NameClaim` (`preferred_username`) | the name recorded as the actor of every change in the audit trail and shown on incidents. Without it the token's `sub` is used. **It must be unique per user and controlled by the provider**: never a value users can edit themselves (a display name, a profile field) and never an unverified email, or one user could appear in the audit trail as another |
| Programs | `Auth:MachineClaims` (the defaults below) | which tokens belong to a program (a service principal), not a person. A program is never listed or assigned as an incident's assignee and gets no inbox notices, however high its role. A list of rules; a token is a program's when **any** rule matches, and all conditions of a rule must hold: `Claim` (present, or equal to `Value` when set, or equal to the claim `SameAs` names), `Require` (claims that must be present) and `Forbid` (claims that must be absent). For example `Auth:MachineClaims:0:Claim=acct_type`, `Auth:MachineClaims:0:Value=service`. Setting any rule **replaces** the defaults. The defaults, which match no provider's user token (a client claim such as `azp` or Okta's `cid` is on user tokens too, so none is used alone): Keycloak `client_id` equal to `azp`; Entra `idtyp=app`, or `azp`/`appid` with `tid` and `oid` and no `scp`; Okta `cid` equal to `sub`; Auth0 `gty=client-credentials`. A program is still authorized by its roles and recorded in the audit trail under its name or `sub`. **A rule needs a `Claim`; a rule without one, or with an empty `Value`, `SameAs`, `Require` or `Forbid` entry, is refused** (ignored, with a warning at startup; an empty template variable must not switch detection off or match every user). To test only that a claim is present, omit `Value`. **No default for Cognito, Zitadel or Authentik: they need a rule.** For Cognito client credentials (`client_id` equal to `sub`, `token_use=access`, no `azp`): `Auth:MachineClaims:0:Claim=client_id` and `Auth:MachineClaims:0:SameAs=sub`. Setting a rule replaces the defaults, so list the other providers' rules too if you rely on them. **Entra:** a user who gets a token with no `scp` (for example a `.default` token for an API that defines no delegated scopes) can be read as a program; set a rule of your own (for example `Claim=idtyp`, `Value=app` alone) so the `azp`/`appid` default, which relies on `scp`, no longer applies |
| Tenant | `Auth:TenantClaim` (`platform_tenant`) | must equal this deployment's `Platform:TenantKey`; one provider may serve several deployments, and roles alone don't say which |

The Console is a public client (authorization code with PKCE, redirect `<console>/auth/login-completed`, post-logout `<console>/auth/logout-completed`)
that asks for `auth.scope` (default `openid profile email`; some providers need an API scope added, see the recipes) and sends no other authorize parameter, such as an audience. Its `config.json` carries the role claim name, `auth.roleClaim` (`roles`), which it reads only to hide
controls a user can't use. The API decides every request, so a wrong value there hides or shows a button, never grants anything. Set the API's
`Auth:RoleClaim` and the Console's `auth.roleClaim` together. The Console reads no user-name claim, so there is no setting for it.

### Recipes

Written as guidance from each provider's documentation, not tested here (the tested pair is Keycloak and a second, non-Keycloak provider
in the e2e journey `oidc-portability`, whose tokens keep the roles in `groups` and the name in `email`).

- **Keycloak.** The defaults. Add a mapper for the client roles (or realm roles) to the access token with the claim name `roles`, an
  audience mapper for `juice-platform`, and a hard-coded or attribute mapper for `platform_tenant`. `preferred_username` is in the token already; it is the
  unique username, so keep users from editing it (Realm settings, "Edit username" off).
  `Auth:Authority` is `https://<host>/realms/<realm>`.
- **Microsoft Entra ID.** Register the API with an application ID URI and define app roles with the values `admin`, `operator` and `viewer`;
  assign them to users or groups. **Expose an API scope** (Expose an API, for example `access`), and in the Console's `config.json` set
  `auth.scope` to `openid profile email offline_access api://<api app id>/access`: with only `openid profile email` Entra issues a Microsoft Graph access token, whose
  audience is not the API, and every call is 401. `offline_access` is there because the Console renews its token silently (`automaticRefresh`) with a refresh token, and Entra
  issues one only with that scope; without it users are signed out when the access token expires, about an hour. The Console is a separate app registration (a single-page application platform with the redirect
  `<console>/auth/login-completed`) that is granted that scope. Set the API app's `requestedAccessTokenVersion` (manifest, under `api`; `accessTokenAcceptedVersion` in the older manifest) to `2`, so the issuer is
  `https://login.microsoftonline.com/<tenant>/v2.0` (the `Auth:Authority`) and `aud` is the API's client id (the `Auth:Audience`; with version 1 it would be the
  `api://` URI and the issuer `sts.windows.net`, which the API then rejects). App roles arrive in
  `roles` and `preferred_username` is in v2 tokens, so those two defaults fit (the user principal name is assigned by the directory, not edited by the user). The tenant claim needs a claims-mapping policy or an optional claim
  whose value equals `Platform:TenantKey`; set `Auth:TenantClaim` to its name.
- **Okta.** Use a custom authorization server (the org server's access tokens aren't meant for your API): `Auth:Authority` is
  `https://<org>.okta.com/oauth2/<server id>`, and the server's audience is `Auth:Audience`. Add a `groups` claim to the access token (a groups claim
  with a filter) and name the groups `admin`, `operator` and `viewer`: set `Auth:RoleClaim=groups`. Add a custom claim with the tenant key, and
  `Auth:NameClaim=sub` (Okta's `sub` is the user's unique, provider-assigned id) or a custom claim the provider fills from a verified, unique
  attribute; use `email` only if the org enforces email verification and users cannot change it.
- **Auth0.** Create an API whose identifier is `Auth:Audience`; `Auth:Authority` is `https://<tenant>.auth0.com/` (with the trailing slash).
  Auth0 issues a JWT access token only when the authorize request carries `audience=`, and **the Console has no setting that adds it** (`config.json`'s
  `auth` takes `issuer`, `clientId`, `scope`, `requireHttps` and `roleClaim` only; the Console sends no per-request audience). Without it the token is opaque and every call is
  401. The supported way is the tenant's **Default Audience** (Settings, General, API Authorization Settings) set to the API's identifier, which Auth0 then uses
  when a request names none. This applies to every application of the tenant that asks for no audience. A per-request audience would need a Console change.
  Enable RBAC with roles `admin`, `operator` and `viewer`. Auth0 only allows namespaced custom claims, so a post-login Action adds the roles and the
  tenant to the access token as, for example, `https://juice.example/roles` and `https://juice.example/tenant`: set `Auth:RoleClaim` and
  `Auth:TenantClaim` to those. For `Auth:NameClaim`, prefer a provider-controlled claim (the user id, or a namespaced claim an Action fills from a
  unique attribute); add the user's email the same way only with email verification enforced, since an unverified email can be chosen by the user.

### What isn't supported

- **Opaque access tokens.** The API doesn't call an introspection endpoint; the provider must issue a JWT access token with the API's audience.
- **SAML and LDAP directly.** Put an OIDC broker in front (Keycloak, Dex or the provider's own federation), or use the Enterprise identity adapters.
- **Claims built from several claims,** or from a nested object: the provider emits the one claim the setting names.

## Production differences

The local profile cuts these corners on purpose. Each one changes for a production install:

| Local | Production |
|---|---|
| self-signed CA, certificates from `init.sh` | the customer's PKI for the Collector, the API and Console, and Grafana if used |
| Keycloak, the API and Console (and Grafana) over HTTP | TLS in front of each |
| Keycloak dev mode, demo users, password grant client | the customer's IdP; no `juice-platform-cli` client |
| secrets in `.env` | the platform's secret store |
| backups on the host disk | scheduled `scripts/backup.sh` and `scripts/backup-telemetry.sh` copied off the host |
| the platform receiver (4319) published on loopback for `tests/verify.sh` | not published: the API reaches it on the internal network |

The pinned versions, the rules and the provisioning file (`Notifications:Provisioning:Path`) stay the same.

## Juice Agents

Agents, action requests, approvals, remediation and diagnostic bundles are the `agents` module (core 2.0 M5, W-29), in a separate private repository: its server package,
the `juice-agent` binary and launcher, the agent API's listener, its Console
library and its guide (`docs/agents.md`) hold what this section held. The `Agents:*`, `Actions:*` and `Agent:*` settings keep their names, and a
host that adds the module reads them as before.

- **Without the module** the core has no agent listener, API or page. A host with `Agents:Enabled=true` and no `agents` module refuses to start and
  says so: install and add the module, or set `Agents:Enabled` to `false`. An enrolled agent is never half-trusted.
- **Upgrading a host that runs agents.** Add the `agents` module to the host in the same release (its package pins the core version it was built for), or
  take `Agents:Enabled` out of its configuration and accept that enrolled agents get no answer. The local stack (`deploy/local`) no longer sets the
  `Agents__*` keys, mounts the agent keys or builds an agent image, and `scripts/init.sh` no longer writes the agent CA, command key or release key;
  a stack that carries the module brings those with it.
- **The data stays.** The six tables (`agents`, `agent_enrollment_tokens`, `agent_enrollment_failures`, `agent_commands`, `agent_bundles` and
  `action_requests`) keep their rows, which no core code reads. `GET /api/v1/modules` lists `agents` under `unclaimed` while they hold any.
  Pending action requests stay Pending: nothing expires them until the module returns, when its sweeper expires them once.
- **Approval items** in the Console's inbox answer `interaction_unhandled` until the module is back.
- **The wire protocol `/agent/v1/*` and its port** are the module's, unchanged: enrolled agents keep working against a host with the module, with no
  re-enrolment.

## Sizing and scaling

What to give each part of the platform, and what to do when the Overview's platform panel turns amber or red (Phase 11 R18).
The figures are measured on the reference host (24 cores, a Docker VM with 24 vCPU and 31 GiB, everything on one machine) with
the reference mix: 10 services of 10 instances, 50 rules and 2 searches a second. 1× is §9's reference load: 1,000
spans, 10,000 metric points and 1,000 logs a second. Raw data and method: [scale tests](scale-tests.md), the rerun of 17 November
with the Collector's ClickHouse pool at 32 connections, on a ClickHouse already holding 36 GB (2 billion rows) when it began.

### What one machine carries

| Load | ClickHouse CPU, mean (max) | ClickHouse memory, max | Collector CPU, mean | API CPU, mean | PostgreSQL CPU, mean | Disk at full retention |
|---|---|---|---|---|---|---|
| 1× | 1.6 cores (11.2) | 5.3 GiB | 0.17 | 0.14 | 0.07 | about 1 TB |
| 3× | 1.6 (7.2) | 5.7 GiB | 0.41 | 0.13 | 0.06 | about 3 TB |
| 5× | 3.8 (18.4) | 6.7 GiB | 0.77 | 0.16 | 0.07 | about 5 TB |
| 6× | 4.4 (20.4) | 8.9 GiB | 0.98 | 0.17 | 0.08 | about 6 TB |
| 7× | 6.0 (23.6) | 7.8 GiB | 1.56 | 0.24 | 0.14 | about 7 TB |
| 10× | 7.9 (24, all) | 10.6 GiB | 2.55 | 0.27 | 0.15 | about 10 TB |

- **Every §9 target holds through 6×** (17 November, with the pool at 32). From 7× ClickHouse's bursts cross "nothing lost": for 20
  seconds to a minute it takes all of this host's 24 cores, inserts wait, and the Collector's queue fills past its bound (7×: one
  burst, 0.7 % of points; 8×: 1.1 %; 10×: 2.6 %, in six minutes of bursts). Spans, logs, the workers, freshness and the API stay in line.
  Before the pool was raised, 6× crossed with one burst too (16 November, 0.012 % of points) and 10× lost 5.8 % steadily.
- **Plan at no more than 5× the reference on this host** (owner, 17 November): one step under the last that held, because the limit
  is the bursts' headroom, and a 30-minute step meets only a few of them. Measure your own (below). The capacity module's Overview panel (not in a core-only site) shows
  what held (6× here) and today's load as a share of it: a measurement, not this planning figure. Its lines are the steps'
  means, set against one 15-second sample, so an ordinary burst can turn ClickHouse's CPU or inserts amber or red for a sample at any
  load (at 1× samples reached 5.1 cores, past 6×'s mean of 4.1): read a colour that stays, not one sample.
- **ClickHouse's CPU comes in bursts:** its mean grows by about 0.7 cores per 1×, but merges and searches take it to 7–24 cores for
  seconds at a time, all 24 from 7× (`docker stats` read up to 28.2, more than the host has: sampling noise). Size the node for the bursts, not the mean: more cores is what moves the knee.
- **Disk:** about 1 TB per 1× at the reference retention (traces and logs 30 days, metrics 90): 17.5 GB a day, measured after
  ClickHouse's merges; metric sums at 90 days are 71 % of it ([drills](drills.md#the-disk-the-real-retention-needs)). A day's
  partition goes within about 4 hours of passing its TTL, so the disk holds the retention plus about a day. The panel's disk figure
  measures your own a day.

### What scales out, and what doesn't

- **More API replicas** carry more of the Console and the API: searches (each replica runs at most `ClickHouse:Api:MaxConcurrent`
  at once), reads and the notification pipeline's stages and the outbox delivery, which every replica runs, claiming each delivery so none is sent twice.
- **Four workers run in one replica at a time:** discovery, health, rules and notification planning (a module's workers, such as the agents' action request sweeper, are leased the same way).
  The replica that holds a worker's PostgreSQL advisory lock runs it; the others skip their passes. When it stops or loses its
  database connection, another takes over within a pass (30 s for discovery and health; seconds for rules and
  notifications); the log says `This replica now runs {worker}`. A worker doesn't get faster with more replicas: its levers are its
  own settings.
- **Workers on their own replicas:** to keep the workers off the API replicas, turn them off there, and on in one or two worker
  replicas (a second is a standby):

  | Worker | Switch | Also turns off |
  |---|---|---|
  | Discovery | `Discovery:Enabled` | – |
  | Health | `Health:Enabled` | – |
  | Rules | `Rules:Enabled` | – |
  | Notification pipeline stages | `Notifications:Stages:Run` | the pipeline's stages in that replica |

- **ClickHouse is one node, and scales up:** more cores for the bursts, more memory for the merges. A second node (a replica for
  searches, or shards) is new infrastructure: the roadmap's trigger table applies, with an ADR first.
- **The Collector is one instance.** Its metrics export was the platform's limit on this host in 1.3.0: about 95,000 points a
  second (9.5× the reference) with the full mix, where the inserts in flight saturated near 10. The cap was the ClickHouse driver's connection pool
  (10 connections by default), not the consumers: with `connection_params: max_open_conns: "32"` (shipped after 1.3.0) the ingest
  ceiling at 20× stored 99.6 % of its points (about 200,000 a second, against 55 % before). Its queue holds 200,000 items per signal;
  beyond, data is dropped and counted.
- **PostgreSQL** is far from any line: about 0.1 core and 130 commands a second at every step to 10×.

### Each worker's levers

| Worker | Levers | What they trade |
|---|---|---|
| Rules | `Rules:MaxConcurrency`, `Rules:EvaluationTimeout`; the number of rules | more at once, more ClickHouse at once |
| Discovery | `Discovery:Interval`, `Discovery:MetricsInterval` (5 min) | a resource seen only in metrics found later |
| Health | `Health:Interval`, `Health:LivenessOverlap`, `Health:LivenessFullRead` | fresher health against more reads |
| Searches | `ClickHouse:Api:MaxConcurrent`, `MaxExecutionSeconds`, `MaxThreads` (per replica) | more searches at once, less ClickHouse for the workers and inserts |
| Retention (when enabled) | `Retention:Interval`, `Batch`, `MaxBatchesPerPass`, and the ages | a bigger batch clears a backlog sooner and holds row locks longer; the work is a few deletes per pass |

### When the panel turns amber or red

| Figure | What it means | What to do |
|---|---|---|
| A worker's "busy" | its passes take most of its interval | its levers above; a replica of its own; fewer rules |
| A worker stale, stuck, unheld or gone | its replica stopped, or its passes do | the runbook's worker entries; `/api/v1/platform/status` names the replica |
| A backlog behind | delivery or discovery is late | notifications: the receiving end (the admin pages show each delivery), or more replicas; discovery: its levers, ClickHouse's CPU |
| Refused or dropped | the Collector's limit is reached: refused is what the receivers turned back (the memory limiter, or an export queue full), dropped is what an exporter's sends lost for good | less load per Collector; the ClickHouse driver's pool (`max_open_conns`, which caps the inserts in flight) with the export's consumers, and the batch size (measure first); ClickHouse's insert p95 |
| An export queue filling | inserts are slower than the load | ClickHouse's CPU and insert p95; the queue absorbs bursts, and past its bound the receivers refuse what it can't take (the panel's refused; the platform's own telemetry, its dropped) |
| ClickHouse CPU | the node is busy | a larger node; fewer searches at once (`ClickHouse:Api:MaxConcurrent`); the reads by caller say which worker or page costs most |
| Insert p95 | inserts wait on a busy ClickHouse | as ClickHouse CPU; amber at 200 ms, where the rerun's 6× burst was |
| A search's read p95 | searches are slow | narrower time ranges; `ClickHouse:Api` bounds; ClickHouse's CPU |
| Disk: days until full | it fills before retention lets old data go | a larger disk, or shorter retention: `JUICE_*_TTL` in `.env`, then `docker compose up -d` (existing tables take it too; see `deploy/local/README.md`, Retention) |

### Measuring your own

The capacity view is the capacity module's (core 2.0 M5), calibrated on the reference host: on another machine it shows utilisation only, and says so. To calibrate
it on yours, run the scale steps there (`deploy/local/scale/steps.sh`, on a stack that isn't serving, with `HELD_OUT` steps to check
it, and `CALIBRATION_MJS` naming the module's calibration script, by any path, relative or absolute), and give the file it writes to the module as `Capacity:CalibrationFile`: the view then sets each
figure beside what that machine measured where every line held, and where one crossed. The core reads no calibration.
