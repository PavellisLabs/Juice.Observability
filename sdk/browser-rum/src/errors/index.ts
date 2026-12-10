import type { Attributes } from '@opentelemetry/api';
import { RumAttributes, RumLimits, type RumErrorKind } from '../attributes.js';

// W-67 masks plus the RUM ones; the Gateway applies them again.
const masks: [RegExp, string][] = [
  [/(https?:\/\/[^\s?#"'<>]*)[?#][^\s"'<>]*/g, '$1'],
  [/bearer\s+[A-Za-z0-9._~+/=-]{8,}/gi, 'Bearer ***'],
  [/eyJ[A-Za-z0-9_-]+\.eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*/g, '***jwt***'],
  [/[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+/g, '***email***'],
  [/\b\d{1,3}(\.\d{1,3}){3}\b/g, '***ip***'],
  // A long run of letters and digits mixed (a key, a session id); a long name of letters only is kept.
  [/\b(?=[A-Za-z0-9_-]*\d)(?=[A-Za-z0-9_-]*[A-Za-z])[A-Za-z0-9_-]{24,}\b/g, '***token***'],
];

/** The text with URLs' query and fragment dropped and credentials and personal data masked, capped at `max` characters. */
export function mask(text: string, max: number): string {
  return masks.reduce((t, [pattern, by]) => t.replace(pattern, by), text).slice(0, max);
}

/** The attributes of a `juice.rum.error` event for an error or a rejection reason. */
export function errorAttributes(kind: RumErrorKind, reason: unknown): Attributes {
  const error = reason instanceof Error ? reason : undefined;
  const attributes: Attributes = {
    [RumAttributes.ErrorKind]: kind,
    [RumAttributes.ExceptionType]: (error?.name ?? typeof reason).slice(0, RumLimits.MaxValueChars),
    [RumAttributes.ExceptionMessage]: mask(error ? error.message : String(reason), RumLimits.MaxMessageChars),
  };
  if (error?.stack) attributes[RumAttributes.ExceptionStacktrace] = mask(error.stack, RumLimits.MaxStackChars);
  return attributes;
}

/** Uncaught errors and unhandled rejections, until the returned function is called. */
export function watchErrors(emit: (attributes: Attributes) => void): () => void {
  const onError = (e: ErrorEvent) => emit(errorAttributes('error', e.error ?? e.message));
  const onRejection = (e: PromiseRejectionEvent) => emit(errorAttributes('unhandledrejection', e.reason));
  addEventListener('error', onError);
  addEventListener('unhandledrejection', onRejection);
  return () => {
    removeEventListener('error', onError);
    removeEventListener('unhandledrejection', onRejection);
  };
}
