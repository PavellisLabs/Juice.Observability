/** RumLimits.MaxOriginChars of the Gateway. */
const maxOriginChars = 300;

/**
 * The canonical form of an origin, as the Gateway's RumOrigin.TryNormalize makes it, or null when it is refused (wildcards, paths, userinfo,
 * whitespace, control characters, other schemes). Shared cases: src/Juice.Observability.Rum.Contracts/Vectors/origins.json.
 */
export function normalizeOrigin(raw: string | null | undefined): string | null {
  // eslint-disable-next-line no-control-regex
  if (!raw || raw.length > maxOriginChars || /[\s\x00-\x1f\x7f-\x9f*@?#\\%]/.test(raw)) return null;
  const start = raw.indexOf('://');
  if (start < 0) return null;
  const slash = raw.indexOf('/', start + 3);
  if (slash >= 0 && slash !== raw.length - 1) return null;
  let url: URL;
  try { url = new URL(slash < 0 ? raw : raw.slice(0, slash)); } catch { return null; }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') return null;
  // The URL parser accepts quotes and other marks in a host name; an origin is letters, digits, dots and dashes (punycode), or an IP address.
  if (!/^([a-z0-9-]+\.)*[a-z0-9-]+$|^\[[0-9a-f:.]+\]$/.test(url.hostname)) return null;
  return url.origin;
}
