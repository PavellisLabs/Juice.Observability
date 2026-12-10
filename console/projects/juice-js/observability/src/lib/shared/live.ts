import { DOCUMENT } from '@angular/common';
import { DestroyRef, Injectable, Signal, computed, inject, linkedSignal, signal } from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { EMPTY, Observable, catchError, distinctUntilChanged, filter, fromEvent, map, of, share, skip, startWith, switchMap, tap, timer } from 'rxjs';
import { ContextService } from '../core/context.service';

/** How often a live page reads again: the evaluator decides every 30 s, so a change shows within half of that. */
export const LIVE_REFRESH_MS = 15_000;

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

/**
 * A page that keeps itself current, provided by the page for the parts inside it. It ticks every 15 s while the tab is
 * visible and the time range is relative: a fixed range has nothing new to show. A read joins with `apiResource`'s
 * `live` option; a failed refresh keeps the last answer and sets `failure`, which the page shows.
 */
@Injectable()
export class LiveRefresh {
  private readonly ctx = inject(ContextService);
  readonly on = computed(() => !this.ctx.absolute());
  // The first tick is the page's own read.
  readonly ticks = visibleTicks(LIVE_REFRESH_MS).pipe(skip(1), filter(() => this.on()), share());
  // Per read: one read's success doesn't clear another's failure.
  private readonly failed = signal(new Map<object, unknown>());
  /** Why the latest refresh of some read failed, until that read succeeds again. */
  readonly failure = computed(() => this.failed().values().next().value);

  /** `owner`'s read that, when `last` is on screen (a refresh), keeps it on failure instead of failing. */
  keep<T>(owner: object, read: Observable<T>, last: T | undefined): Observable<T> {
    if (last === undefined) return read;
    return read.pipe(
      tap(() => this.settle(owner)),
      catchError(e => { this.settle(owner, e); return of(last); }));
  }

  /** Records how `owner`'s latest refresh ended: failed with `error`, or (without one) fine. */
  settle(owner: object, error?: unknown) {
    const next = new Map(this.failed());
    if (error === undefined) next.delete(owner); else next.set(owner, error);
    this.failed.set(next);
  }
}

/**
 * On each live tick, how many items the same search now finds newer than the newest on screen. A list the reader is in
 * stays put and offers them instead; an empty one just reloads, unless `reload` is null (a card above the tabs: offered too).
 * In an injection context.
 */
export function newOnTicks<T>(live: LiveRefresh | null, shown: Signal<T[]>, at: (item: T) => string,
  search: () => Observable<T[]>, reload: (() => void) | null): Signal<number> {
  const count = linkedSignal({ source: shown, computation: () => 0 });
  if (!live) return count;
  inject(DestroyRef).onDestroy(() => live.settle(count));
  live.ticks.pipe(
    switchMap(() => {
      if (!shown().length && reload) { reload(); return EMPTY; }
      return search().pipe(catchError(e => { live.settle(count, e); return EMPTY; }));
    }),
    takeUntilDestroyed(inject(DestroyRef)),
  ).subscribe(items => {
    live.settle(count);
    const newest = Math.max(...shown().map(i => Date.parse(at(i))));
    count.set(items.filter(i => Date.parse(at(i)) > newest).length);
  });
  return count;
}
