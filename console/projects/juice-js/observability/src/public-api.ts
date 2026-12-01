/*
 * @juice-js/observability: the Juice Console pages (services, traces, topology, logs, metrics, resources, alerts,
 * rules) for an Angular app built on juice-layout.
 */
export * from './lib/core/options';
export * from './lib/core/models';
export * from './lib/core/api.service';
export * from './lib/core/context.service';
export * from './lib/observability.routes';
// What a module's Console library builds its pages from (core 2.0 M4): the API resource wrapper, the problem text, the context bar and the link pipe
// (LinkPipe and ContextService are exported above with the core options and context service).
export { apiResource, type ApiResource } from './lib/shared/resource';
export { problemText } from './lib/shared/telemetry';
export { ContextBar } from './lib/shared/ui';
export { LoadError } from './lib/shared/load-error';
// What the pages that move to their own libraries (core 2.0 M5: correlation, capacity, escalation and agents) build on: the badges and tables, the
// charts and their theme, the formatting pipes, the cursor and screen paging, and the form-error helpers.
export { HealthBadge, ConfidenceBadge, KeyValueTable, Chart, withGaps, type ChartSeries } from './lib/shared/ui';
export { AgoPipe, DurationPipe, PercentPipe, ReasonPipe, copyText, formatAgo, formatBytes, formatDuration, formatPercent, preciseTime } from './lib/shared/format';
export { cursorList, screenPages, type CursorPage } from './lib/shared/paging';
export { themeColor, seriesColors, onThemeChange, resolveColor } from './lib/shared/theme';
export { AGENT_REQUEST_FIELDS, RULE_FIELDS, SILENCE_FIELDS, FieldError, FormMarks, ruleFieldErrors, type FieldMap } from './lib/shared/form-errors';
// Console modules (core 2.0 M3): the libraries of a build, the routes and menu they make, the slots they fill.
export * from './lib/modules/console-module';
export { CORE_CONSOLE_MODULE, INTEGRATIONS_CONSOLE_MODULE, CORE_CONSOLE_MODULES } from './lib/modules/core-modules';
export { InstalledModules, BUILTIN_MODULES, FALLBACK_MODULES, OBSERVABILITY_MODULES, OBSERVABILITY_MODULES_OPTIONS, type ObservabilityModulesOptions } from './lib/modules/installed-modules';
export { composeModules, firstSegment, type ComposedModules } from './lib/modules/module-compose';
export { menusFromManifests, ModuleMenuService, type ModuleMenuInput } from './lib/modules/module-menu';
export { ModuleSlots } from './lib/modules/module-slots';
export { ModuleMenuBadges } from './lib/modules/module-badges';
export { installed, observabilityModuleRoutes, provideObservabilityModules } from './lib/modules/module-routes';
export { EvidenceSections, clampWindow, evidenceLink, routeMatches } from './lib/shared/evidence-sections';
// UX1 shared kit: times with their zone, values with their unit, roles with a stated reason, an in-place confirm. Add-only: nothing above changes.
//   formatTime(iso, precision?, timeZone?) "Nov 30, 20:50 GMT+7"; jcTime pipe; <jc-time [at] [mode]="absolute|relative" [precision]>
//   templateUnit(template, metricUnit?), formatValue(v, unit), formatSpan(timeSpan); jcValue pipe
//   ConsoleRoles.has(role) / .reason(role); <jc-needs-role [role] [id]>: a disabled button gets aria-describedby = that id
//   <jc-confirm [label] [question] [confirmLabel] [keepLabel] [busy] [disabled] [describedBy] [testid] (confirmed)>
export { TimePipe, TimeText, ValuePipe, formatTime, formatValue, formatSpan, templateUnit, type ValueUnit } from './lib/shared/format';
export { ConsoleRoles, NeedsRole, type ConsoleRole } from './lib/shared/roles';
export { InlineConfirm } from './lib/shared/confirm';
