import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, switchMap, take } from 'rxjs';
import { ApiService } from './api.service';
import { IncidentDetail, IncidentSummary } from './models';
import { OBSERVABILITY_OPTIONS } from './options';

/**
 * Incident assignment (hardening H1): its own client over the caller's tenant, and intersection types over the incident models, so ApiService and the
 * models stay as they are. Everything here is shown as text; a name is never HTML.
 */
export interface IncidentAssignee { subject: string; name: string; }

export type AssignedIncident = IncidentSummary & { assignee?: IncidentAssignee | null; assignedAt?: string | null };
export type AssignedIncidentDetail = Omit<IncidentDetail, 'incident'> & { incident: AssignedIncident };

/** The assignee value that means the caller: the Console never reads its own token, the API resolves it. */
export const ASSIGN_TO_ME = 'me';
/** The assignee value that means nobody (the form's "Unassigned"). */
export const UNASSIGNED = '';

export interface AssigneeChoice { value: string; label: string; }

/**
 * What the assignee picker offers: unassigned, "Assign to me" (always, with no directory), the people the API listed, and the current assignee if the
 * list doesn't hold them (a person not seen lately still shows as who it is assigned to).
 */
export function assigneeChoices(people: readonly IncidentAssignee[], current: IncidentAssignee | null | undefined): AssigneeChoice[] {
  const choices: AssigneeChoice[] = [{ value: UNASSIGNED, label: 'Unassigned' }, { value: ASSIGN_TO_ME, label: 'Assign to me' }];
  for (const person of people) {
    choices.push({ value: person.subject, label: person.name });
  }
  if (current && !people.some(p => p.subject === current.subject)) {
    choices.push({ value: current.subject, label: current.name });
  }
  return choices;
}

/** The body of the assignment request for a picker value: null unassigns. */
export function assignBody(choice: string): { subject: string | null } { return { subject: choice === UNASSIGNED ? null : choice }; }

/** The "Assignee" column: the name, or a dash. */
export function assigneeLabel(incident: AssignedIncident): string { return incident.assignee?.name ?? '—'; }

/** The list's "Mine" filter as a query: `assignee=me`, or none for all. */
export function assigneeQuery(mine: boolean): { assignee?: string } { return mine ? { assignee: ASSIGN_TO_ME } : {}; }

/** Whether a Timeline entry is an incident's (the timeline model's `type` names only the older kinds, and the model stays as it is). */
export function isIncidentEntry(entry: { type: string }): boolean { return entry.type === 'incident'; }

@Injectable({ providedIn: 'root' })
export class IncidentAssignmentApi {
  private readonly http = inject(HttpClient);
  private readonly tenant = inject(ApiService).tenant$;
  private readonly base = `${inject(OBSERVABILITY_OPTIONS).apiBase}/api/v1`;

  private url(tenantId: string, path: string) { return `${this.base}/tenants/${tenantId}/incidents${path}`; }

  /** The people an incident can be assigned to (operators and admins only; others are refused 403). */
  assignees(): Observable<IncidentAssignee[]> {
    return this.tenant.pipe(switchMap(t => this.http.get<IncidentAssignee[]>(this.url(t.id, '/assignees'))));
  }

  /** `subject`: a person's subject, `me`, or null to unassign. */
  assign(incidentId: string, subject: string | null): Observable<AssignedIncident> {
    return this.tenant.pipe(take(1), switchMap(t => this.http.put<AssignedIncident>(this.url(t.id, `/${incidentId}/assignee`), { subject })));
  }
}
