import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { PageHeader } from '@juice-js/layout';
import { PlatformPanel } from '../shared/platform-panel';
import { ConsoleRoles, NeedsRole } from '../shared/roles';

/**
 * Admin › Platform: this deployment's workers, ingestion, ClickHouse and disk, for operators. A viewer gets the role it needs and no request; the
 * API's `platform.operate` stays the enforcement point, so a role taken away since sign-in (403) shows the same text.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PageHeader, PlatformPanel, NeedsRole],
  template: `
    <jc-page-header title="Platform" subtitle="Workers, ingestion, ClickHouse and disk of this deployment" />
    @if (roles.has('operator')) {
      <jc-platform-panel #panel />
      @if (panel.refused()) { <p class="jc-needs-role" data-testid="needs-role">{{ roles.reason('operator') }}</p> }
    } @else {
      <jc-needs-role role="operator" id="platform-needs-role" />
    }`,
})
export class PlatformPage {
  protected readonly roles = inject(ConsoleRoles);
}
