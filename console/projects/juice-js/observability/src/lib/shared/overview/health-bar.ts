import { ChangeDetectionStrategy, Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ContextService } from '../../core/context.service';
import { Health, HealthState } from '../../core/models';
import { LinkPipe } from '../../core/options';

const STATES: readonly HealthState[] = ['Healthy', 'Degraded', 'Unhealthy', 'Critical', 'Offline', 'Unknown'];

/** The services by health state as one bar, each state's share a link to its list (environment kept); a state with none isn't drawn. */
@Component({
  selector: 'jc-health-bar',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink, LinkPipe],
  styles: `
    .jc-hbar { display: flex; height: 12px; border-radius: var(--jc-radius-pill); overflow: hidden; gap: 2px; }
    .jc-hbar-seg { min-width: 6px; background: currentColor; }
    .jc-hbar-legend { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 6px 16px; margin: 10px 0 0; padding: 0; list-style: none; font-size: var(--jc-font-sm); }
    .jc-hbar-legend strong { font-size: var(--jc-font-md); }`,
  template: `
    <div class="jc-hbar">
      @for (s of segments(); track s.state) {
        <a class="jc-hbar-seg" [class]="'jc-health-' + s.state.toLowerCase()" [style.flex-grow]="s.count" [attr.data-state]="s.state"
          [attr.aria-label]="s.count + ' ' + s.word" [attr.title]="s.count + ' ' + s.word"
          [routerLink]="['services'] | jcLink" [queryParams]="ctx.keep({ state: s.state })"></a>
      }
    </div>
    <ul class="jc-hbar-legend" aria-hidden="true">
      @for (s of segments(); track s.state) { <li><strong>{{ s.count }}</strong><span class="jc-muted"> {{ s.word }}</span></li> }
    </ul>`,
})
export class HealthBar {
  protected readonly ctx = inject(ContextService);
  readonly health = input.required<readonly Health[]>();
  protected readonly segments = computed(() => STATES
    .map(state => ({ state, word: state.toLowerCase(), count: this.health().filter(h => h.state === state).length }))
    .filter(s => s.count));
}
