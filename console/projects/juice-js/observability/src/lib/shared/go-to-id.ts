import { ChangeDetectionStrategy, Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { JuiceIcon } from '@juice-js/icons';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ObservabilityLinks } from '../core/options';

/**
 * Go to a trace, span or service by its ID or name, from the shell's top bar on every page (page composition, owner 8 Dec).
 * Registered as a layout toolbar item by provideJuiceObservability. The first hit opens; with none, it says so under the field.
 */
@Component({
  selector: 'jc-go-to-id',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule, JuiceIcon],
  template: `
    <form class="jc-lookup" role="search" aria-label="Go to an ID" (ngSubmit)="lookup()">
      <juice-icon name="search" aria-hidden="true" />
      <input name="q" [(ngModel)]="query" (ngModelChange)="message.set('')" placeholder="Go to ID…"
        aria-label="Go to a trace, span or service by ID or name" aria-describedby="jc-go-to-id-message">
      <p class="jc-lookup-message" id="jc-go-to-id-message" role="status">{{ message() }}</p>
    </form>`,
})
export class GoToId {
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly ctx = inject(ContextService);
  private readonly links = inject(ObservabilityLinks);
  protected query = '';
  protected readonly message = signal('');

  lookup() {
    const q = this.query.trim();
    if (!q) return;
    this.message.set('Searching…');
    this.api.search(q).subscribe({
      next: page => {
        const hit = page.items[0];
        if (!hit) { this.message.set(`Nothing found for "${q}".`); return; }
        this.message.set(page.items.length > 1 ? `${page.items.length} matches; showing the first.` : '');
        const extra = hit.kind === 'span' ? { span: hit.id } : {};
        void (hit.kind === 'service'
          ? this.router.navigate(this.links.to('services', hit.id), { queryParams: this.ctx.keep() })
          : this.router.navigate(this.links.to('traces', hit.traceId), { queryParams: this.ctx.keep(extra) }));
      },
      error: () => this.message.set('Search failed.'),
    });
  }
}
