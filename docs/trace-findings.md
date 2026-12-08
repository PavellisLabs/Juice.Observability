# Trace findings (Layer 1)

Every trace page opens with **Findings**: a short, deterministic account of one trace. It says what the user got, where the time went, and what went wrong, and each finding points to its span or log line. No model is involved, and the same trace always gives the same findings.

```
GET /api/v1/tenants/{tenantId}/telemetry/traces/{traceId}/findings[?from=…&to=…]
```

- **Access:** the same role (`platform.read`) and tenant scope as reading the trace. Another tenant's trace and an unknown one are both 404, as is a trace with no spans and no logs.
- **Trace id:** 32 hex characters, or a W3C `traceparent`.
- **`from` and `to`:** used only for a trace without spans. The trace-id index holds spans only, so such a trace is looked up by its logs in that window: the last 24 hours by default, at most 24 hours.

```ts
interface TraceFindings {
  traceId: string;
  summary: { rootService: string | null; rootName: string | null; status: string | null; durationMs: number | null;
             usualMs: number | null; usualScope: 'route' | null; spans: number; services: number; logs: number };
  findings: { kind: FindingKind; severity: 'error' | 'warning' | 'info'; text: string; evidence: Evidence[] }[];  // error, warning, info
}
type Evidence = { span: string } | { log: { timestamp: string; spanId: string | null } };
```

## Rules

**Time accounting** comes first:

- **Root:** the span without a parent, else the earliest.
- **Orphans:** a span whose parent was never exported is adopted by the innermost span of its service that encloses it.
- **Self time:** a span's duration minus the union of its children.
- **Wrapper:** a span with children and self time under 10 %.

**Usual times** come from the 24 hours before the trace:

- The p50 per service and span name, in at most 5,000 traces with the same root service and name, needing at least 5 traces.
- A client call may fall back to its p50 over all routes, labelled as such; other spans may not. That p50 is of the first 50,000 matching rows ClickHouse reads, not a random sample.
- These baselines must be read within 1.5 s and only when a query slot is free. Otherwise they're dropped, and a `telemetry` finding says so; the request doesn't fail.

| Kind | Severity | When |
|---|---|---|
| `time` | info | Self time by owner: a call to a host with no telemetry counts as that host's, a database call as `<service> → database`. Then the 3 spans with the most self time (wrappers excluded) |
| `slow` | warning | A non-wrapper span at ≥ 3× its usual time **and** ≥ 100 ms over it |
| `gap` | warning | Inside a span with children (not a client, producer or database call): one interval of ≥ 1 s **and** ≥ 25 % of the span that no child covers and no log falls strictly inside. Names the log just before it; never guesses what filled it |
| `cold-start` | warning | The root's `service.instance.id` sent its first span ≤ 60 s before the trace, and the trace took ≥ 3× its usual time |
| `opaque` | warning | A leaf client call to a host that sends no telemetry, if it was slow, answered ≥ 400, or took ≥ 25 % of the request and ≥ 100 ms |
| `error-origin` | error | The deepest error span (error status, or HTTP ≥ 500 with no error below it), with the path it propagated up. Its evidence is that span |
| `call-failed` | warning | A client call answered 4xx without an error status (a 4xx with error status is an `error-origin`) |
| `hidden-failure` | error | The root answered 2xx or 3xx, but the trace has an error span or an Error/Critical log. Its evidence is the root |
| `log` | the log's | Warning, Error and Critical logs; an Information log that reports a failure (`failed`, `denied`, `forbidden`, `unauthorized`, `refused`, `rejected`), except EF's `Executed DbCommand`. The message template is filled from the record's attributes. At most 20, most severe first, then "and N more" |
| `secret` | warning | The Collector's mask markers (`***jwt***`, `Bearer ***`) in the trace's attributes or logs: credentials were logged |
| `not-sampled` | info | No spans, and every log line carrying the trace id is marked not sampled (trace flags without the sampled bit) |
| `spans-missing` | warning | No spans, and some log line is marked sampled or carries no flags (a source that sends none says nothing about sampling) |
| `telemetry` | info | Orphan spans per service; log templates with unfilled placeholders; a trace cut at the limits; baselines dropped |

## Limits and guarantees

- **Reads:** at most 5,000 spans and 500 logs of a trace. Above that, a `telemetry` finding says the findings cover part of it.
- **Generic:** no rule names an app, path or message.
- **Text:** built only from the trace's own values: service, span name, URL path without its query, status and ms. Log text is at most 300 characters, as the Collector masked it, and masked again on rendering.
- **Tenant scope:** every query, the baselines included, filters on the Collector-stamped tenant and is bounded in time and rows.
