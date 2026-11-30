// node --test deploy/local/e2e/run-all.test.mjs : the hooks of run-all.sh that are refused before a stack exists.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const run = env => spawnSync('bash', [join(here, 'run-all.sh')], { encoding: 'utf8', env: { ...process.env, E2E_PROJECT: 'juice-obs-e2e-hooktest', ...env } });
const stackFolder = join(here, '..', '..', '..', 'build', 'e2e', 'juice-obs-e2e-hooktest');

test('run_all_with_an_unknown_API_IMAGE_fails_before_the_stack_starts', () => {
  const r = run({ API_IMAGE: 'juice-e2e-test-no-such-image:never' });
  assert.equal(r.status, 2); assert.match(r.stderr, /API_IMAGE 'juice-e2e-test-no-such-image:never' is not an image on this machine/);
  assert.equal(existsSync(stackFolder), false, 'no stack folder was created');
  assert.equal(run({ API_IMAGE: '' }).status, 2);
});
test('run_all_with_a_missing_E2E_OVERLAY_fails_before_the_stack_starts', () => {
  const r = run({ E2E_OVERLAY: '/no/such/overlay.yml' });
  assert.equal(r.status, 2); assert.match(r.stderr, /E2E_OVERLAY '\/no\/such\/overlay.yml' does not exist/);
  assert.equal(existsSync(stackFolder), false);
});
test('run_all_with_API_IMAGE_skips_the_Dockerfile_e2e_build_and_names_the_core_host_only_journeys', () => {
  const script = readFileSync(join(here, 'run-all.sh'), 'utf8');
  assert.match(script, /image: %s\\n    build: !reset null/);
  const only = readFileSync(join(here, 'core-host-only.txt'), 'utf8').split('\n').filter(l => l && !l.startsWith('#'));
  assert.deepEqual(only, ['integrations', 'integration-refs']);
  for (const j of only) assert.ok(existsSync(join(here, '..', '..', '..', 'console', 'e2e', `${j}.mjs`)), `${j} is a journey`);
});
