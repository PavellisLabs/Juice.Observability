import { NgTemplateOutlet } from '@angular/common';
import { ChangeDetectionStrategy, Component, input, output } from '@angular/core';
import { MatButtonModule } from '@angular/material/button';
import { RouterLink } from '@angular/router';
import { AssessmentClaimDto, AssessmentDto, EvidenceRefDto } from '../core/models';
import { LinkPipe } from '../core/options';
import { TimeText } from './format';

const LABELS: Record<string, string> = {
  observed: 'Observed', statistical: 'Statistical', correlated: 'Correlated', hypothesis: 'Hypothesis', confirmed: 'Confirmed', recommended: 'Recommended',
};
/** The kinds a person can confirm: a conclusion the producer drew, never an observation or a recommendation. */
const CONFIRMABLE = new Set(['hypothesis', 'correlated', 'statistical']);
/** The refs that have a page of their own. */
const PAGES: Record<string, string> = { alert: 'alerts', incident: 'incidents' };

/**
 * One assessment: the finding, what it cites, its impact and confidence, what is only a hypothesis, what to do and how to check it. Every text is shown
 * as text. A hypothesis carries its label wherever it shows, and is never listed with the facts; a confirmed claim says who confirmed it.
 */
@Component({
  selector: 'jc-assessment-view',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [MatButtonModule, NgTemplateOutlet, RouterLink, LinkPipe, TimeText],
  template: `
    <section class="jc-card jc-assessment" [attr.aria-label]="'Assessment: ' + assessment().finding" data-testid="assessment">
      <h2 data-testid="assessment-finding">{{ assessment().finding }}</h2>
      <p class="jc-muted">
        {{ assessment().producer }} ({{ assessment().producerKind }}) · <jc-time [at]="assessment().at" precision="second" />
      </p>
      @if (assessment().impact) { <p data-testid="assessment-impact"><strong>Impact:</strong> {{ assessment().impact }}</p> }
      <p data-testid="assessment-confidence"><strong>Confidence:</strong> {{ assessment().confidenceLevel }}. <span class="jc-muted">{{ assessment().confidenceBasis }}</span></p>

      @if (facts().length) {
        <h3>Findings</h3>
        <ul class="jc-assessment-claims">
          @for (c of facts(); track $index) { <li><ng-container *ngTemplateOutlet="claim; context: { $implicit: c }" /></li> }
        </ul>
      }
      @if (hypotheses().length) {
        <h3 data-testid="assessment-hypotheses">Hypotheses</h3>
        <p class="jc-muted">Possible explanations, not established facts.</p>
        <ul class="jc-assessment-claims">
          @for (c of hypotheses(); track $index) { <li><ng-container *ngTemplateOutlet="claim; context: { $implicit: c }" /></li> }
        </ul>
      }
      @if (assessment().actions.length) {
        <h3>Actions</h3>
        <ul class="jc-assessment-claims" data-testid="assessment-actions">
          @for (c of assessment().actions; track $index) { <li><ng-container *ngTemplateOutlet="claim; context: { $implicit: c }" /></li> }
        </ul>
      }
      @if (assessment().verification.length) {
        <h3>Verification</h3>
        <ul data-testid="assessment-verification">
          @for (line of assessment().verification; track $index) { <li>{{ line }}</li> }
        </ul>
      }
    </section>

    <ng-template #claim let-c>
      <div class="jc-list-row">
        <span class="jc-badge" data-testid="claim-kind">{{ label(c) }}</span>
        <span data-testid="claim-text">{{ c.text }}</span>
        @if (c.confidence != null) { <span class="jc-muted">{{ percent(c.confidence) }}% sure</span> }
        @if (canConfirm() && confirmable(c)) {
          <button mat-stroked-button type="button" data-testid="claim-confirm" [attr.aria-label]="'Confirm: ' + c.text" (click)="confirm.emit(index(c))">Confirm</button>
        }
      </div>
      @if (c.gap) { <p class="jc-muted">Not known: {{ c.gap }}</p> }
      @if (c.evidence.length) {
        <p class="jc-muted" data-testid="claim-evidence">Evidence:
          @for (ref of c.evidence; track $index) {
            @if (page(ref); as p) { <a [routerLink]="p | jcLink">{{ ref.kind }} {{ short(ref) }}</a> } @else { <span>{{ ref.kind }} {{ short(ref) }}</span> }
          }
        </p>
      }
    </ng-template>`,
})
export class AssessmentView {
  readonly assessment = input.required<AssessmentDto>();
  /** Whether the user may confirm a claim (an operator). */
  readonly canConfirm = input(false);
  /** The index of the claim to confirm, in the list the API served. */
  readonly confirm = output<number>();

  protected facts() { return this.assessment().claims.filter(c => c.kind !== 'hypothesis'); }
  protected hypotheses() { return this.assessment().claims.filter(c => c.kind === 'hypothesis'); }
  protected index(c: AssessmentClaimDto) { return this.assessment().claims.indexOf(c); }
  protected label(c: AssessmentClaimDto) {
    const kind = LABELS[c.kind] ?? c.kind;
    return c.kind === 'confirmed' && c.confirmedBy ? `${kind} by ${c.confirmedBy}${c.from ? `, was ${c.from}` : ''}` : kind;
  }
  protected confirmable(c: AssessmentClaimDto) { return CONFIRMABLE.has(c.kind); }
  protected percent(confidence: number) { return Math.round(confidence * 100); }
  protected short(ref: EvidenceRefDto) { return ref.id.length > 12 ? `${ref.id.slice(0, 8)}…` : ref.id; }
  /** The route segments of a ref's own page, when it has one and the id is a plain id. */
  protected page(ref: EvidenceRefDto): string[] | null {
    const page = PAGES[ref.kind];
    return page && /^[0-9a-f-]{36}$/.test(ref.id) ? [page, ref.id] : null;
  }
}
