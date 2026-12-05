# Pavellis Observability 2.1: release notes (draft)

2.1 moves the Console onto juice-layout 3, the Juice UI platform. The API and the server are unchanged; this page is about
`@juice-js/observability`, the Console pages' library, and the apps that host it.

## Breaking for hosts

- **juice-layout 3 required.** `@juice-js/observability` 2.1 peers `@juice-js/core`, `layout`, `ui` and `icons` at `^3.0.0-alpha.0`
  and `lucide` at `^1.0.0`. A host on layout 2.5 stays on `@juice-js/observability` 2.0.x until it moves.
- **No Angular Material.** The pages use the juice-ui parts (buttons, fields, selects, tables, tabs, paginators, progress,
  icons). The library no longer peers `@angular/material` or `@angular/cdk`.
- **`colors($theme)` is removed.** The pages' `--jc-*` colours now follow layout's `--juice-color-*` tokens, so they take the
  accent and mode the viewer picks. A host that included `observability.colors(...)` drops the include; to change one colour,
  set its `--jc-*` property (they sit under `:where(:root)`, so any rule of the host's wins).
- **Global styles:** `@use '@juice-js/layout';` before `@use '@juice-js/observability';`, in place of `layout.theme()` and the
  Material theme.

## Changed

- **Trace view with more than five services:** the five busiest services keep a chart colour; the rest share a muted
  "Other" colour. Each service's name is always shown as text, so no service is told apart by colour alone.

## 2.1 adoption order

1. **Core** (this release): the Console and `@juice-js/observability` 2.1.
2. **The Pro and Agent hosts**: their consoles move to layout 3 and `@juice-js/observability` 2.1. Neither includes `colors()`.
3. **notifications-admin 0.3**: a peers-only change (`^2.5.0 || ^3.0.0-alpha.0` for layout and core). Until then, the core
   Console installs 0.2 with an npm override, and its pages still bring Angular Material.
