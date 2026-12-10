// node --test deploy/local/tests/init.test.mjs : scripts/init.sh's tenant, in a throwaway copy (never this checkout's .env or secrets).
import { test, after } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, copyFileSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, statSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const scripts = join(dirname(fileURLToPath(import.meta.url)), '..', 'scripts');
const LOCAL = '0193f0aa-0000-7000-8000-0000000000a1';
const OTHER = '0193f0aa-0000-7000-8000-0000000000b2';

// Each copy holds a CA key and secrets: removed when the tests end.
const copies = [];
after(() => copies.forEach(dir => rmSync(dir, { recursive: true, force: true })));

function copy() {
  const dir = mkdtempSync(join(tmpdir(), 'init-'));
  copies.push(dir);
  mkdirSync(join(dir, 'scripts'));
  for (const f of ['init.sh', 'integration-token.sh']) copyFileSync(join(scripts, f), join(dir, 'scripts', f));
  return dir;
}
function init(dir, env = {}, args = []) {
  const r = spawnSync('bash', ['scripts/init.sh', ...args], { cwd: dir, encoding: 'utf8', input: '', env: { ...process.env, JUICE_PLATFORM_TENANT_ID: '', ...env } });
  assert.equal(r.status, 0, r.stderr);
  return readFileSync(join(dir, '.env'), 'utf8').match(/^JUICE_PLATFORM_TENANT_ID=(.*)$/m)?.[1];
}

test('init_sh_noninteractive_defaults_and_override', () => {
  assert.equal(init(copy()), LOCAL);   // nothing asks: the local stacks' tenant
  assert.equal(init(copy(), { JUICE_PLATFORM_TENANT_ID: OTHER }), OTHER);
});

test('init_sh_never_rewrites_an_existing_env_tenant', () => {
  const dir = copy();
  assert.equal(init(dir), LOCAL);
  // An upgrade re-runs init.sh: the tenant the data is stamped with stays, whatever the environment says now.
  assert.equal(init(dir, { JUICE_PLATFORM_TENANT_ID: OTHER }), LOCAL);
});

test('init_sh_force_keeps_the_tenant_unless_told', () => {
  const dir = copy();
  assert.equal(init(dir, { JUICE_PLATFORM_TENANT_ID: OTHER }), OTHER);
  assert.equal(init(dir, {}, ['--force']), OTHER);   // new secrets, the same tenant
  assert.equal(init(dir, { JUICE_PLATFORM_TENANT_ID: LOCAL }, ['--force']), LOCAL);
});

test('init_sh_asks_nothing', () => {
  // A prompt only shows on a terminal, which a test run doesn't have: so the script itself must hold no `read`, with flags or without.
  const code = readFileSync(join(scripts, 'init.sh'), 'utf8').split('\n').filter(line => !/^\s*#/.test(line)).join('\n');
  assert.doesNotMatch(code, /(^|[;&|(\s])read(\s|$)/m);
});

// #374: no key is world-readable; a re-run fixes the keys of an older install (644). Windows has no such modes.
test('init_sh_keys_are_not_world_readable', { skip: process.platform === 'win32' }, () => {
  const dir = copy(), mode = f => statSync(join(dir, 'secrets', 'tls', f)).mode & 0o777;
  init(dir);
  chmodSync(join(dir, 'secrets', 'tls', 'rum-gateway.key'), 0o644);
  init(dir);
  for (const f of readdirSync(join(dir, 'secrets', 'tls')).filter(f => f.endsWith('.key'))) assert.equal(mode(f), f === 'ca.key' ? 0o600 : 0o640, f);
  assert.match(readFileSync(join(dir, '.env'), 'utf8'), /^JUICE_GID=\d+$/m);
});
