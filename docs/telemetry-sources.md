# Telemetry sources: per-source OTLP tokens

Each app or host that sends telemetry is a **source** with tokens of its own (ZT-1 G2, whitebook W-71). The Collector reads the source from
the token and stamps it as `juice.source.id`, so one sender can't pass its data off as another's, and one token can be revoked alone.

## The rules

- **Bound at issue.** A token is `jot_<source Id, 32 hex>_<64 hex>`. It belongs to one source of the deployment's tenant. The Collector takes
  the source Id from the token of the authenticated request, never from an attribute the sender set (it deletes any `juice.source.*` first).
- **The deployment's tenant only.** The Collector stamps every request with the deployment's tenant (`Platform:TenantKey`, the
  `JUICE_PLATFORM_TENANT_ID` it is given), whatever tenant a token was issued under. So the API refuses (409) to list, create or issue for
  any other tenant: an admin of a second tenant can't get a token that writes into this one. The tenant moves into the token with multi-tenant Cloud.
- **Expires.** At most a year (`Otlp:SourceTokens:MaxDays`, 365 by default and at most). A token past its expiry stops working within a
  minute, and its expiry is audited.
- **Two at a time.** A source has at most two active tokens, so a rotation overlaps: issue the new one, move the sender, revoke the old one.
  A third is refused (409).
- **Shown once.** The API returns the token only in the response that issues it. The database keeps its SHA-256 and last four characters.
- **Revocation needs no restart.** Issuing and revoking rewrite the Collector's token file before they commit; its file watch applies the
  change within a second or two.
- **Admin only**, every change audited (`telemetry-source.create`, `source-token.issue`, `.rotate`, `.revoke`, `.expire`) with the source
  and last four, never the token.

## The API

All under `/api/v1/tenants/{tenantId}/telemetry/sources`, admin only:

| Call | What it does |
|---|---|
| `GET` | The sources and their tokens (no secrets), whether source tokens are on, and how many shared tokens are still accepted |
| `POST {"name": "shop"}` | A source |
| `POST /{sourceId}/tokens {"expiresInDays": 90}` | A token; the body may be `{}` for the longest lifetime. The response holds the token, once |
| `DELETE /{sourceId}/tokens/{tokenId}` | Revokes it now |

A sender uses the token as before: `OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer jot_…"`.

## How the file reaches the Collector

The API writes the token file; the Collectors read it. On the local stack (`deploy/local/docker-compose.yml`) it lives in the `source-tokens`
volume, not a bind mount: Docker Desktop doesn't pass a host file's changes into a container, so the Collector's file watch would never see
them (#292). The `source-tokens-init` service prepares the volume each time it starts (`scripts/source-tokens-init.sh`): the API's user owns
the folder, the Collectors read through its group.

The database keeps hashes only, so a rewrite keeps the lines of the file whose token is still active, adds the one being issued, and
rewrites the file in place, after a copy beside it (`.tmp`) so a crash mid-write loses nothing. Never by rename, so the Collector keeps watching the
same file (#334). Every writer takes one lock in its transaction, and writes before it commits: a failed write rolls the change back. The other
way round, if the commit fails after an issue wrote the file, the Collector accepts a token the database doesn't know until the next rewrite:
the worker rewrites the file every `Otlp:SourceTokens:Interval` (a minute).

Without `Otlp:SourceTokens:File` (`scripts/run-api.sh`, an API outside the stack) the feature is off: `GET` says so and issuing is refused.

## Shared tokens (legacy)

`secrets/otlp-tokens`, written by `scripts/init.sh` (the sample's and the host Collector's are there too), is still accepted in 2.2: the API
and `source-tokens-init` copy it into the volume's file. What it sends is stamped `juice.source.id=legacy`, so what still uses a shared token
shows in the data, and `GET …/telemetry/sources` counts them. Move each sender to a source of its own; then set
`JUICE_ALLOW_LEGACY_OTLP_TOKENS=false` in `.env` (the API's `Otlp:SourceTokens:AllowLegacy`) and recreate the stack. Shared tokens are
planned to be removed in 2.3.

<a id="browser-applications-planned"></a>
## Browser applications

Browser Real User Monitoring (the RUM track in the [roadmap](observability-platform-roadmap.md#browser-rum-track-decided-2026-12-09))
adds sources of kind `browser`. A browser can't keep a secret, so a browser source has **public app keys** instead of tokens. An app key
identifies one browser application in one environment and grants nothing else. It is never treated as a secret. The Browser Telemetry Gateway
accepts a payload only for a known, unrevoked key from an allowed origin, within rate and size limits. It stamps tenant, application,
service, environment and `juice.source.id` from the source, never from the payload, and it forwards under its own source token, which works
like the tokens above. App keys don't expire, because they are compiled into deployed pages. They rotate with two active at once and are
revoked at once.

RUM is in alpha and off by default: it needs the compose profile `rum` and `JUICE_RUM_ENABLED=true`. An admin registers a browser
application with `POST /api/v1/tenants/{tenantId}/rum/registrations` (namespace, name, environment, allowed origins), which answers
with its first app key.

### The browser SDK

`@juice-js/observability-rum` (`npm i @juice-js/observability-rum@alpha`, or the `dist/observability-rum.min.js` script) sends page views,
web vitals, errors, page load and API calls to the Gateway:

```ts
import { init } from '@juice-js/observability-rum';
init({ endpoint: 'https://rum.example.com', appKey: 'jrk_…', sampleRate: 0.1, propagateTo: ['https://api.example.com'] });
```

- **Privacy by default.** Paths become route templates (`/orders/42` → `/orders/:id`), queries and fragments are dropped (except
  `queryAllowlist` keys on API calls), error messages are masked, and no form value, cookie, header, body, user agent string or user id
  is collected. The Gateway applies the same rules again, so data sent without the SDK is held to them too.
- **Consent.** With `consent: 'pending'` nothing is stored (not even the session id in `sessionStorage`), nothing is sent and no
  `traceparent` is added; up to 100 items wait in memory. `setConsent('granted')` sends them; `setConsent('denied')` drops them, removes
  the stored session id and stops the SDK.
- **Sampling.** Per session (`sampleRate`, default 1): page views, vitals and API calls of sampled sessions only; errors always.
- **Trace context.** `traceparent` goes only to the page's own origin and the exact origins in `propagateTo` (no wildcards), only from
  sampled sessions, and never to the Gateway. Those backends must allow the `traceparent` header in their CORS answer.
- **Units.** `juice.rum.vital.value` is in milliseconds for LCP, INP, FCP and TTFB; CLS is its unitless score.

The package's [README](../sdk/browser-rum/README.md) has every option.

## Not yet

- **Refusals aren't visible.** The Collector refuses an unknown or revoked token before its pipelines, and neither its metrics nor the API
  see it (#296).
- **The source doesn't limit `service.name`.** The stamp records who sent what; a rule that alerts when a source sends as a service it
  doesn't own is a follow-up.
- **Integration tokens** (`secrets/integration-otlp-tokens`) still need a Collector restart after a change; they move to this store next.
