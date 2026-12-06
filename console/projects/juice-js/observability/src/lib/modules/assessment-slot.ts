import { ChangeDetectionStrategy, Component, computed, inject, input, signal } from '@angular/core';
import { catchError, of } from 'rxjs';
import { ApiService } from '../core/api.service';
import { AssessmentDto } from '../core/models';
import { OBSERVABILITY_CAN_OPERATE } from '../core/options';
import { AssessmentView } from '../shared/assessment-view';
import { apiResource } from '../shared/resource';

/**
 * The assessments of the alert, service or incident a page shows (core 2.1). A slot of the core, gated on the `core.assessments` capability: it is created
 * only when the server has a producer, so a deployment without one makes no assessment request. Nothing shows when there are none.
 */
@Component({
  selector: 'jc-assessment-slot',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [AssessmentView],
  template: `
    @for (a of list(); track a.id) {
      <jc-assessment-view [assessment]="a" [canConfirm]="canOperate()" (confirm)="confirm(a, $event)" />
    }
    @if (notice()) { <p class="jc-muted" role="status" data-testid="assessment-notice">{{ notice() }}</p> }`,
})
export class AssessmentSlot {
  private readonly api = inject(ApiService);
  protected readonly canOperate = inject(OBSERVABILITY_CAN_OPERATE);

  // The inputs a page gives every slot of its kind: one of the three ids, and the context.
  readonly alertId = input<string | null>();
  readonly serviceId = input<string | null>();
  readonly incidentId = input<string | null>();
  readonly environment = input<string>();
  readonly range = input<string>();

  private readonly subject = computed(() => {
    const [target, id] = this.alertId() ? ['alert', this.alertId()] : this.incidentId() ? ['incident', this.incidentId()] : ['service', this.serviceId()];
    return id ? { target: target!, id } : null;
  });
  private readonly response = apiResource({
    params: () => this.subject(),
    stream: ({ params }) => (params ? this.api.assessments(params.target, params.id).pipe(catchError(() => of(null))) : of(null)),
  });
  protected readonly list = computed(() => this.response.value()?.items ?? []);
  protected readonly notice = signal('');

  /** Sends the version it read; when the assessment changed since (412) or the call fails, it reads the list again and says so. */
  protected confirm(assessment: AssessmentDto, index: number) {
    this.notice.set('');
    this.api.confirmClaim(assessment.id, index, assessment.version).subscribe({
      next: () => this.response.reload(),
      error: (e: { status?: number }) => {
        this.notice.set(e.status === 412 ? 'This assessment changed. It was reloaded: confirm again if it still applies.' : 'The claim could not be confirmed.');
        this.response.reload();
      },
    });
  }
}
