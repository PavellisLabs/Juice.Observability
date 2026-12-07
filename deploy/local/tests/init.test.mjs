// node --test deploy/local/tests/init.test.mjs : scripts/init.sh's tenant, in a throwaway copy (never this checkout's .env or secrets).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const scripts = join(dirname(fileURLToPath(import.meta.url)), '..', 'scripts');
const LOCAL = '0193f0aa-0000-7000-8000-0000000000a1';

function copy() {
  const dir = mkdtempSync(join(tmpdir(), 'init-'));
  mkdirSync(join(dir, 'scripts'));
  for (const f of ['init.sh', 'integration-token.sh']) copyFileSync(join(scripts, f), join(dir, 'scripts', f));
  return dir;
}
function init(dir, env = {}) {
  const r = spawnSync('bash', ['scripts/init.sh'], { cwd: dir, encoding: 'utf8', input: '', env: { ...process.env, JUICE_PLATFORM_TENANT_ID: '', ...env } });
  assert.equal(r.status, 0, r.stderr);
  return readFileSync(join(dir, '.env'), 'utf8').match(/^JUICE_PLATFORM_TENANT_ID=(.*)$/m)?.[1];
}

test('init_sh_noninteractive_defaults_and_override', () => {
  assert.equal(init(copy()), LOCAL);   // nothing asks: the local stacks' tenant
  const other = '0193f0aa-0000-7000-8000-0000000000b2';
  assert.equal(init(copy(), { JUICE_PLATFORM_TENANT_ID: other }), other);
});

test('init_sh_never_rewrites_an_existing_env_tenant', () => {
  const dir = copy();
  assert.equal(init(dir), LOCAL);
  // An upgrade re-runs init.sh: the tenant the data is stamped with stays, whatever the environment says now.
  assert.equal(init(dir, { JUICE_PLATFORM_TENANT_ID: '0193f0aa-0000-7000-8000-0000000000b2' }), LOCAL);
});

test('init_sh_asks_nothing', () => {
  // A prompt only shows on a terminal, which a test run doesn't have: so the script itself must hold no `read`.
  assert.doesNotMatch(readFileSync(join(scripts, 'init.sh'), 'utf8'), /^\s*(?!#).*\bread\s+-/m);
});
