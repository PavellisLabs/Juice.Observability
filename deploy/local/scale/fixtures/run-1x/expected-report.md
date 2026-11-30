# Scale step ×1: 2026-11-17 02:51 UTC

Nominal 1,000 spans/s, 10,000 metric points/s, 1,000 logs/s from 10 services × 10 instances on 20 hosts, measured for 30 minutes
after 300 s of warm-up. Host: 24 cores; Docker VM 24 vCPU, 31.1 GiB. Commit 5967929.
The load generator, on the same host, used 0.3 % of its 24 cores.
At 1× every target is a pass mark (P3).

## Measures

| Measure | Result | |
|---|---|---|
| Throughput: the offered load reached, nothing refused or dropped | 0 lost in the Collector (refused, a full queue's included, or a send failed, from before the warm-up to after the drain); sent spans 100 %, points 100 %, logs 100 % of nominal in the window, stored 100 %, 100 %, 100 % (target ≥ 98 % each) | **met** |
| Ingestion freshness p95 ≤ 30 s | p95 1.52 s, p50 1.08 s, max 2.19 s (160 probes) | **met** |
| API reads p95 ≤ 500 ms (20/s) | p95 12.3 ms, p50 5.5 ms, max 159.1 ms; 0 of 35,970 reads failed (an unanswered read counts as slower than any target) | **met** |
| Health freshness p95 ≤ 60 s | age of the evidence behind each live subject's visible state: p95 38.3 s, max 42 s; at evaluation p95 11.9 s | **met** |
| Rule breach-to-alert p95 ≤ 2 min after ForDuration | p95 65 s over 9 runs (29, 65, 55, 62, 56, 61, 57, 58, 62 s) | **met** |
| First dispatch p95 ≤ 30 s | no notifying transitions in the window | **missed** |
| Queue lag: each worker ≤ 1 min past its configured delay; no growing backlog | Notifications: oldest transition not yet planned – s past; no backlog growing; Collector export queue 3,491 items median, 7,906 max | **missed** |
| Telemetry search, last hour (no §9 target) | p95 176.4 ms, p50 88.4 ms, max 1,133.8 ms; 0 of 3,597 failed | reported |
| Console journey (no §9 target) | page p95 840 ms, max 1,397 ms; 0 of 174 pages failed (navigation timed out, a page error or an API answer ≥ 400) | reported |

## Throughput

| Signal | Sent in the window | Of nominal | Collector accepted | Refused | Export failed | Enqueue failed | Stored in the window | Of nominal |
|---|---|---|---|---|---|---|---|---|
| spans | 1,800,452 | 100 % | 1,788,986 | 0 | 0 | 0 | 1,800,029 | 100 % |
| points | 18,002,052 | 100 % | 17,904,051 | 0 | 0 | 0 | 18,000,000 | 100 % |
| logs | 1,800,452 | 100 % | 1,783,654 | 0 | 0 | 0 | 1,800,023 | 100 % |

"Sent" is the generator's 10-second counts inside the window; "Accepted" the Collector's over the sampler's samples in the window, from every source (probes,
breach runs, the stack's host metrics); refused and failed are counted from before the warm-up. "Stored" is the shop's rows timestamped in the window.

## Lags and backlogs (sampled every 10 s)

| What | p95 | Max | Configured delay | Past it (line: 60 s) | Growing |
|---|---|---|---|---|---|
| Discovery: watermark behind now (Discovery:Lag 60 s) | 86.7 s | 90.2 s | 60 s | 30.2 s | no |
| Health: oldest evaluation of a live subject (Health:Interval 30 s; shown only, health freshness is its target) | 26.7 s | 30.2 s | 30 s | 0.2 s (not judged) | – |
| Rules: oldest last evaluation of an open alert (due every 60 s) | 58 s | 59.6 s | 60 s | -0.4 s | no |
| Outbox: oldest undelivered | 0 s | 0 s | 0 s | 0 s | no |
| Notifications: oldest transition not yet planned | – s | – s | 0 s | – s | no |
| Outbox: rows not yet published (retries included) | 0 | 0 | | | no |
| Outbox: failed, waiting for a retry | 0 | 0 | | | no |
| Notifications: transitions not yet planned | – | – | | | no |

Growing: the last full 15-minute load cycle above the first by more than a noise floor.

## Resources in the window (docker stats every 10 s; CPU in % of one vCPU, 24 available)

| Container | CPU mean | CPU max | Memory max |
|---|---|---|---|
| clickhouse | 159.9 % | 1,120.8 % | 5,469 MiB |
| otel-collector | 17 % | 83.1 % | 173 MiB |
| platform-api | 13.6 % | 51.6 % | 251 MiB |
| postgres | 6.9 % | 42 % | 88 MiB |
| clickhouse-columns | 1.2 % | 28.2 % | 7 MiB |
| webhook-sink | 1.2 % | 10 % | 29 MiB |
| clickhouse-access | 1.1 % | 13.4 % | 7 MiB |
| keycloak | 1 % | 12.7 % | 1,010 MiB |
| load generator (host process) | 6.9 % | | |

## Disk (P6)

| Table | GB per day | Rows per day | Retention | At full retention |
|---|---|---|---|---|
| otel_traces | 4.32 | 86,425,863 | 30 d | 129.7 GB |
| otel_logs | 4.39 | 86,167,668 | 30 d | 131.8 GB |
| otel_traces_trace_id_ts | 0.29 | 13,104,926 | 30 d | 8.8 GB |
| otel_metrics_gauge | 0.07 | 6,675,406 | 90 d | 6.3 GB |
| otel_metrics_sum | 26.29 | 845,884,497 | 90 d | 2,366 GB |
| otel_metrics_histogram | 0.24 | 12,711,624 | 90 d | 21.5 GB |
| postgres | 0.07 | 0 | – | – |
| **Total at full retention** | | | | **2,664.1 GB** |

Growth over 30 minutes, scaled to a day: compressed parts on disk before ClickHouse's later merges, so a rough upper figure.
