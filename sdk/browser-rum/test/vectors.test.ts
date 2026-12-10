// @vitest-environment node
// The same cases the Gateway's C# tests run, so the SDK and the Gateway can't drift apart.
import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import { normalizeOrigin } from '../src/origin';
import { normalizeRoute } from '../src/route';

const vectors = (name: string): { input: string; expected: string | null }[] =>
  JSON.parse(readFileSync(new URL(`../../../src/Juice.Observability.Rum.Contracts/Vectors/${name}`, import.meta.url), 'utf8'));

describe('shared vectors', () => {
  it.each(vectors('routes.json'))('routes_vectors %j', ({ input, expected }) => {
    expect(normalizeRoute(input)).toBe(expected);
  });

  it.each(vectors('origins.json'))('origins_vectors %j', ({ input, expected }) => {
    expect(normalizeOrigin(input)).toBe(expected);
  });
});
