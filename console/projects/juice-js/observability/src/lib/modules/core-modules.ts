import { ConsoleSlot, ObservabilityConsoleModule } from './console-module';
import { pagesOf } from './core-pages';

/**
 * The platform's own modules as Console libraries: `core` (the investigation pages, alerts and rules) and `integrations`. They live in this
 * package (decision 1), so a feature that moves to its own package (M4) takes its module with it. The go-to shortcuts are the ones the
 * Console always had.
 */
const ASSESSMENTS: ConsoleSlot = { key: 'assessments', order: 900, capability: 'core.assessments', component: () => import('./assessment-slot').then(m => m.AssessmentSlot) };

export const CORE_CONSOLE_MODULE: ObservabilityConsoleModule = {
  name: 'core',
  routes: pagesOf('core'),
  serviceSections: [ASSESSMENTS],
  alertSections: [ASSESSMENTS],
  incidentSections: [ASSESSMENTS],
  menuExtras: {
    overview: { shortcut: 'g o' }, services: { shortcut: 'g s' }, traces: { shortcut: 'g t' }, logs: { shortcut: 'g l' },
    metrics: { shortcut: 'g m' }, alerts: { shortcut: 'g a' }, incidents: { shortcut: 'g i' },
  },
};

export const INTEGRATIONS_CONSOLE_MODULE: ObservabilityConsoleModule = { name: 'integrations', routes: pagesOf('integrations') };

/** The Browser area (RUM): its menu entry and routes show only when the server lists the `rum` module. */
export const RUM_CONSOLE_MODULE: ObservabilityConsoleModule = { name: 'rum', routes: pagesOf('rum') };

/** The libraries of the core's own modules, in the order the server lists them. A distribution's Console build adds its own after these. */
export const CORE_CONSOLE_MODULES: readonly ObservabilityConsoleModule[] = [CORE_CONSOLE_MODULE, INTEGRATIONS_CONSOLE_MODULE, RUM_CONSOLE_MODULE];
