import { ChangeDetectionStrategy, Component, input } from '@angular/core';
import { RouterLink } from '@angular/router';

/** One step of a page's way back: its name and, if it is a link, where it goes. */
export interface PageCrumb { label: string; link?: readonly unknown[] | string }

/**
 * The header of a page that isn't about one environment or time range (a module's page, the notification pages): the way back, the title as the
 * page's h1, a line under it, and the page's actions on the right (project them in). It looks like the context bar without its two selectors.
 */
@Component({
  selector: 'jc-page-header',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [RouterLink],
  host: { '[attr.title]': 'null' },   // the input is named like the HTML attribute: a static title="…" must not stay on the host as a native tooltip
  template: `<header class="jc-page-header">
    @for (c of crumbs(); track $index) {
      @if (c.link) { <a class="jc-crumb" [routerLink]="$any(c.link)">{{ c.label }}</a> } @else { <span class="jc-crumb">{{ c.label }}</span> }
      <span class="jc-crumb-sep" aria-hidden="true">›</span>
    }
    <h1 class="jc-page-title">{{ title() }}</h1>
    @if (subtitle()) { <span class="jc-muted jc-page-subtitle">{{ subtitle() }}</span> }
    <span class="jc-spacer"></span>
    <ng-content />
  </header>`,
})
export class PageHeader {
  readonly title = input.required<string>();
  readonly subtitle = input<string | null>(null);
  readonly crumbs = input<readonly PageCrumb[]>([]);
}
