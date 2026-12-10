import { DOCUMENT } from '@angular/common';
import { inject } from '@angular/core';
import { EMPTY, Observable, distinctUntilChanged, fromEvent, map, startWith, switchMap, timer } from 'rxjs';

/**
 * Ticks at once and then every `ms` while the tab is visible; none while it is hidden, and one at once when it is shown
 * again. In an injection context.
 */
export function visibleTicks(ms: number): Observable<number> {
  const document = inject(DOCUMENT);
  return fromEvent(document, 'visibilitychange').pipe(
    startWith(null),
    map(() => document.visibilityState !== 'hidden'),
    distinctUntilChanged(),
    switchMap(visible => (visible ? timer(0, ms) : EMPTY)));
}
