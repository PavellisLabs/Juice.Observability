# Integration telemetry ingest (E12)

An integration plugin can send spans about its own runs. They go through the Collector like application telemetry, but on a receiver
of their own, where the **instance and kind come from the token** and never from what the sender says. Security record: W-27.

## The receiver

| | |
|---|---|
| Receiver | `otlp/integrations`, OTLP/HTTP on port `4320`, TLS 1.2+ |
| Authentication | `bearertokenauth/integrations` against `secrets/integration-otlp-tokens` |
| Pipelines | `traces/integrations`, `metrics/integrations`, `logs/integrations` into the same ClickHouse exporters as the application pipelines |
| Token | `jit_<pluginKey>_<instanceId>_<64 hex>`, e.g. `jit_sample.jobs_0123456789abcdef0123456789abcdef_<secret>` |

An application token is refused on 4320 (401) and an integration token on 4317 and 4318 (401), because each receiver reads its own
file. The file starts with one placeholder line that has no token's shape: the Collector accepts every line as a bearer, but no instance
can be read from the placeholder, so its records are dropped. Because it is accepted, it is a secret of the deployment: `init.sh` writes
`placeholder-<64 random hex>` and replaces the fixed placeholder an earlier version wrote (`integration-token.sh init`). Treat the file
like the other token files.

## What the pipelines do, in order

1. `memory_limiter`.
2. `transform/strip_untrusted_tenant` deletes the tenant attributes **and every `juice.integration.*` attribute** at resource, scope
   and record level. Whatever the sender set is gone.
3. `resource/integration_bearer` copies the request's `Authorization` header (read from the client metadata the receiver keeps with
   `include_metadata: true`) into the temporary resource attribute `juice.integration.bearer`.
4. `transform/integration_identity` matches the header against `^Bearer jit_<kind>_<32 hex>_<64 hex>$`, sets
   `juice.integration.kind` and `juice.integration.instance` from it, and deletes the temporary attribute. When the pattern does not
   match (the placeholder, or several `Authorization` headers, which the Collector joins with `;`), nothing is set.
5. `filter/integration_identity` drops every resource that lacks a well-formed instance and kind. It is fail closed: a condition that
   raises rejects the batch.
6. `resource/stamp_tenant` stamps the deployment's tenant from configuration.
7. `transform/redact_integrations` removes credential-like keys on every level of every signal, which also catches
   `juice.integration.bearer` if an earlier step ever left it behind.

The token text is never an attribute at export. Application pipelines also strip `juice.integration.*`, so an application can't
pose as an integration.

Checked on Collector contrib 0.163.1: `from_context: metadata.authorization` returns the authenticated request's header; with two
`Authorization` headers the authenticator tests the first, and the identity step sees both joined and refuses them.

## Tokens

`deploy/local/scripts/integration-token.sh issue|revoke|list` (runbook: "Integration tokens"). A change takes effect after the
Collector restarts.

## In-process export (plugin spans)

The core adds an implicit optional secret `otlpToken` to every plugin's descriptor; a plugin that declares that name itself is
refused when the host composes. Telemetry for a run is on only when:

- `Modules:integrations:Otlp:Endpoint` is set (the Collector's 4320 address, for example `https://otel-collector:4320`), and
- the instance's `otlpToken` resolves to a token that names **this** instance and plugin.

Otherwise `IIntegrationTelemetry.Enabled` is false, the run goes on, and `juice.integration.telemetry.runs{state}` counts why
(`no_endpoint`, `no_token`, `token_mismatch`). The token text is never logged or put in a metric.

| Setting | Default | |
|---|---|---|
| `Modules:integrations:Otlp:Endpoint` | none | the integration receiver's URL |
| `Modules:integrations:Otlp:MaxSpansPerRun` | 10000 | more spans are dropped and counted (`spans_dropped`) |
| `Modules:integrations:Otlp:FlushTimeout` | 5 s | the end-of-run flush is bounded; a Collector that is down never fails the run |
| `Telemetry:Otlp:CaFile` | | the CA the exporter trusts, as for the platform's exporter |

Each run gets its own provider and source `Juice.Integration.<idN>.<random>`, with resource `service.name = <pluginKey>`,
`service.namespace = juice-integrations` and the instance and kind attributes (the Collector overwrites those from the token anyway).
Plugin metrics and logs over this path are not built; spans only.

## Known gap

A leaked token lets its holder send telemetry as that one instance until the line is removed and the Collector restarts.
