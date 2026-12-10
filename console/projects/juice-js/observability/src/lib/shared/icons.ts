import { Provider } from '@angular/core';
import { JUICE_ICONS } from '@juice-js/icons';
import { Check, CircleAlert, Clock, Copy, Info, Layers, Minus, Search, TriangleAlert, X } from 'lucide';

/** The pages' icons under the Material names they had, on the components that draw them (whatever the host registers). */
export const OBSERVABILITY_ICON_PROVIDERS: Provider[] = [{
  provide: JUICE_ICONS,
  multi: true,
  useValue: { error: CircleAlert, schedule: Clock, warning: TriangleAlert, info: Info, remove: Minus, close: X, search: Search, layers: Layers, content_copy: Copy, check: Check },
}];
