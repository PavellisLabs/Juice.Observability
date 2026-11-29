import { Silence } from './models';

/** The rule behind every integration instance's alert (the platform's own, one per deployment). */
export const INTEGRATION_HEALTH_RULE = 'integration-health';

/** What a silence returns once it can name subject keys (H1, W-30); `models.ts` is not changed, so the field comes in by intersection. */
export type SilenceWithSubjects = Silence & { subjectKeys?: string[] };

/** The alert subject key of an integration instance: `integration:` and its id as 32 lowercase hex digits (dashes dropped, so either form of the id works). */
export function integrationSubjectKey(instanceId: string): string {
  return `integration:${instanceId.replace(/-/g, '').toLowerCase()}`;
}

/** The silences page's query for "Silence this instance": the integration health rule and the one instance's key. */
export function silenceInstanceQuery(instanceId: string): { rule: string; subject: string } {
  return { rule: INTEGRATION_HEALTH_RULE, subject: integrationSubjectKey(instanceId) };
}

/** Subject keys as typed: one per comma, space or line, empties dropped, each once. The server checks the format. */
export function parseSubjectKeys(text: string): string[] {
  return [...new Set(text.split(/[\s,]+/).filter(Boolean))];
}

/** A silence's subject keys, `[]` for one made before they existed. */
export function subjectKeysOf(silence: SilenceWithSubjects): string[] {
  return silence.subjectKeys ?? [];
}
