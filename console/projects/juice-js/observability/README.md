# @juice-js/observability

The Pavellis Observability pages for an Angular app built on `@juice-js/layout`: services, traces, dependencies, logs, metrics,
resources, alerts and rules. The pages read only the Pavellis Observability API (the `Juice.Observability.Api` NuGet
package, or the platform image).

## Use

```ts
// app module or app config
providers: [
  provideHttpClient(withInterceptorsFromDi()),
  provideJuiceObservability({ apiBase: '', basePath: '/observability' }),
],

// routes: mount the pages under basePath, behind your own sign-in guard
{ path: 'observability', children: OBSERVABILITY_ROUTES.map(r => ({ ...r, canActivate: [AuthGuard] })) },

// menu (juice-layout)
MenuModule.forRoot([...yourMenus, ...observabilityMenus('/observability', 100)]),
```

The menu puts the investigation pages at the top (Overview, Services, Traces, Logs, Metrics, Alerts, Incidents) and the
rest in two groups: Explore and Configure. A module library adds its own entries and groups (the agents module's Automation group, say). juice-layout
opens a group on any of its pages and adds the page switcher: every page one Ctrl+K away, and go-to keys
for the top pages (`g s` Services, `g t` Traces, `g l` Logs, `g m` Metrics, `g a` Alerts, `g i` Incidents, `g o`
Overview).

The Agents and Approvals pages, and the count of requests waiting for approval, are the agents module's library's (core 2.0 M5), a separate private package.
`provideJuiceObservability({ approvalCount })` is no longer read.

It needs `@juice-js/layout`, `core`, `ui` and `icons` 3.0.0-alpha.32 or later, and `lucide`. `provideJuiceObservability` registers
layout's Material icon names (`MATERIAL_ICON_ALIASES`), so the menu entries the pages and modules add draw their icons.

```scss
// styles.scss (the app's global styles, once)
@use '@juice-js/layout';
@use '@juice-js/observability';
```

The pages' colours follow layout's tokens (`--juice-color-*`), so they take the accent and the light or dark mode the
viewer picks. They read them through `--jc-*` custom properties set under a zero-specificity `:where(:root)`, so an app
that sets one itself (`--jc-ok`, `--jc-muted`, ...) wins wherever it comes in the file. The line charts draw with Juice UI's
`chartTheme()`, so their series follow `--juice-color-chart-1` to `-5`: set those to recolour the charts and the trace view
together. A theme switch at runtime repaints the charts and the graph.

- `apiBase`: the API origin; empty when the API serves the app.
- `basePath`: where the routes are mounted; every link between pages goes under it.
- `auditLink` (optional): a link from a trace to its audit records, shown on the trace page as "Audit records ↗".
  With `@juice-js/audit` mounted at `/audit`: `auditLink: id => ['/audit/traces', id]`. A string is an external URL.
  Without it, the trace page shows no link.
- The trace page's resource usage reads .NET's `System.Runtime` meter (.NET 9+): add
  `AddMeter("System.Runtime")` to the host's `WithMetrics`. If traces are sampled, also add `AddAspNetCoreInstrumentation()`
  there: requests are then counted from `http.server.request.duration`, not from spans, which undercount.
- The router needs `bindToComponentInputs: true`. The pages take their route and query parameters as inputs.
- The host's bearer-token interceptor (`@juice-js/auth`) must cover `apiBase`. The token carries the `platform_tenant`
  claim and a platform role (`viewer`, `operator` or `admin`).
