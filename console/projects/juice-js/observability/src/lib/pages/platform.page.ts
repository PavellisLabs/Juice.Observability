import { ChangeDetectionStrategy, Component, inject, viewChild } from '@angular/core';
import { PageHeader } from '@juice-js/layout';
import { PlatformPanel } from '../shared/platform-panel';
import { ConsoleRoles } from '../shared/roles';

/**
 * Admin › Platform: this deployment's workers, ingestion, ClickHouse and disk, for operators. A viewer gets the role it needs and no request; the
 * API's `platform.operate` stays the enforcement point, so a role taken away since sign-in (403) shows the same text.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [PageHeader, PlatformPanel],
  template: `
    <jc-page-header title="Platform" subtitle="Workers, ingestion, ClickHouse and disk of this deployment" />
    @if (roles.has('operator')) { <jc-platform-panel /> }
    <!-- Not jc-needs-role: it shows nothing to a token that has the role, and a 403 means the API disagrees with the token. -->
    @if (!roles.has('operator') || panel()?.refused()) { <p class="jc-needs-role" data-testid="needs-role">{{ roles.reason('operator') }}</p> }`,
})
export class PlatformPage {
  protected readonly roles = inject(ConsoleRoles);
  protected readonly panel = viewChild(PlatformPanel);
}
