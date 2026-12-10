const key = 'juice.rum.session';
const idleMs = 30 * 60_000;
const maxAgeMs = 4 * 60 * 60_000;

export interface Session { id: string; start: number; last: number; sampled: boolean }

/** 32 random lower-case hex digits (RumSession.Id of the Gateway): session and page-view ids. */
export function newId(): string {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
}

/** Whether a session is sampled: the Gateway's draw from the same id, so SDK and Gateway agree and the effective rate is `rate`. */
export function isSampled(sessionId: string, rate: number): boolean {
  return parseInt(sessionId.slice(0, 8), 16) / 2 ** 32 < rate;
}

/**
 * The browser session: a random id, linked to no user, kept in sessionStorage (once storage is allowed) and replaced after 30 minutes idle
 * or 4 hours. Sampling is decided once per session.
 */
export class Sessions {
  private session?: Session;
  private saved = -Infinity;

  constructor(private readonly sampleRate: number, private persist: boolean) {}

  current(now = Date.now()): Session {
    let s = this.session ?? read();
    const changed = !s || now - s.last > idleMs || now - s.start > maxAgeMs;
    if (changed) s = { id: newId(), start: now, last: now, sampled: false };
    s!.last = now;
    s!.sampled = isSampled(s!.id, this.sampleRate);
    this.session = s;
    // Stored when it changes; its last activity at most once a minute, enough for the 30-minute idle rule across page loads.
    if (changed || now - this.saved >= 60_000) this.save();
    return s!;
  }

  /** Consent given: the session is stored from now on. */
  allowStorage(): void {
    this.persist = true;
    this.save();
  }

  /** Consent denied: the stored session is removed and nothing is stored again. */
  forget(): void {
    this.persist = false;
    try { sessionStorage.removeItem(key); } catch { /* storage off */ }
  }

  private save(): void {
    if (!this.persist || !this.session) return;
    this.saved = this.session.last;
    try { sessionStorage.setItem(key, JSON.stringify(this.session)); } catch { /* storage off (private mode, sandbox): the session lives in memory */ }
  }
}

function read(): Session | undefined {
  try {
    const s = JSON.parse(sessionStorage.getItem(key) ?? 'null');
    return s && /^[0-9a-f]{32}$/.test(s.id) ? s : undefined;
  } catch { return undefined; }
}
