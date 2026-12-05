import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import { OBSERVABILITY_ICON_PROVIDERS } from './icons';
import { JuiceIcon } from '@juice-js/icons';

const KNOWN = { critical: 'error', warning: 'warning', info: 'info' } as const;

/**
 * An alert's or incident's severity: one badge, one palette, on every page. Critical, Warning and Info have their own tone and icon (the icon is what
 * tells a *severity* Critical from a *health* Critical); anything else, and none, is the neutral tone and is shown as the text it is.
 */
@Component({
  selector: 'jc-severity',
  changeDetection: ChangeDetectionStrategy.OnPush,
  providers: OBSERVABILITY_ICON_PROVIDERS,
  imports: [JuiceIcon],
  template: `<span class="jc-badge jc-sev" [class]="'jc-sev-' + tone()"><juice-icon data-testid="sev-icon" [name]="icon()" [attr.data-icon]="icon()" />{{ text() }}</span>`,
})
export class SeverityBadge {
  readonly severity = input<string | null | undefined>();
  protected readonly text = computed(() => this.severity()?.trim() || 'No severity');
  private readonly known = computed((): keyof typeof KNOWN | null => {
    const key = (this.severity() ?? '').trim().toLowerCase();
    return Object.hasOwn(KNOWN, key) ? (key as keyof typeof KNOWN) : null;
  });
  protected readonly tone = computed(() => this.known() ?? 'none');
  protected readonly icon = computed(() => { const k = this.known(); return k ? KNOWN[k] : 'remove'; });
}
