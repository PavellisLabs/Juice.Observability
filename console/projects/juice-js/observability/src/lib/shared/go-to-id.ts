import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { JuiceGoTo } from '@juice-js/layout';
import { firstValueFrom } from 'rxjs';
import { ApiService } from '../core/api.service';
import { ContextService } from '../core/context.service';
import { ObservabilityLinks } from '../core/options';

/**
 * Go to a trace, span or service by its ID or name: the shell's go-to lookup (JUICE_GO_TO, registered by provideJuiceObservability), in its top bar and
 * page switcher on every page. The first hit opens.
 */
export function goToId(): JuiceGoTo {
  const api = inject(ApiService);
  const router = inject(Router);
  const ctx = inject(ContextService);
  const links = inject(ObservabilityLinks);
  return {
    placeholder: 'Go to ID…',
    resolve: async query => {
      const hit = (await firstValueFrom(api.search(query))).items[0];
      if (!hit) return null;
      return hit.kind === 'service'
        ? router.createUrlTree(links.to('services', hit.id), { queryParams: ctx.keep() })
        : router.createUrlTree(links.to('traces', hit.traceId), { queryParams: ctx.keep(hit.kind === 'span' ? { span: hit.id } : {}) });
    },
  };
}
