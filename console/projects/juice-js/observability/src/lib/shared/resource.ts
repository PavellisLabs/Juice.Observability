import { DestroyRef, ResourceRef, Signal, computed, inject, isSignal } from '@angular/core';
import { RxResourceOptions, rxResource, takeUntilDestroyed } from '@angular/core/rxjs-interop';
import type { LiveRefresh } from './live';

/** A resource whose `value()` is `undefined` while its request failed, instead of throwing. */
export type ApiResource<T> = Omit<ResourceRef<T | undefined>, 'value'> & { readonly value: Signal<T | undefined> };

/**
 * An `rxResource` for an API read. Angular's `value()` throws while the resource is in error, so a failed request (a
 * trace not found, a 500, the API unreachable) would break the page's rendering, and with it every overlay such as a
 * select's options. Here `value()` reads `undefined` then, and `error()` says why.
 *
 * With `live` (a live page's), it reads again on each of the page's ticks, keeping what is on screen until the answer
 * arrives, and a failed refresh keeps it too (the page says why). `liveWhile` limits the ticks to when it is true.
 */
export function apiResource<T, P>(options: RxResourceOptions<T, P> & { live?: LiveRefresh | null; liveWhile?: () => boolean }): ApiResource<T> {
  const { live, liveWhile, ...rest } = options;
  const ref: ResourceRef<T | undefined> = rxResource<T, P>(live
    // A reload keeps the value (a params change doesn't), so a value here means this read is a refresh.
    ? { ...rest, stream: request => live.keep(ref, rest.stream(request), ref.hasValue() ? ref.value() : undefined) }
    : rest);
  if (live) {
    const destroyRef = inject(DestroyRef);
    live.ticks.pipe(takeUntilDestroyed(destroyRef)).subscribe(() => { if (liveWhile?.() ?? true) ref.reload(); });
    destroyRef.onDestroy(() => live.settle(ref));
  }
  const value = computed(() => (ref.hasValue() ? ref.value() : undefined));
  return new Proxy(ref, {
    get(target, prop) {
      if (prop === 'value') return value;
      const member = Reflect.get(target, prop, target);
      return typeof member === 'function' && !isSignal(member) ? member.bind(target) : member;
    },
  }) as unknown as ApiResource<T>;
}
