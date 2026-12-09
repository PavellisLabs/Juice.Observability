# What's in the public core

Pavellis Observability 2.0 is split in two. This repository, the **public core** (MIT), holds what one site needs to collect telemetry, see health, be
alerted and stay secure, offline, plus the points where a private module plugs in. Everything that adds analysis, automation, scale or convenience is a
**module**, built in a private repository and compiled into a distribution's image (ADR-018). The core
loads no code at run time: the host lists its modules in code, so no assembly is scanned or fetched from a path or a download.

A core-only site loses nothing it needs to collect telemetry, see health, be notified and stay secure. What it doesn't have is listed under
[what is private](#what-is-private), and [the release notes](release-notes-2.0.md) say what a core-only site sees where a moved feature used to be.

## What the core does

| Feature | What the core has |
|---|---|
| **Telemetry ingest** | The OpenTelemetry Collector as the only ingestion point (OTLP over TLS, bearer tokens, tenant stamped and redacted by the Collector), ClickHouse and PostgreSQL schemas. See the [telemetry requirements](telemetry-requirements.md) |
| **Prometheus targets** | Services that only expose `/metrics` can be scraped by the same Collector, stamped with the deployment's tenant, and are discovered and alerted on like any other ([Prometheus](prometheus.md)) |
| **Discovery and the resource model** | Applications, services, instances, environments, hosts, containers, pods, messaging destinations and databases, found from telemetry; retired services; renamed services through aliases |
| **Health** | Instance, service, application and host health with reasons, policy version and freshness; the `/health/live`, `/health/ready` and `/health/platform` probes |
| **Topology** | Observed and inferred dependencies between services and resources, with their evidence |
| **Rules and alerts** | The templates ErrorRate, LatencyP95, ThroughputAbsent, HostMemory, HostCpu, HostDisk and MetricThreshold with a fixed threshold or, from core 2.1 (all but HostMemory), a statistical baseline (median and MAD, optional weekly seasonality) with learning, floor and minimum spread, and the band it draws ([baselines](baselines.md)); the Juice [signal pack](signal-packs.md) templates (DeliveryFailureRate, MediatorErrors, ConsumerFailures); the rule list and editor; the alert lifecycle (Pending, Firing, Resolved), acknowledgement, deduplication and cooldown |
| **Silences** | Silences and maintenance windows, which hold notifications and not alerts |
| **Incidents** | Basic incidents: group alerts, assign, note, move through their states, resolve ([incidents](incidents.md)) |
| **Change events and the timeline** | Changes from telemetry, from a pipeline (`POST …/changes`) or from the platform; the timeline of changes, health and alert transitions; the related changes ranked on an alert's page, labelled as correlation, not diagnosis |
| **Notifications** | The embedded Juice.Notifications pipeline: signed webhook and email delivery, routes, the allowlist, the delivery history and admin pages, the dead-man alarm, and the Console's opt-in inbox bell |
| **Telemetry search** | Traces, logs and metrics in the Console, with platform-owned, tenant-filtered, bounded queries |
| **Console** | Overview, services, resources, topology, alerts, incidents, rules, silences, timeline, trace, log and metric search, and the notification admin pages, built from the installed modules (`GET /api/v1/modules`) |
| **Platform self-observation** | Self-metrics, worker heartbeats, `/health/platform`, the Overview's platform status ([platform metrics](platform-metrics.md)) |
| **Security basics** | Any OpenID Connect provider (`Auth:*` settings, [identity provider](deployment.md#identity-provider)), the Keycloak realm for local use, the roles `viewer`, `operator` and `admin`, tenant isolation, audit records |
| **Operations** | Backup and restore scripts, the compose deployment, the upgrade drill, the scale harness, retention of finished rows ([deployment](deployment.md), [runbook](runbook.md), [scale tests](scale-tests.md)) |
| **Integration instances** | The integration core: instances bound to a tenant, plugin configuration, secret references, health, external references and mappings, OTLP ingest per instance, and an outbound client held to the instance's destinations. The core ships no vendor plugin ([extensibility](extensibility-integrations.md)) |
| **Grafana integration** | Optional links from services and alerts to a Grafana overview, with a read-only ClickHouse user and tenant row policy |

## Extension points

Each extension point is a versioned contract in the `Juice.Observability.Extensibility` package, and the core's own features use the same contracts,
so the core's tests exercise them before any module depends on them. A module implements `IObservabilityModule`
([extensibility](extensibility.md)); a host adds it with `AddObservabilityModule<T>()`; `GET /api/v1/modules` lists what the site runs.

| # | Extension point | Where it is described |
|---|---|---|
| E1 | Module contract and composition in code | [extensibility](extensibility.md#the-contract) |
| E2 | Rule templates and threshold providers | [rules](extensibility-rules.md) |
| E3 | Leased workers | [workers and events](extensibility-workers-events.md) |
| E4 | Data per module: its own schema, history table and migrations, adopting tables that already exist | [extensibility](extensibility.md#limits-in-20-m2) |
| E5 | API groups under `/api/v1/tenants/{id}/{module}/…`, on the core's roles, problem details, paging and audit | [extensibility](extensibility.md#the-contract) |
| E6 | Domain events and `IAlertSource` | [workers and events](extensibility-workers-events.md) |
| E7 | Console slots: routes, menu entries, Overview panels and detail-page sections, from `@juice-js/observability-<module>` libraries | [Console](extensibility-console.md) |
| E8 | Notification channels and types, through the Juice.Notifications registry | [notifications](extensibility-notifications.md) |
| E9 | Evidence and links on alerts, services and resources | [evidence](extensibility-evidence.md) |
| E10 | Integration plugins and instances | [integrations](extensibility-integrations.md) |
| E11 | External references and mappings | [integrations](extensibility-integrations.md) |
| E12 | Integration sinks: OTLP with a token per instance, change events | [ingest](integrations-ingest.md) |
| E13 | The integration outbound client and its destination policy | [outbound](integrations-outbound.md) |

The core services a module may read (alerts, open incidents, hosts, dependencies, health) and the writes it may make go through tenant-bound
interfaces ([core services](extensibility-core-services.md)); a module never reads the core's `DbContext`, and the core never references a module's tables.

## Enforcement points

The public core is where the boundary between a site and the outside is enforced, so that a customer's security team can read the code that decides
what leaves the site and what is accepted from outside. These are the export outbox and export policy check, the AI data policy check, the remote
intent verifier, the device key registry, the `cloud-relay` channel and installation signing, with the Connector as a separate package and container.

**They are not in core 2.0.0.** The architecture places them in this repository; none is built yet, and a 2.0 site has no code for them. Nothing
leaves a site except the notifications its own administrator configures. When they land they will be listed here and in the release notes.

## What is private

These features were in 1.x and are not in the 2.0 core. Each is a module from a private edition, compiled into a distribution image.

| Feature | Edition | Module name in `/api/v1/modules` |
|---|---|---|
| SLOs, error budgets and burn-rate alerts | Observability Pro | `slos` |
| Correlation ranking and suggestions on alerts and incidents | Observability Pro | `correlation` |
| Capacity view, load runs and their analysis, the calibrated capacity panel on the Overview | Observability Pro | `capacity` |
| Escalation policies and their selection, and Slack and Teams delivery for alerts | Observability Pro | `escalation` |
| Agents, action requests, approvals, remediation and diagnostic bundles, and the agent binary | Observability Agent | `agents` |

Also private, and never part of this repository: installers and high-availability profiles, SAML, LDAP and Entra adapters, audit export, off-host
backup and disaster recovery, licensing, multi-tenant hosting, signed hardened images and support bundles (Observability Enterprise); the fleet control
plane and Cloud services (Cloud); the mobile app (Mobile); and model-based forecasting and anomaly detection, and local or cloud language models (AI).

A core-only site keeps the rows these features wrote in 1.x and never reads, changes or drops them. `GET /api/v1/modules` lists the feature under
`unclaimed` while its tables hold rows, and the log says so once at start ([deployment: upgrading from 1.x](deployment.md#upgrading-from-1x-to-20)).

## Proposed: Browser RUM

Browser Real User Monitoring is planned as a separate track after the core foundation ([roadmap](observability-platform-roadmap.md)). Its
split is an owner decision. The proposal keeps the browser SDK and the Browser Telemetry Gateway in this repository in any case, because the
SDK runs in customers' public pages and the Gateway is an enforcement point. The schemas, basic rollups, basic RUM views and rules on the
browser service would be core too, and the analysis (backend-impact ranking, release and segment comparison, error grouping with source
maps, RUM SLOs) would go to Observability Pro. The alternative keeps only the SDK and the Gateway here. The SDK's npm name is a working name
until then.

## Licence

The public core is MIT. 1.x releases, up to and including the last 1.x, stay MIT. The private modules have their own terms
(`TBD (owner)`: licence texts are set before the private stable tags).
