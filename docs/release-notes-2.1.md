# Pavellis Observability 2.1: release notes (draft)

2.1 moves the Console onto juice-layout 3, the Juice UI platform, and adds baseline rules to the core (see Changed). Apart from those
and the rename below, the API and the server are unchanged; this page is about `@juice-js/observability`, the Console pages' library, and the apps
that host it.

## Renamed

- **Juice Observability is now Pavellis Observability.** The name changes in the visible text only: the page titles, the shell
  brand, the core module's display name, the embedded notification application's name (renamed in place on start, by its key),
  the quickstart realm's names, and the docs. Package ids, namespaces, image names, environment variables, metric and log names,
  and every setting a deployment configures are unchanged.

## Breaking for hosts

- **juice-layout 3 required.** `@juice-js/observability` 2.1 peers `@juice-js/core`, `layout`, `ui` and `icons` at
  `^3.0.0-alpha.32` and `lucide` at `^1.0.0`. A host on layout 2.5 stays on `@juice-js/observability` 2.0.x until it moves.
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

1. **Packages:** `@juice-js/layout`, `core`, `ui`, `icons` and `design-tokens` (3.0.0-alpha.32 or later), `lucide`,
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

## 2.1 adoption order

1. **Juice UI:** the layout 3 alphas (3.0.0-alpha.32 or later).
2. **Notifications:** `@juice-js/notifications` 3.x and `@juice-js/notifications-admin` 0.3.0, whose peers accept layout and
   core `^2.5.0 || ^3.0.0-alpha.0`.
3. **Core:** the Console and `@juice-js/observability` 2.1 (this release). The core Console pins notifications-admin 0.3.0.
4. **The Pro and Agent hosts:** their consoles move to layout 3 and `@juice-js/observability` 2.1, and their pages to the Juice UI
   directives before 2.2. Neither includes `colors()`.
