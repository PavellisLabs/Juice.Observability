const key = 'juice.rum.session';
const idleMs = 30 * 60_000;
const maxAgeMs = 4 * 60 * 60_000;

export interface Session { id: string; start: number; last: number; sampled: boolean }

/** 32 random lower-case hex digits (RumSession.Id of the Gateway): session and page-view ids. */
export function newId(): string {
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
}

/**
 * The browser session: a random id, linked to no user, kept in sessionStorage (once storage is allowed) and replaced after 30 minutes idle
 * or 4 hours. Sampling is decided once per session.
 */
export class Sessions {
  private session?: Session;

  constructor(private readonly sampleRate: number, private persist: boolean) {}

  current(now = Date.now()): Session {
    let s = this.session ?? read();
    if (!s || now - s.last > idleMs || now - s.start > maxAgeMs) s = { id: newId(), start: now, last: now, sampled: Math.random() < this.sampleRate };
    s.last = now;
    this.session = s;
    if (this.persist) write(s);
    return s;
  }

  /** Consent given: the session is stored from now on. */
  allowStorage(): void {
    this.persist = true;
    if (this.session) write(this.session);
  }
}

function read(): Session | undefined {
  try {
    const s = JSON.parse(sessionStorage.getItem(key) ?? 'null');
    return s && /^[0-9a-f]{32}$/.test(s.id) ? s : undefined;
  } catch { return undefined; }
}

function write(s: Session): void {
  try { sessionStorage.setItem(key, JSON.stringify(s)); } catch { /* storage off (private mode, sandbox): the session lives in memory */ }
}
