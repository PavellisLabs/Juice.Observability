/** RumLimits.MaxRouteChars of the Gateway. */
const maxRouteChars = 256;

const name = /^:[A-Za-z_][A-Za-z0-9_]{0,31}$/;
const safe = /^[A-Za-z0-9._~-]+$/;
const uuid = /^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/;

/**
 * The low-cardinality route of a page or an API call, as the Gateway's RumRoute.Normalize makes it: the path only, ids, tokens and personal
 * data replaced by placeholders. Shared cases: src/Juice.Observability.Rum.Contracts/Vectors/routes.json.
 */
export function normalizeRoute(pathOrTemplate: string): string {
  let path = pathOrTemplate ?? '';
  const scheme = path.indexOf('://');
  if (scheme >= 0) {
    const slash = path.indexOf('/', scheme + 3);
    path = slash < 0 ? '' : path.slice(slash);
  }
  const end = path.search(/[?#]/);
  if (end >= 0) path = path.slice(0, end);

  let route = '';
  for (const raw of path.split('/')) {
    if (!raw) continue;
    const part = '/' + segment(raw);
    // Whole segments only: what doesn't fit becomes "/*".
    if (route.length + part.length > maxRouteChars - 2) {
      route += '/*';
      break;
    }
    route += part;
  }
  return route || '/';
}

/** A query string with only the allowlisted keys, each value normalized as a route segment; undefined when none is left. */
export function allowedQuery(search: string, allowlist: readonly string[]): string | undefined {
  const pairs = [...new URLSearchParams(search)].filter(([k]) => allowlist.includes(k)).map(([k, v]) => `${k}=${v && segment(v)}`);
  return pairs.length ? pairs.join('&') : undefined;
}

function segment(raw: string): string {
  if (name.test(raw)) return raw;
  let s: string;
  try { s = decodeURIComponent(raw); } catch { return ':x'; }
  if (/^[0-9]*$/.test(s)) return ':id';
  if (uuid.test(s)) return ':uuid';
  if (s.length >= 8 && /^[0-9a-fA-F]+$/.test(s)) return ':hex';
  if (s.includes('@')) return ':email';
  if (s.length > 32 || (s.length >= 16 && /[A-Za-z]/.test(s) && /[0-9]/.test(s))) return ':token';
  if (!safe.test(s)) return ':x';
  return s;
}
