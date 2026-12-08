# Prometheus data through the Collector

A site that already runs Prometheus-instrumented services (an exporter, a service with a `/metrics` page) can have them in Juice without changing
them. The platform Collector scrapes their pages, stamps the deployment's tenant, and stores the points beside the OpenTelemetry ones. The service
is then discovered, has health, its metrics are in the Metrics catalog, and a MetricThreshold rule can alert on them. OpenTelemetry, Prometheus
and a mix of both are all normal: nothing here replaces the OTLP path, and a service can send both.

This is the 2.0 path: Juice **copies** the data. Querying a Prometheus where it is, Alertmanager and the other sources come later ([what's coming](#whats-coming)).

## How a site points the Collector at its targets

The scrape is optional and off by default. It is a second Collector configuration file, `deploy/local/collector/prometheus-site.yaml`, which adds
a `prometheus/site` receiver and a `metrics/prometheus-site` pipeline to the platform Collector's own (`collector/config.yaml`, unchanged). The
Collector merges the two files when it gets both:

```yaml
# deploy/local/docker-compose.override.yml (yours)
services:
  otel-collector:
    command:
      - "--config=/etc/otelcol-contrib/config.yaml"
      - "--config=/etc/otelcol-contrib/prometheus-site.yaml"
    environment:
      JUICE_PROMETHEUS_TARGET: shop-exporter:9100      # host:port of the /metrics page
      JUICE_PROMETHEUS_JOB: shop                       # becomes service.name (below)
      JUICE_PROMETHEUS_SCRAPE_INTERVAL: 30s            # default 15s
    volumes:
      - ./collector/prometheus-site.yaml:/etc/otelcol-contrib/prometheus-site.yaml:ro
```

The three variables cover one target. For more, edit `prometheus-site.yaml`: add entries to `static_configs`, or more `scrape_configs` jobs. The
receiver takes a Prometheus scrape configuration unchanged, so `relabel_configs`, `metrics_path`, `scheme`, basic auth and the service discovery
mechanisms the receiver supports all work. The Collector must be able to reach each target on the network (compose: the same network as the
target, or a published port). Restart the Collector after a change. The e2e stack (`deploy/local/e2e/compose.e2e.yml`) is a working example,
with `prom-demo`, a target that serves a `/metrics` page and nothing else.

## What reaches Juice

| Prometheus | In Juice |
|---|---|
| `job` | `service.name` of the resource. A `job` of `team/api` is `service.namespace` `team` and `service.name` `api`, so the service is `team/api` |
| `instance` | `service.instance.id`, one instance per target |
| a sample's other labels | attributes of the data point, as Prometheus wrote them |
| `target_info` | **dropped.** The receiver would merge its labels into the resource, where a target could overwrite `service.name` and `service.instance.id` (and so write into another service) or add resource attributes of its own choosing |
| the metric name | kept as Prometheus wrote it (`demo_queue_depth`). Counters keep `_total`; a histogram arrives as a histogram |

Because `target_info` is dropped, the identity is always the job and instance, as above. **An exporter that publishes `target_info` (an
OpenTelemetry SDK with a Prometheus exporter does) loses those resource attributes on this path** (`deployment.environment.name`, `service.version`,
and so on). Send such a service over OTLP instead. Credential-like attributes (names containing `password`, `secret`, `api_key`, `token` and the
like) are removed from the resource and the data points before storage, as on the other pipelines. **Warning:** a scrape job without the drop, or with `honor_labels: true`, lets a target set `service.name` and `service.instance.id`. Never set
`honor_labels: true` on a site scrape job. Repeat the `metric_relabel_configs` drop in every
scrape job you add to `prometheus-site.yaml`.

A service found this way is an ordinary service: it is discovered from its metrics (no span is needed), its instance is Healthy while its points
are fresh (and Offline when they stop), it can be the Service of a MetricThreshold rule, and it appears in Services and in the Metrics catalog.

**When a `job` matches an OpenTelemetry `service.name`, both land on one service.** A site that instruments `shop` with OpenTelemetry and also has a
Prometheus job named `shop` sees one service `shop` with the traces and the OTLP metrics from one and the scraped metrics from the other.

**A scrape target on the host of an OpenTelemetry process is that process's metrics endpoint (2.2, #253).** The scrape pipeline marks what it
stores with `juice.scrape` (after the strip, so a target can't set it; the OTLP pipelines strip it, so an app can't claim it). Discovery links a
scraped instance to the active process of the same service and environment whose `host.name` is the target's host (the newest, during a
restart's overlap), and the process is listed once, with "metrics: scrape <target>"; its Metrics tab includes the scraped series. The match is by
name only, with no DNS lookup: **name the target by the host name the process reports** (`web-1:9100`, not its IP address). A target with no
such process is listed as "(scrape target)". The link affects display and counting only, never which tenant, service or environment data belongs
to (W-66). After upgrading, use this release's `prometheus-site.yaml` (it adds `resource/mark_scraped`); until then scrapes are listed as before.
**When the names differ, they are two services**, for example `shop` and `shop-exporter`, until the mappings of the SRC track exist. Name the `job`
as the service is named in OpenTelemetry (`JUICE_PROMETHEUS_JOB`, or `job_name`) if you want one. Two services that are the same thing can also
be joined by an alias (see the resource model in the [roadmap](observability-platform-roadmap.md)).

## One tenant

Scraped data carries no token, so Juice can't tell whose it is from the request. The scrape pipeline therefore stamps **the deployment's single
tenant** (`JUICE_PLATFORM_TENANT_ID`), the same one the application pipelines stamp, and never the reserved `juice-platform` tenant.
The rules are these (W-33):

- The tenant is never taken from the target. A label named `juice.platform_tenant_id`, `tenant.id` or `platform.tenant.id`,
  and every attribute starting with `juice.` or `juice_`, in any case (the reserved names, and the spelling Prometheus escaping gives them), is removed from the resource, the scope and each data point **before** the stamp,
  and the stamp overwrites whatever is left. A target can't put its data in another tenant or write a reserved attribute.
- A scrape is for a **single-tenant deployment**, which is the default. A deployment that hosts several tenants (Enterprise multi-tenant hosting,
  Cloud) must not use this file: every target would land in the one tenant. Scoping a source per tenant is part of the SRC track.
- The scraped service shows in the Console and the API under that tenant only, as any other.

## What it costs

- **The data are copied.** Every scraped sample is stored in ClickHouse, in the metrics tables, under the metrics retention (`JUICE_METRICS_TTL`).
  The load is the targets' series times the scrape rate. A target with 5,000 series scraped every 15 s is about 333 points a second, which is
  inside what one machine carries ([sizing](deployment.md#sizing-and-scaling)), but a site with many large targets should raise the interval or
  drop series it doesn't need with `metric_relabel_configs` (a `drop` action).
- **High-cardinality labels become high-cardinality attributes.** Each distinct label set is its own series in ClickHouse, as in Prometheus. Drop
  labels such as a request id before they are stored.
- **Names stay Prometheus names.** A rule and the Metrics page use `demo_queue_depth`, not a dotted OpenTelemetry name. A signal pack that reads
  OpenTelemetry names (for example `http.server.request.duration`) doesn't read a Prometheus `http_request_duration_seconds`. Rules on a scraped
  metric are MetricThreshold rules, which take any name.
- **A target that is down isn't yet a service that is unhealthy.** The receiver also stores the scrape's own series (`up`, `scrape_duration_seconds`,
  `scrape_samples_scraped`) under the job's service, and `up` is 0 when the scrape fails. Those points keep arriving, so the service's health, which
  reads the freshness of its points, doesn't change when the target dies. The shipped `scrape-target-down` rule alerts on it: a Warning for each target
  (job and instance) whose scrapes all failed for 3 minutes ([deployment guide](deployment.md#scrape-target-down)). Health that reads a source's own
  status is the SRC track's work.
- **The Collector scrapes from where it runs.** It needs a network path to every target and, for a target that needs a credential, the credential
  in its configuration (use `${env:NAME}`, never a value in the file).

## Remote write

The pinned Collector distribution (`otel/opentelemetry-collector-contrib:0.163.1`) includes a `prometheus_remote_write` receiver, so a Prometheus
server could push its data (`remote_write`) instead of being scraped. It is **Alpha** in that version, it needs its own TLS listener and
bearer token published by the compose file, and it was not proven in 2.0, so it is **not enabled** and not part of the supported path.
Scraping is. The commented note in `prometheus-site.yaml` says where it would go. It will be revisited when the receiver is beta.

## What's coming

The SRC track (Architecture §2.7), after core 2.0:

1. The source ADRs and the query seam.
2. The Alertmanager event plugin: alerts a site's Prometheus already raises, received, mapped and correlated, not re-evaluated.
3. Prometheus discovery and target health: `up`, scrape errors and the targets themselves as evidence, separate from the health of what they observe.
4. External Prometheus query for investigations and the service overview: the data stay in the Prometheus, queried in place, through a bounded seam.
5. Health from several sources.

Until then, Juice's own rules evaluate only the data it holds, so a rule on a scraped metric works because the data were copied. Alertmanager's
routing, silences and inhibition stay where they are.
