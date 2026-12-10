import { afterEach, describe, expect, it, vi } from 'vitest';
import { isSampled, Sessions } from '../src/session';

const minute = 60_000;

describe('Sessions', () => {
  afterEach(() => sessionStorage.clear());

  it('session_rotates_idle_and_max_age', () => {
    const sessions = new Sessions(1, true);
    const first = sessions.current(0).id;
    expect(first).toMatch(/^[0-9a-f]{32}$/);
    expect(sessions.current(29 * minute).id).toBe(first);
    // 31 minutes idle: a new session.
    const second = sessions.current(60 * minute).id;
    expect(second).not.toBe(first);
    // Active every 20 minutes, it still ends 4 hours after it began.
    let t = 60 * minute;
    while (t < 60 * minute + 240 * minute) { expect(sessions.current(t).id).toBe(second); t += 20 * minute; }
    expect(sessions.current(60 * minute + 241 * minute).id).not.toBe(second);
  });

  it('keeps the session in sessionStorage across page loads', () => {
    const id = new Sessions(1, true).current(0).id;
    expect(new Sessions(1, true).current(minute).id).toBe(id);
  });

  it('sampled_by_the_session_id_as_the_gateway_draws', () => {
    // parseInt(id.slice(0, 8), 16) / 2^32 < rate, the Gateway's rule: one draw, so the effective rate is the rate.
    const id = (head: string) => head + '0'.repeat(24);
    const cases: [string, number, boolean][] = [
      [id('00000000'), 0, false], [id('00000000'), 0.1, true], [id('00000000'), 1, true],
      [id('19999999'), 0.1, true], [id('1999999a'), 0.1, false],
      [id('ffffffff'), 0, false], [id('ffffffff'), 0.1, false], [id('ffffffff'), 1, true],
    ];
    for (const [session, rate, sampled] of cases) expect([session, rate, isSampled(session, rate)]).toEqual([session, rate, sampled]);
  });

  it('a session is sampled by its own id', () => {
    for (let i = 0; i < 200; i++) {
      const s = new Sessions(0.5, false).current(0);
      expect(s.sampled).toBe(isSampled(s.id, 0.5));
    }
  });

  it('samples per session', () => {
    expect(new Sessions(0, false).current(0).sampled).toBe(false);
    expect(new Sessions(1, false).current(0).sampled).toBe(true);
  });

  it('writes storage when the session changes, at most once a minute otherwise', () => {
    const setItem = vi.spyOn(Storage.prototype, 'setItem');
    const sessions = new Sessions(1, true);
    for (let t = 0; t < 60_000; t += 1000) sessions.current(t);
    expect(setItem).toHaveBeenCalledTimes(1);
    sessions.current(61_000);
    expect(setItem).toHaveBeenCalledTimes(2);
    sessions.current(61_000 + 31 * minute);
    expect(setItem).toHaveBeenCalledTimes(3);
    setItem.mockRestore();
  });

  it('forget removes the stored session and stores no more', () => {
    const sessions = new Sessions(1, true);
    sessions.current(0);
    sessions.forget();
    expect(sessionStorage.getItem('juice.rum.session')).toBeNull();
    sessions.current(31 * minute);
    expect(sessionStorage.length).toBe(0);
  });

  it('writes nothing until storage is allowed', () => {
    const sessions = new Sessions(1, false);
    const id = sessions.current(0).id;
    expect(sessionStorage.length).toBe(0);
    sessions.allowStorage();
    expect(sessionStorage.length).toBe(1);
    expect(new Sessions(1, true).current(minute).id).toBe(id);
  });
});
