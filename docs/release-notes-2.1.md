# Pavellis Observability 2.1: release notes (draft)

2.1 moves the Console onto juice-layout 3, the Juice UI platform, adds baseline rules to the core (see Changed), and adds the shared
contracts the analysis modules build on (evidence references, assessments, capability states and the release read). Everything in the API is additive against 2.0. Most of
this page is about `@juice-js/observability`, the Console pages' library, and the apps that host it; [upgrade steps](#upgrade-steps)
lists what a deployment does.

**Draft** until the [2.1 gates](acceptance-2.1.md) pass. Every planned item has merged; the notes change only if a gate finds something.

## New

- **Evidence references** ([extensibility: evidence](extensibility-evidence.md)): a stable reference to an alert, resource, metric
  window, change or release. `GET /api/v1/tenants/{tenant}/evidence/{kind}/{id}` resolves one, only within the route's tenant: 404
  when it is unknown, 410 once past retention.
- **Assessments** ([extensibility: assessments](extensibility-assessments.md)): one shape for what rules, statistics, correlation and
  AI conclude, with the kinds of claim each producer may make. `GET /assessments`, `GET /assessments/{id}`, and
  `POST /assessments/{id}/claims/{index}/confirm`. Confirming a claim is a separate, audited step that needs `If-Match`. The Free core
  writes none; the Console's assessment section appears only when a module provides them.
- **Capability states on `GET /api/v1/modules`:** each capability is installed, enabled, and available, degraded or unavailable,
  with a reason. The Console reads `core.assessments` before it calls anything, so a Free install makes no assessment calls.
- **The release read** ([releases](releases.md)): `GET /releases` and `GET /releases/{id}` give each release and its rollout
  progress, derived from service versions and change events. They read oldest first under a cap, and say when the list is cut
  (`truncated`).
- **The rule editor shows a rule's threshold source**, and **"Use fixed thresholds"** switches a rule from a module's thresholds to
  the numbers in the form. This is also the way out when the module that provided the thresholds is gone.
- The 404 page links back home.
- **Baselines in the Console:** the normal range on the service charts and the alert page, baseline rules in the rule editor and
  the rule list (with their learning state), a baseline alert's evidence rows, and change markers you can open.
- **Releases in the Console:** releases and rollout on the service page, and a release page.
- **Silence a rule from its row:** silenced alerts are marked in the list with when the silence ends (`heldUntil` on
  `GET /alerts`).

## Renamed

- **Juice Observability is now Pavellis Observability.** The name changes in the visible text only: the page titles, the shell
  brand, the core module's display name, the embedded notification application's name (renamed in place on start, by its key),
  the quickstart realm's names, and the docs. Package ids, namespaces, image names, environment variables, metric and log names,
  and every setting a deployment configures are unchanged.

## Breaking for hosts

- **juice-layout 3 required.** `@juice-js/observability` 2.1 peers `@juice-js/core`, `layout`, `ui` and `icons` at
  `^3.0.0-alpha.34` and `lucide` at `^1.0.0`. A host on layout 2.5 stays on `@juice-js/observability` 2.0.x until it moves.
- **No Angular Material in the library.** The pages use the Juice UI parts (buttons, fields, selects, tables, tabs, paginators,
  progress, icons). The library no longer peers `@angular/material` or `@angular/cdk`.
