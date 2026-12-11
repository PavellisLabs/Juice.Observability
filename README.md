# Pavellis Observability Platform

Turns OpenTelemetry from any app into a resource model, health, rules, alerts and investigation workflows.
**OpenTelemetry-native: full investigation with OpenTelemetry (zero-code for most stacks); bring your existing Prometheus metrics alongside.**
Why this and when to pick another tool: [docs/why.md](docs/why.md).

This repository is the **public core** (MIT) of Pavellis Observability 2.0: what one site needs to collect telemetry, see health, be alerted and stay
secure, offline, plus the extension points that private modules plug into. See [what's in the public core](docs/public-core.md) and the
[2.0 release notes](docs/release-notes-2.0.md). Releases up to the last 1.x stay MIT and include the features that 2.0 moved out.

## Quickstart

Needs Docker with Compose 2.24 or later. No other setup: no Keycloak, no certificates, no secrets.

**To try it, without the source:** clone [PavellisLabs/observability-quickstart](https://github.com/PavellisLabs/observability-quickstart) (the same
stack with the published image pinned; nothing to build) and run `docker compose up -d --wait` there. It is generated from each stable release by
`tools/quickstart-bundle.sh`. The rest of this page builds the quickstart from source, as contributors do:

```bash
git clone -b release/2.0 https://github.com/PavellisLabs/Juice.Observability && cd Juice.Observability/quickstart
docker compose up
```

The first start pulls about 5 GB and builds the API image from source: 10-20 minutes depending on bandwidth, about 4 when the images are cached. When the stack is healthy it prints

```
Console http://localhost:18180  login demo / demo  (DEMO ONLY)
```

Open it and sign in. The demo service `sample-orders` is listed in Services about two minutes after the start (discovery runs every 30 s with a 60 s lag).
Stop with Ctrl+C, then `docker compose down -v`, which also removes all data.

**No app at hand?** The OpenTelemetry project's `telemetrygen` sends a made-up service's traces and logs for 10 minutes:

```bash
for signal in traces logs; do
  docker run --rm -d ghcr.io/open-telemetry/opentelemetry-collector-contrib/telemetrygen:v0.141.0 $signal \
    --otlp-http --otlp-insecure --otlp-endpoint host.docker.internal:18318 \
    --otlp-header 'Authorization="Bearer demo-only-otlp-token"' --otlp-attributes 'deployment.environment.name="local"' \
    --service try-pavellis --rate 1 --duration 10m
done
```

That's for Docker Desktop. On Linux, add `--network host` and use `localhost:18318`. `try-pavellis` is listed in Services under `local` about two minutes later.

This stack is for trying the product only: its credentials are fixed and public, OTLP is plaintext and Keycloak runs in dev mode. Every port is bound to
127.0.0.1. Never deploy it; for a real site see the [deployment guide](docs/deployment.md).

## Send your own app's telemetry

1. Start the quickstart as above.
2. In the shell that starts your app, set (replace the two `<…>` values and `service.version`):

   ```bash
   export OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:18318
   export OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
   export OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer%20demo-only-otlp-token"
   export OTEL_SERVICE_NAME=<your-service>
   export OTEL_RESOURCE_ATTRIBUTES=service.namespace=<your-app>,deployment.environment.name=local,service.version=1.0.0
   ```

   The protocol line is required: only the HTTP receiver (4318) is published, and the Python SDK defaults to `grpc`. Write `deployment.environment.name`
   exactly so: the older `deployment.environment` is not read.
3. Start your app with its agent. No code change. Send it one request: your service is listed in Services about two minutes after its first span, under the environment `local`. (A service that sends only metrics is found on the slower metric discovery cycle, 5 minutes by default.)

   **.NET** (Linux and macOS; the PowerShell module on the same page for Windows is not tested here). Download `otel-dotnet-auto-install.sh` from the
   [release](https://github.com/open-telemetry/opentelemetry-dotnet-instrumentation/releases) and follow the
   [official instructions](https://opentelemetry.io/docs/zero-code/dotnet/), which verify the download with `gh` (signed in: `gh auth login`); the installer needs `curl` and `unzip`, and macOS also `coreutils`. Keep the verification on.

   ```bash
   VERSION=v1.20.0 sh ./otel-dotnet-auto-install.sh
   . $HOME/.otel-dotnet-auto/instrument.sh
   dotnet MyApp.dll
   ```

   **Java** (any Java 8+ application):

   ```bash
   curl -sSfLO https://github.com/open-telemetry/opentelemetry-java-instrumentation/releases/download/v2.34.0/opentelemetry-javaagent.jar
   java -javaagent:opentelemetry-javaagent.jar -jar myapp.jar
   ```

   **Node**:

   ```bash
   npm i @opentelemetry/api @opentelemetry/auto-instrumentations-node
   export NODE_OPTIONS="--require @opentelemetry/auto-instrumentations-node/register"
   node app.js
   ```

   **Python**:

   ```bash
   pip install opentelemetry-distro opentelemetry-exporter-otlp && opentelemetry-bootstrap -a install
   opentelemetry-instrument python app.py
   ```

   Versions these were run with (5 December 2026): .NET auto-instrumentation 1.20.0 (the exporter variables are stable, the profiler and `OTEL_DOTNET_AUTO_*`
   variables experimental), Java agent 2.34.0, `@opentelemetry/auto-instrumentations-node` 0.84.1, `opentelemetry-distro` 0.67b0 (beta).
   Inside a container on Docker Desktop, use `http://host.docker.internal:18318` as the endpoint; on Linux run the container with `--network host` and keep `http://localhost:18318` (the port is published on 127.0.0.1 only).

**Already using the .NET SDK or Juice?** Add `OpenTelemetry.Extensions.Hosting` with the OTLP exporter (the env block above configures it), and
`Juice.OpenTelemetry`'s `AddJuiceInstrumentation()` and `AddJuiceOpenTelemetry()` for mediator and outbox spans and metrics. See Juice core's
[`samples/Juice.Samples.Observability`](https://github.com/PavellisLabs/Juice/tree/master/samples/Juice.Samples.Observability), which you run unchanged with the env block.
It appears as `juice-observability-sample`, because its code sets the service name.

What your telemetry needs ([the full list](docs/telemetry-requirements.md)):

| Attribute | Level | Without it |
|---|---|---|
| `service.name` | required | the telemetry belongs to no service |
| `deployment.environment.name` | recommended | the environment is `unspecified` |
| `service.namespace` | recommended | the service is grouped in the application `default` |

## Features

- **Telemetry ingest**: OTLP through the Collector, the only ingestion point, with tenant stamping and redaction.
- **Discovery and the resource model**: applications, services, instances, environments, hosts, containers, pods, messaging destinations and databases, found from telemetry.
- **Health**: instances, services, applications and hosts, with reasons and freshness.
- **Topology**: observed and inferred dependencies, with their evidence.
- **Rules and alerts**: ErrorRate, LatencyP95, ThroughputAbsent, HostMemory, HostCpu, HostDisk, MetricThreshold and the Juice signal pack's rules, with a rule editor; alert lifecycle and acknowledgement.
- **Silences**: silences and maintenance windows.
- **Incidents**: basic incidents that group alerts.
- **Change events and the timeline**: changes from telemetry or a pipeline, and the related changes on an alert.
- **Notifications**: signed webhook and email through the embedded Juice.Notifications pipeline, with its admin pages and the Console's inbox.
- **Telemetry search**: traces, logs and metrics.
- **Console**: the product UI, built from the installed modules.
- **Platform self-observation**: self-metrics, worker heartbeats and `/health/platform`.
- **Security basics**: any OpenID Connect provider, roles, tenant isolation and audit records.
- **Operations**: backup and restore, the compose deployment, the upgrade drill and the scale harness.
- **Integration instances**: instances, external references and mappings, ingest and an outbound client for integration plugins.
- **Grafana integration**: optional links to a Grafana overview.

SLOs, correlation suggestions, the capacity view and load runs, escalation with Slack and Teams, and agents with approvals are not in this repository: they
are modules of the private Observability Pro and Observability Agent editions, compiled into a distribution's image. `GET /api/v1/modules` lists what a
site runs.

| Path | Contents |
|---|---|
| [`docs/`](docs) | [Architecture diagram](docs/architecture.md), [what's in the public core](docs/public-core.md), [2.0 release notes](docs/release-notes-2.0.md), [2.0 acceptance](docs/core-2.0-acceptance.md), [requirements and architecture](docs/observability-platform-requirements.md), [phased roadmap](docs/observability-platform-roadmap.md), [Phase 0 decisions](docs/phase-0-decisions.md), [deployment guide](docs/deployment.md), [runbook](docs/runbook.md), [MVP acceptance](docs/mvp-acceptance.md), [Juice 10.8 telemetry baseline](docs/juice-opentelemetry-10.8-current-state.md), [telemetry requirements for any OpenTelemetry service](docs/telemetry-requirements.md), [signal packs](docs/signal-packs.md), [extending with modules](docs/extensibility.md) |
| [`console/`](console) | **The Console**, the product UI (Angular 22, `juice-layout`): services, operations, traces, logs, metrics, topology, resources, alerts, rules. The pages are the `@juice-js/observability` library (`console/projects`); served by the API image; reads only the Juice API |
| [`deploy/local/`](deploy/local/README.md) | Local single-tenant stack: OpenTelemetry Collector, ClickHouse, PostgreSQL, Keycloak, optional Grafana, with integration and load tests |
| `src/Juice.Observability.Data` | PostgreSQL domain model (EF Core) and migrations |
| `src/Juice.Observability.Discovery` | Discovery: reads Collector-stamped telemetry from ClickHouse and reconciles services, instances, environments, resources and dependencies |
| `src/Juice.Observability.Health` | Health evaluation: instances, services and applications per environment, and hosts, from ClickHouse evidence |
| `src/Juice.Observability.Rules` | Typed scheduled rules over ClickHouse templates and the alert lifecycle |
| `src/Juice.Observability.Notifications` | The platform as a producer of the embedded Juice.Notifications pipeline: alert transitions and acknowledgements become its requests in the same transaction; silences hold them; the default templates reproduce the 1.x webhook and email bodies (Slack and Teams, and which alerts escalate, are the escalation module's) |
| `src/Juice.Observability` | The platform watching itself (Phase 11): the store sampler, the workers' heartbeats and status, the Overview's platform panel, and the export of its own metrics |
| `src/Juice.Observability.Api` | `/api/v1` (OIDC, tenant-scoped) and the background workers, as a library (`AddJuiceObservability`, `MapJuiceObservability`) |
| `src/Juice.Observability.Host` | The reference host (the image): the API library and the Console on one origin |
| `test/Juice.Observability.Tests` | Unit tests, and integration tests against the running local stack |

## Build and test

Needs the .NET 10 SDK. Integration tests need the local stack running with `--profile test` and are skipped otherwise, and skipped too unless the run names its stack:
`JUICE_STACK_*` (an isolated stack, `deploy/local/e2e/run-all.sh`) or `JUICE_STACK_ALLOW_SHARED=1` (the shared demo stack: they write synthetic data to it).
They read `.env` and `secrets/` from the checkout's own `deploy/local`, else from the folder in `JUICE_LOCAL_DEPLOY`, else
from the main worktree's `deploy/local`, so a new git worktree needs no copies.

```bash
deploy/local/scripts/init.sh && (cd deploy/local && docker compose --profile test up -d --wait)
dotnet test
deploy/local/scripts/run-api.sh          # API on http://localhost:5180, migrates and provisions the tenant
(cd console && npm ci && npm start)      # Console on http://localhost:4200, proxying /api to :5180
```

`docker compose --profile platform up -d --build` serves the Console and the API together on http://localhost:5180.
`console/e2e/journey.mjs` signs in through Keycloak and walks the investigation journey (Console requirements §21) in a
headless browser.

Build output goes to `build/`. Add a migration with
`dotnet tool restore && dotnet ef migrations add <Name> --project src/Juice.Observability.Data --output-dir Migrations`;
`MigrationTests` fails when the model changes without one.

## Before you push

GitHub CI is confirmation only: everything it runs must pass on your machine first. From any checkout or worktree, run

```bash
bash tools/ci-local.sh --clone
```

It clones the repository at `HEAD` (no `deploy/local/.env`, so the stack tests skip as on the CI runner), runs every job of
`.github/workflows/build.yml` that publishes nothing (private-name check, workflow lint, the no-secret public build, the gate tools,
the docs links, build and test, the Console) and must end with `All PASS`. `--only <job>` runs one job. It needs docker running, and
no token (the core restores from nuget.org only). Commit first: the clone
holds commits only. Keep `tools/ci-local.sh` in step with the workflow.

## Packages and CI

Besides the image, the platform ships as libraries for a host app of the customer's own:

| Package | Feed | Contents |
|---|---|---|
| `Juice.Observability.Api` (NuGet) | nuget.org; alpha/beta on GitHub Packages | `AddJuiceObservabilityFiles()`, `AddJuiceObservability()`, `MapJuiceObservability()`: the API, the workers, auth and health checks. Depends on `.Extensibility` (the module contracts), `.Data`, `.Discovery`, `.Health`, `.Rules`, `.Notifications`, `Juice.Observability` (the core), also published |
| `@juice-js/observability` (npm) | npmjs | `provideJuiceObservability()`, `OBSERVABILITY_ROUTES`, `observabilityMenus()` and the page styles ([usage](console/projects/juice-js/observability/README.md)) |

`src/Juice.Observability.Host` and `console/src` are the reference host and app: they use the packages the way a
customer would.

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJuiceObservabilityFiles();
builder.Services.AddJuiceObservability(builder.Configuration);
var app = builder.Build();
app.UseCorrelationId();
app.UseAuthentication();
app.UseAuthorization();
app.MapJuiceObservability();
app.Run();
```

Publishing (`.github/workflows`): the backend and the console library are versioned and released independently.

| Package | Its next version lives in | Release tag |
|---|---|---|
| `Juice.Observability.*` | `<VersionPrefix>` in `Directory.Build.props` | `api-<version>` |
| `@juice-js/observability` | `"version"` in `console/projects/juice-js/observability/package.json` | `console-<version>` |

| You do | You get |
|---|---|
| push to `main`, `dev/**` | build and test only (`build.yml`) |
| push to `release/**` that changes `src/**` (or the props / `nuget.config`) | build and test, then, if they pass, NuGet alphas at `<VersionPrefix>-alpha.<run>` on GitHub Packages (`build.yml`) |
| push to `release/**` that changes `console/projects/juice-js/observability/**` | build and test, then, if they pass, an npm alpha at `<version>-alpha.<run>` under `@alpha` (`build.yml`); run Build by hand on the branch to publish both |
| create a GitHub release on `main` tagged `api-1.2.0` | the backend at 1.2.0 on nuget.org (`release.yml`) |
| create a GitHub release on `main` tagged `console-1.4.0` | the console library at 1.4.0 on npm under `latest` |
| the same, on `release/1.x` | a patch of an older line; npm under `release-1.x`, never replacing `latest` |
| the same, with a pre-release version (`api-1.2.0-beta.1`, `console-1.4.0-rc.1`) | a beta or rc: nuget.org as a pre-release, npm under the label (`beta`, `rc`) |

Each next version is the one to release: raise it after a release so alphas sort above it. Tags have no `v`.

The console library calls the API over HTTP, so record which versions work together:

| `@juice-js/observability` | needs `Juice.Observability.Api` |
|---|---|
| 1.0.x | 1.0.x |

## API

All routes need a bearer token from the deployment's OIDC provider, with audience `juice-platform` and a platform role
(`viewer`, `operator` or `admin`) in the `roles` claim. Errors are RFC 9457 problem details with `correlationId` and
`traceId`; send `X-Correlation-Id` to set your own. Lists take `limit` (1–200, default 50) and `cursor` (the previous
page's `nextCursor`).

| Route | Returns |
|---|---|
| `GET /api/v1/tenants` | the caller's tenant (from its `platform_tenant` claim) |
| `GET /api/v1/signal-packs` | the [signal packs](docs/signal-packs.md) the deployment reads, whether each is on, and the names it reads |
| `GET /api/v1/modules` | the core's version and the modules this site runs, with the moved features that hold rows and have no module (`unclaimed`); any platform role |
| `GET /api/v1/tenants/{tenantId}/applications` | applications with their service counts |
| `GET /api/v1/tenants/{tenantId}/resources?type=&retired=` | services first, then hosts, containers, pods, messaging destinations and databases; retired services only with `retired=true`, with their `retiredAt` |
| `GET /api/v1/tenants/{tenantId}/resources/{id}` | a service with its instances (and `retiredAt` once retired), or a resource (a host lists the instances on it) |
| `DELETE /api/v1/tenants/{tenantId}/resources/{id}` | forget a retired service (admin, audited): it goes with its instances, dependencies and health, and its application if that has no other service. 409 for a service in use, one with open alerts, or an infrastructure resource |
| `GET /api/v1/tenants/{tenantId}/topology?environment=` | services and resources with the dependencies between them, each with its evidence and confidence; with an environment, each node's health |
| `GET /api/v1/tenants/{tenantId}/health?subjectType=&environment=&state=` | current health with reasons, policy version, evidence window and `stale` |
| `GET /api/v1/tenants/{tenantId}/rules` | the rules, each with who owns it (`managedBy`) and its `etag` |
| `POST …/rules`, `PUT …/rules/{key}` | create or change a rule (admin); a typed template, never a query. `If-Match` with the `etag` refuses a change over someone else's. Disabling or rescoping resolves its open alerts |
| `GET`, `POST …/silences`, `DELETE …/silences/{id}` | silences and maintenance windows (operator or admin to change); `?all=true` includes those over |
| `GET …/alerts/{alertId}/notifications` | an alert's deliveries with their attempts, escalations, active silences and incidents |
| `GET`, `POST …/incidents`, `GET …/incidents/{id}` | incidents with their alerts and record (operator or admin to change) |
| `POST …/incidents/{id}/transitions`, `…/notes`, `…/alerts`, `DELETE …/incidents/{id}/alerts/{alertId}` | moving an incident, noting, and its alerts; each audited |
| `GET /api/v1/tenants/{tenantId}/alerts?state=&rule=` | alerts, newest first |
| `GET /api/v1/tenants/{tenantId}/alerts/{alertId}` | an alert with its evidence, state history, the subject's health and any integration links |
| `GET /api/v1/tenants/{tenantId}/environments` | the environments seen in telemetry |
| `GET /api/v1/tenants/{tenantId}/telemetry/traces?serviceId=&environment=&operation=&status=&minDurationMs=&maxDurationMs=&instanceId=&resourceId=&dependencyId=&traceId=&spanId=&attribute=key=value&entry=&from=&to=&cursor=` | traces with a span matching every filter, by latest matching span (window ≤ 24 h); `entry=true` keeps only entry spans, so `operation` (≤ 1,024 characters) names where the trace entered the service; pass `nextCursor` as `cursor`, with the same window, for the next page |
| `GET /api/v1/tenants/{tenantId}/telemetry/traces/{traceId}` | `traceId` is the 32-hex id or a W3C `traceparent`; every span (≤ 1,000) with service id, instance, host, scope, attributes, events, links, and the service or resource a call reaches |
| `GET /api/v1/tenants/{tenantId}/telemetry/logs?serviceId=&instanceId=&resourceId=&traceId=&spanId=&minSeverity=&q=&from=&to=&cursor=` | log records, newest first; `nextCursor` pages back like traces |
| `GET /api/v1/tenants/{tenantId}/telemetry/operations?serviceId=` | a service's entry operations with throughput, error rate, p50/p95/p99, each in a `group`: `request` (server spans), `message` (consumer spans and Juice outbox `deliver`, counted per processing attempt) or `background` (other roots, such as polls); requests and messages come first. A RabbitMQ.Client `deliver` span folds into the Juice `process` span with its message id |
| `GET /api/v1/tenants/{tenantId}/telemetry/dependencies?environment=&from=&to=` | calls and error rate of the newest 200 edges in the window, for colouring the graph |
| `GET /api/v1/tenants/{tenantId}/telemetry/dependencies/{dependencyId}` | an edge's evidence: calls, error rate, p95, last seen, representative traces |
| `GET /api/v1/tenants/{tenantId}/telemetry/metrics`, `…/metrics/series?name=&stepSeconds=`, `…/service-stats?serviceId=` | metric names, one metric as a series (counter → rate), a service's requests, message processings (attempts), errors and p95, without background roots unless `operation` names one; empty buckets have no point |
| `POST /api/v1/tenants/{tenantId}/changes`, `GET …/changes?serviceId=&resourceId=&environment=&kind=` | report a change (operator or admin) and list them, newest first |
| `GET /api/v1/tenants/{tenantId}/timeline?serviceId=&environment=&from=&to=` | changes, health transitions and alert transitions in one order |
| `GET /api/v1/tenants/{tenantId}/alerts/{alertId}/related` | what happened around an alert, ranked with the reason for every point, labelled as correlation |
| `GET /api/v1/tenants/{tenantId}/search?q=` | a trace id or W3C `traceparent`, a span id (last 24 h) or services by name |
| `POST /api/v1/tenants/{tenantId}/alerts/{alertId}/acknowledgement` | acknowledge an open alert: `operator` or `admin`; send `Idempotency-Key` to retry safely |

A resource's detail also carries its health per environment and each instance's state. With
`Integrations:Grafana:BaseUrl` set, a service and an alert also carry a link to the optional Grafana overview; without
it, `links` is empty. Telemetry queries are platform-owned templates, tenant-filtered and bounded; services, instances,
resources and dependencies are named by platform id, never by telemetry names from the caller.

`{tenantId}` must be the caller's tenant; any other id, existing or not, gets the same 403. `/health/live` and
`/health/ready` are anonymous.

A local token, for example for `victor` (viewer):

```bash
source deploy/local/.env
curl -s -d grant_type=password -d client_id=juice-platform-cli -d username=victor \
  -d "password=$KEYCLOAK_DEMO_PASSWORD" http://localhost:8080/realms/juice/protocol/openid-connect/token
```

`juice-platform-cli` exists only in the local realm, for development and tests.

## Discovery

Every 30 s the worker reads telemetry from its checkpoint to one minute ago, in windows of at most 15 minutes, as
`platform_reader`. Every query filters on the Collector-stamped tenant. It reconciles each window and moves the
checkpoint in one transaction.

Each window also re-reads the 10 minutes before the checkpoint (`Discovery:Overlap`). Telemetry is stored by its own
time, so a row can land after its window was read: a long span is written when it ends but timed by its start, and the
Collector holds data back while ClickHouse is slow. Upserts make the re-read harmless. A dependency's span count adds
only spans after the checkpoint, unless the dependency is first seen in the overlap. Telemetry later than one minute
plus the overlap is still missed.

- **Services** are keyed by namespace and name, across environments. Each namespace is one application.
- **Instances** are keyed by `service.instance.id`, or by host and process id (marked derived). An instance goes
  inactive after 15 minutes without telemetry and is deleted 30 days later.
- **Retired services.** A service without telemetry for `Discovery:ServiceRetireAfter` (14 days; `0` never), counted up to
  what discovery has read, is retired: health stops evaluating it and drops its current state (transitions stay), and the
  inventory, application counts and topology leave it out unless asked (`retired=true`, the Console's *Show retired*). Its
  detail, alerts, incidents and timeline stay. Telemetry newer than any it had brings it back. An admin can then forget it
  (`DELETE …/resources/{id}`, the service page's *Forget service*); telemetry seen after that makes it a new service.
- **Resources:**

  | Resource | Key |
  |---|---|
  | Host | `host.id`, else `host.name` |
  | Container | `container.id` |
  | Pod | `k8s.pod.uid` |
  | Messaging destination | system + destination |
  | Database | system + server + namespace |

- **Dependencies:**
  - A client or producer span whose child server or consumer span is in another service gives a dependency between
    the two services, confidence `observed`.
  - A span naming a destination or a database gives a dependency on that resource, confidence `inferred`, since the
    resource itself never reports.
- **Renamed services** map through `Discovery:Aliases`.
- **Limits.** A window that fills `Discovery:RowLimit` rows is split, down to 10 s. Values are cut to 256 characters
  and attributes to 64. Both are counted in `juice.observability.discovery.truncated`.

## Health

Every 30 s the health worker reads a 5-minute evidence window ending 10 s ago. It evaluates:

- each active instance;
- each service in every environment it was seen in;
- each application per environment;
- each host.

It writes one current snapshot per subject, and a transition only when the state changes.

| State | Meaning |
|---|---|
| `Unknown` | Never seen, or not enough evidence. Never shown as healthy. |
| `Offline` | Seen before and silent for more than 5 minutes. |
| `Healthy`, `Degraded`, `Unhealthy`, `Critical` | Judged on fresh evidence. |

- **Instances.** The error rate of server and consumer spans: 1 % is `Degraded` and 5 % is `Unhealthy`, counted only
  once there are at least 3 requests. With less traffic, recent telemetry alone is a heartbeat.
- **Services:**
  - a failed critical dependency (`Health:CriticalDependencies`) makes the service `Critical`;
  - if half or more of its fresh instances are unhealthy, it is `Unhealthy`;
  - any partial failure, or an elevated service error rate, makes it `Degraded`.

  Instances that went silent after a restart don't count.
- **Applications.** Children are weighted, optionally critical (`Health:ServiceWeights`), with a minimum coverage of
  50 %. Missing optional services never make an application unhealthy.
- **Reasons** are stable codes, such as `partial_instance_failure` or `critical_dependency_failed:shop/billing`.
- **Policy version.** Each snapshot and transition carries the policy version, a hash of the rule settings.
- **Replays.** A transition is unique per subject, evidence window and policy version, so re-evaluating the same
  evidence never adds one.
- **ClickHouse unavailable.** The pass fails and the states are kept. The API marks a state `stale` once it is older
  than three intervals.
- **Freshness.** A new failure is visible after about the evidence lag (10 s) plus ingestion; tested at 10–11 s with a
  1 s evaluation loop. With the 30 s interval the bound is about 42 s, against the 60 s target.
  `juice.observability.health.evidence_age` records it in operation.

## Rules and alerts

Rules come from deployment configuration, or from admins through the API and the Console. `Rules:File` names a JSON file
(`deploy/local/rules.json`) that is validated and loaded at startup:

- an invalid rule stops the host;
- each create, update or disable writes an audit record (actor `deployment-config`);
- a rule belongs to the side that created it ([runbook](docs/runbook.md#change-rules-endpoints-or-the-allowlist)).

| Template | Value (fires above, except ThroughputAbsent) |
|---|---|
| `ErrorRate` | failed / all server and consumer spans |
| `LatencyP95` | p95 duration of server and consumer spans, ms |
| `ThroughputAbsent` | requests in the window, for services with traffic in the hour before (fires at or below) |
| `DeliveryFailureRate` | increase of `juice.delivery.failures` / `juice.delivery.attempts`; from a service on Juice before 10.14.0, of `delivery_failure_total` / `delivery_attempt_total` |
| `HostMemory` | used / total memory from host metrics |
| `HostCpu` | CPU use of a host, from the host Collector's `cpu` scraper |
| `HostDisk` | the fullest read-write mount of a host, from the host Collector's `filesystem` scraper |
| `MetricThreshold` | any gauge, sum or histogram a service sends, against a fixed threshold |
| `MediatorErrors` | errors in the window: increase of `juice.mediator.errors` |
| `ConsumerFailures` | failed messages in the window: increase of `juice.messaging.consumed` with `juice.dispatch.result = failure` |

DeliveryFailureRate, MediatorErrors and ConsumerFailures read the Juice [signal pack](docs/signal-packs.md):

- They observe only the services discovery has seen send Juice signals.
- An enabled rule scoped to a known service that never has is refused by the API. From the rules file it is listed as
  `quiet`.
- With `Signals:Juice:Enabled=false`, an enabled rule can't use them.

Each rule is scoped by `Service` and `Environment` (or `Host`). It also has a schedule (default 1 min), a window,
a threshold and a recovery threshold (hysteresis), minimum samples, `ForDuration`, `RecoveryDuration` and
`Cooldown`.

- **Lifecycle.** A breach opens a **Pending** alert. It becomes **Firing** once the breach has held for
  `ForDuration`, and **Resolved** after `RecoveryDuration` at or below the recovery threshold.
  - A Pending alert that stops breaching resolves without ever firing, so a transient breach never fires.
  - Values between the two thresholds keep a Firing alert firing.
  - After an alert that fired resolves, a new one can't fire until `Cooldown` has passed.
- **Deduplication.** There is one open alert per rule and subject, enforced by a unique index.
- **No data.** Too few samples, or no rows, means *no data*. It is recorded on the alert and holds the alert's
  state; it is never read as zero.
- **Scheduler.** It runs 4 evaluations at once, each cut off after 20 s. A rule still running when due again is
  skipped, never stacked.
  - Metrics: `juice.observability.rules.evaluations`, `.duration`, `.lag`, `.skipped` and
    `juice.observability.alerts.transitions`.
- **Breach-to-alert.** Firing comes at most lag (10 s) plus one schedule after `ForDuration`: 70 s for a 1-minute
  rule, against the 2-minute target. Measured in tests at 22 s with a 5 s schedule and a 10 s `ForDuration`.

## Notifications and incidents

Rules can be changed through the API and the Console, by admins, with an audit record; the deployment's files still work: a rule belongs to whichever side created it, and the [runbook](docs/runbook.md#change-rules-endpoints-or-the-allowlist) has the details. Endpoints, routes and the allowlist belong to the embedded notification pipeline (Juice.Notifications): a provisioning file (`Notifications:Provisioning:Path`) and its admin pages, under `/notifications`. Since 2.0 it is the only way the platform notifies, and the 1.x `Webhooks:*` configuration is refused at start ([deployment](docs/deployment.md#configuration)).

A route chooses what it takes by type, rule, environment and severity. A **silence** or maintenance window holds notifications, not alerts, and what it held goes out when it ends if it still matters. An **escalation policy** tells more people as an alert stays open, and stops when the alert resolves or, if the policy says so, when it's acknowledged; escalation is the escalation module's (core 2.0): a core-only site has no policy page, selects no alert for escalation and sends Slack and Teams nowhere (see the [deployment guide](docs/deployment.md#escalation)). An **incident** groups alerts into a piece of work with its own record, and doesn't change them.

**Status:** see [Phase 6 acceptance](docs/phase-6-acceptance.md), including what hasn't been tried against real Slack, Teams and TLS mail servers.

## Changes and correlation

A change event comes from one of three places:

- **Telemetry:** a new `service.version` from a new instance is recorded with no actor, since telemetry shows that it changed, not who changed it. A service's first version isn't a change, and old instances still reporting during a rollout don't read as going back.
- **A pipeline:** `POST /changes` (operator or admin). The actor comes from the token. Reporting the same `source` and `externalKey` again returns the first event.
- **The platform:** its own rules when configuration loads them.

```bash
curl -X POST "$PLATFORM_URL/api/v1/tenants/$TENANT_ID/changes" -H "Authorization: Bearer $PLATFORM_TOKEN" -H 'Content-Type: application/json' -d '{
  "kind": "deployment", "summary": "Deployed orders 1.4.2", "service": "shop/orders", "environment": "production", "toVersion": "1.4.2",
  "source": "github-actions", "externalKey": "run-4211", "attributes": { "commit": "abc123", "url": "https://ci.example.com/runs/4211" }
}'
```

**Secrets:** only summaries are stored. Attributes are allowlisted (`commit`, `branch`, `tag`, `pipeline`, `build`, `image`, `ticket`, `url`, `reason`); anything else is dropped, name included. Text is masked for passwords, tokens, API keys, URL credentials and connection strings before it's stored. That catches common shapes, not every secret, so send a summary, not a command or a log.

**Correlation:** an alert's page lists what happened from 2 hours before its breach to 5 minutes after, on its subject, on what the subject directly depends on, and to its rule. Each item's score is the sum of points shown with their reasons:

| Reason | Points |
|---|---|
| Before the breach | up to 40, falling to 0 at 2 hours |
| After the breach began (so it didn't start it) | 5 |
| On the alert's own subject / its rule / a direct dependency | 30 / 20 / 15 |
| Deployment or version / configuration or a dependency's health / other | 15 / 10 / 5 |
| Same environment | 10 |

This is a reading order, not a diagnosis. Being close in time is correlation, and the API and the Console say so wherever these are shown.

## Webhooks

When an alert fires, or resolves after firing, the platform writes one request to the embedded notification pipeline in the same
transaction as the alert change. A notification can therefore never roll an alert back, and replaying an evaluation never notifies
twice. The pipeline routes it to the endpoints its routes name.

- **Signing.** HMAC-SHA256, Standard Webhooks form: `webhook-id`, `webhook-timestamp`,
  `webhook-signature: v1,<base64>` over `{id}.{timestamp}.{body}`. The body is the one 1.x sent, byte for byte.
- **Destinations.** HTTPS only (plain http to an allowlisted receiver when told to), no redirects. DNS is checked on every connection:
  one internal answer blocks the destination. Private addresses need an allowlist entry. Loopback, link-local and cloud metadata are
  never reachable.
- **Retries.** Transient failures retry with exponential backoff and jitter. Every attempt is recorded, and read on the admin pages.

Configuration, secrets and receiver guidance are in [docs/deployment.md](docs/deployment.md).

## Modules

What 2.0 moved out of this repository is built in the private editions, as modules a distribution compiles in. A site's modules are listed by
`GET /api/v1/modules`, and a moved feature whose tables hold rows but has no module is listed under `unclaimed`: the core keeps the rows and never
reads, changes or drops them.

| Feature | Edition |
|---|---|
| SLOs and burn alerts, correlation suggestions, the capacity view and load runs, escalation with Slack and Teams | Observability Pro |
| Agents, action requests, approvals, remediation and diagnostic bundles | Observability Agent |

A host with `Agents:Enabled=true` and no agents module refuses to start ([deployment](docs/deployment.md#upgrading-from-1x-to-20)). The
[2.0 release notes](docs/release-notes-2.0.md) say what moved where and how to upgrade, with and without the modules.

## License

[MIT](LICENSE)
