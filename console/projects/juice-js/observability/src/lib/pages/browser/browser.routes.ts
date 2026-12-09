import { ChangeDetectionStrategy, Component } from '@angular/core';
import { Routes } from '@angular/router';
import { ContextBar } from '../../shared/ui';

@Component({
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [ContextBar],
  template: `
    <jc-context-bar><h1>Browser</h1></jc-context-bar>
    <p class="jc-muted" data-testid="browser-empty">Browser views arrive with RUM-4.</p>`,
})
export class BrowserPage { }

/** The Browser area's pages: RUM-4 replaces this one with the views of `browser/:view/:id`. */
export const BROWSER_ROUTES: Routes = [{ path: '**', title: 'Browser · Pavellis Observability', component: BrowserPage }];
export default BROWSER_ROUTES;
