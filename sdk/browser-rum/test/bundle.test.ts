// @vitest-environment node
import { describe, expect, it } from 'vitest';
import { budget, bundle } from '../scripts/bundle.mjs';

describe('bundle', () => {
  it('bundle_budget', async () => {
    const { gzip } = await bundle();
    expect(budget).toBe(60 * 1024);
    expect(gzip).toBeLessThanOrEqual(budget);
  }, 60_000);
});
