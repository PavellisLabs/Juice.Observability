import { ChangeDetectionStrategy, Component, inject } from '@angular/core';
import { Router } from '@angular/router';
import { LoadError } from '../shared/load-error';
import { InstalledModules } from './installed-modules';

/**
 * What a module page shows when the list of installed modules couldn't be read: not "Not found" (the page may well exist), but the shared
 * "Couldn't load … Retry". Retry asks for the list again and, once it is asked, opens the same address again.
 */
@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [LoadError],
  template: `<jc-load-error what="this page" detail="The list of installed modules couldn't be read just now." (retry)="retry()" />`,
})
export class ModulesUnavailablePage {
  private readonly modules = inject(InstalledModules);
  private readonly router = inject(Router);
  protected async retry() {
    await this.modules.retry();
    // Failed again: this page stays, and the same-address navigation (whose guard would ask once more) is not made.
    if (this.modules.state() !== 'loaded') return;
    await this.router.navigateByUrl(this.router.url, { onSameUrlNavigation: 'reload' });
  }
}