- **`colors($theme)` is removed.** The pages' `--jc-*` colours now follow layout's `--juice-color-*` tokens, so they take the
  accent and mode the viewer picks. A host that included `observability.colors(...)` drops the include; to change one colour,
  set its `--jc-*` property (they sit under `:where(:root)`, so any rule of the host's wins). The line charts follow
  `--juice-color-chart-1` to `-5`.
- **The default accent is indigo**, layout 3's default, where the 2.0 Console was teal. A host picks another with layout's
  `defaultPalette` (`teal`, `violet`).
- **Module pages** (Pro, Agent) written with `class="jc-card"`, `class="jc-table"` or `jc-grid-2/3` keep a fallback style in
  2.1. It is removed in 2.2: move them to `[juiceCard]`, `[juiceTable]` and `<juice-grid>`.

## Host steps

1. **Packages:** `@juice-js/layout`, `core`, `ui`, `icons` and `design-tokens` (3.0.0-alpha.34 or later), `lucide`,
   `@angular/cdk` (a layout 3 peer), and the fonts layout's tokens name, `@fontsource-variable/inter` and
   `@fontsource-variable/jetbrains-mono`.
2. **Global styles**, in place of `layout.theme()` and the Material theme:
   ```scss
   @use '@juice-js/layout';
   @use '@fontsource-variable/inter';
   @use '@fontsource-variable/jetbrains-mono';
   @use '@juice-js/observability';
   ```
3. **A host that also mounts `@juice-js/notifications-admin`** keeps `@angular/material` (its pages still use it) and bridges
   Material to the tokens:
   ```scss
   @use '@juice-js/design-tokens' as tokens;
   @include tokens.material-bridge($density: -2);
   ```
4. **Icons:** `provideJuiceObservability()` registers layout's Material icon names (`MATERIAL_ICON_ALIASES`), so the menu entries
   of the pages and modules draw their icons. A host's own menu entries with other names register them with `provideJuiceIcons`.

## Deprecated

- `seriesColors()` and `onThemeChange()` (`@juice-js/observability`) are kept in 2.1 and removed in 2.2. Use
  `chartTheme(element).series` from `@juice-js/ui`, and an effect on `ThemeService.resolved()` and `accent()` from
  `@juice-js/ui/theme`, as the pages now do.

## Changed

- **Baseline rules:** a rule can alert when a value leaves what is normal for its service or host, learned in the platform (median and MAD, optional weekly
  seasonality). New `baselines` worker, `GET .../baselines` and a `baseline` summary on the rule list; see [baselines](baselines.md).
- **Trace view with more than five services:** the five busiest services keep a chart colour; the rest share a muted
  "Other" colour. Each service's name is always shown as text, so no service is told apart by colour alone.
- **`PUT /rules/{key}` keeps a rule's threshold source when the body leaves it out.** A body without `thresholdSource`
  keeps the stored one, so a save from an older Console no longer switches a rule to fixed thresholds. An explicit
  `"thresholdSource": null` switches to fixed. No other field merges, and `If-Match` is checked as before.

## Fixed

- **Bearer tokens and JWTs in telemetry values are masked.** The Collector already deleted credential-like attribute keys; a token
  logged under an ordinary key (`auth`) or inside a log message was still stored. It now masks `Bearer <token>` and JWT shapes in
  every attribute value and the log body (W-67, #265). Rows stored before the upgrade are not rewritten: purge them if an app
  logged tokens (see Upgrade steps).

- **A rule save from a stale read is refused under concurrency.** Two `PUT /rules/{key}` with the same `If-Match` racing each
  other could both pass the check, and the second save silently overwrote the first. The check now runs again under the rule's
  row lock, so the loser gets 412. An identical repeated save changes nothing.
- **A failed platform command no longer leaves its transaction open.** When a command whose handler began the transaction failed,
  the transaction stayed open, and the next command in the same scope never committed. It is now rolled back (Juice#147).
- **Console UX fixes** from the 2.0 audit:
  - focus moves into an inline confirm and back (#200);
  - the trace waterfall and the log table work at 390 px, with larger tap targets (#201);
  - the Services and Resources filter is a Juice UI field (#220);
  - counts use the right noun (#221);
  - a bare 503 reads as unavailable, and only a 429 as rate limiting (#222);
  - a slow telemetry read says so after 5 s (#223);
  - one log severity vocabulary, whatever sent the log (#224);
  - a first-run empty state on Services, and a `docker run` sample in the quickstart (#225);
  - the scrape-target alert is explained (#226);
  - the quickstart sample service sends logs (#227);
  - an incident's Mark resolved and Reopen wait for a comment, and say so, instead of failing with 400; a read-only rule's View focuses Close (#274).

## Upgrade steps

1. **Database:** two migrations. `Phase3aAssessments` adds the `assessments` table, and `RuleBaselines` adds
   `rule_baseline_cursors`, `rule_baseline_samples` and `rule_baselines`, each keyed by tenant. With `Database:Migrate` on (the
   default), the API applies them on start. A site that migrates outside the app applies them before it starts 2.1. Nothing existing
   changes.
2. **Settings:** new and optional, with defaults: `Baselines:Enabled` (true), `Baselines:Interval` (1 h),
   `Baselines:WindowsPerPass` (2000), `Baselines:MaxRules` (100) and `Platform:TimeZone` (UTC); see [baselines](baselines.md). None
   are renamed or removed.
3. **The rename** changes visible text only (see [renamed](#renamed)). Nothing a deployment configures changes.
4. **Hosts of the Console library:** follow [host steps](#host-steps). The Console image needs no step of its own.
5. **Collector:** use this release's `collector/config.yaml`; its redaction masks token values (W-67). A site whose apps logged
   tokens before can find and delete those rows in ClickHouse, for example
   `ALTER TABLE otel.otel_logs DELETE WHERE match(Body, 'eyJ[A-Za-z0-9_-]+\\.eyJ') OR arrayExists(v -> match(v, '(?i)bearer\\s+\\S{8,}|eyJ[A-Za-z0-9_-]+\\.eyJ'), mapValues(LogAttributes))`.

## 2.1 adoption order

1. **Juice UI:** the layout 3 alphas (3.0.0-alpha.34 or later).
2. **Notifications:** `@juice-js/notifications` 3.x and `@juice-js/notifications-admin` 0.5.0, whose peers accept layout and
   core `^2.5.0 || ^3.0.0-alpha.0`.
3. **Core:** the Console and `@juice-js/observability` 2.1 (this release). The core Console pins notifications-admin 0.5.0, which
   brings, on the Alert notifications pages (the multi-tenant pages as before; one workspace without the tenant is 2.2):
   - an action your role doesn't allow is shown disabled, with one visible line saying the role it needs, instead of hidden;
   - New channel asks for the provider first, shows its settings as fields and adds the first target in the same form; "Route alerts
     to it" opens New route for that target;
   - keyboard and small screens: an inline form focuses its first field and returns focus when it closes; table scroll boxes are
     focusable; the Types column no longer wraps at 390 px.
4. **The Pro and Agent hosts:** their consoles move to layout 3 and `@juice-js/observability` 2.1, and their pages to the Juice UI
   directives before 2.2. Neither includes `colors()`.
