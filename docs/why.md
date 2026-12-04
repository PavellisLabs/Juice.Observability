# Why this, and when to choose something else

*Draft for owner review. Describes the 2.0 public core (MIT); 2.0 is still in alpha. Competitor facts were read from their own pages on 4 December 2026 (sources below); prices and tier limits change, so none are quoted.*

Juice Observability turns the OpenTelemetry your services already send into something to operate from: a service inventory, health with reasons, an alert lifecycle and incidents. It does not need Juice services ([what a service must send](telemetry-requirements.md)).

## What you get out of the box

- **A resource model from telemetry alone**: applications, services, instances, environments, hosts, containers, pods, messaging destinations and databases, found without configuration.
- **Health with reasons**: per instance, service, application and host, with a stable reason code and how fresh the data is.
- **Investigation**: topology with the evidence for each edge, trace, log and metric search, and a timeline that puts changes next to the alerts they may explain.
- **Alert lifecycle**: ten typed rule templates, pending, firing and resolved with hysteresis, silences and maintenance windows, incidents with an assignee and notes, signed webhooks and email.
- **Tenancy and sign-in**: any OpenID Connect provider that issues JWTs, three roles and audit records, in the MIT core. Keycloak and one other provider are tested; Entra, Okta and Auth0 have written recipes, not tests.
- **Embeddable**: the API and the Angular pages are NuGet and npm packages you can host inside your own application, with a module contract for your own pages, rules and channels.

## Where others are better

| | Grafana (LGTM) | SigNoz | Uptrace |
|---|---|---|---|
| Choose it when | you need dashboards over many data sources, scale-out storage, profiling, frontend monitoring or managed on-call | you want one OpenTelemetry APM app with a managed option and more alert channels and types today | you want a light ClickHouse APM with cheap cloud ingest |
| What it does better | breadth, ecosystem, visualisation, horizontal scale | APM depth, alert types (anomaly, exceptions), channels in the free product | query focus, sharding in its paid edition |
| Licence | AGPL-3.0 for Grafana, Loki, Tempo and Mimir; enterprise features paid | MIT outside `ee/` | AGPL-3.0; paid tiers |

Our gaps today: no dashboard builder (Grafana is the optional answer, we link to it), no profiling, frontend monitoring, synthetics or log pipelines, no on-call schedules, one ClickHouse node and one Collector, self-hosted only, PostgreSQL only. Slack, Teams, escalation, SLOs and agents are in private editions, not this repository.

## Choose this when

You run OpenTelemetry services, want inventory, health and the alert-to-incident flow without building dashboards first, need OIDC roles and audit without an enterprise tier, or want to embed the pages in your own application. Choose one of the above when the left column describes your problem.

Sources: grafana.com/licensing, grafana.com/pricing, grafana.com/docs (alerting, access control); signoz.io/pricing, signoz.io/docs/alerts, github.com/SigNoz/signoz (LICENSE); uptrace.dev/editions, uptrace.dev/pricing, github.com/uptrace/uptrace.
