# @juice-js/observability-rum

The browser SDK for Pavellis Observability real user monitoring. It sends page views, Core Web Vitals (with FCP and TTFB), JavaScript
errors, page load and API calls to your Browser Telemetry Gateway, as OpenTelemetry (OTLP/HTTP JSON). It is a thin layer over OpenTelemetry
JS and `web-vitals`. It holds no secret: the app key identifies your browser application and is public.

Alpha: `npm i @juice-js/observability-rum@alpha`.

```ts
import { init } from '@juice-js/observability-rum';

const rum = init({
  endpoint: 'https://rum.example.com',        // your Gateway
  appKey: 'jrk_…',                             // from your browser application's registration
  sampleRate: 0.1,                             // sessions sampled for page views, vitals and API calls; errors are always sent
  propagateTo: ['https://api.example.com'],    // exact origins that get traceparent, besides the page's own
  queryAllowlist: ['page'],                    // query parameters kept on API calls
  consent: 'pending',                          // nothing stored or sent until setConsent('granted')
  route: () => router.currentTemplate,        // optional: your router's route template
});
rum.setConsent('granted');
rum.setRoute('/orders/:id');                   // a new page view in a single-page app
```

Without a bundler: `dist/observability-rum.min.js` sets the global `JuiceRum` (`JuiceRum.init({...})`).

## What it collects, and what it never does

- Routes, not URLs: the path becomes a template (`/orders/42` → `/orders/:id`; ids, tokens and e-mail addresses become placeholders), the
  query and fragment are dropped except allowlisted query keys on API calls. The Gateway does the same again.
- Error messages and stacks are capped and masked (URL queries, bearer tokens, JWTs, e-mail and IPv4 addresses, long tokens).
- Never form values, cookies, headers, request or response bodies, the user agent string or a user id. The session id is random, rotates
  after 30 minutes idle or 4 hours, and lives in `sessionStorage` only once consent is given.
- `traceparent` goes only to the page's own origin and `propagateTo`, only for sampled sessions, never to the Gateway.
- Delivery: `fetch` with `keepalive` (it outlives the page, so `pagehide` flushes too), no credentials, `text/plain` (no CORS preflight).
- Consent pending: no API call is traced and no `traceparent` is added until consent is given. A page that already set up OpenTelemetry
  keeps its own globals; the SDK then traces no API call. One `init()` per page at a time.
- Errors: at most 100 per page view, a repeated message once.

See [docs/telemetry-sources.md](../../docs/telemetry-sources.md#browser-applications) for registering a browser application.
