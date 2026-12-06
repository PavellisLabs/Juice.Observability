// Creates the 50 baseline rules (scale/config.mjs --baselines) on a running scale stack through the rules API, as victor (an admin, as the breach runs).
//   node scale/config.mjs --baselines --out ../../build/scale/baselines-config
//   node scale/seed-baselines.mjs [../../build/scale/baselines-config]
// A rule that already exists (409) is left as it is, so the script can be run again. Prints how many were created.
// PLANNED (Phase 2a, slices A and B): POST /rules accepts ThresholdSource.Provider "baseline" only once slice A lands, and the cap of 100
// baseline rules (Baselines:MaxRules) is slice A's too; until then every POST here is refused with 400.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const dir = process.argv[2] ?? '../../build/scale/baselines-config';
const env = Object.fromEntries(readFileSync('.env', 'utf8').split('\n').filter(l => /^\w+=/.test(l)).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));
const api = 'http://localhost:5180/api/v1';

const rules = JSON.parse(readFileSync(join(dir, 'rules.json'), 'utf8')).Rules.Definitions.filter(r => r.ThresholdSource?.Provider === 'baseline');
if (rules.length !== 50) throw new Error(`${rules.length} baseline rules in ${dir}/rules.json: expected 50`);

const token = (await (await fetch('http://localhost:8080/realms/juice/protocol/openid-connect/token', { method: 'POST', signal: AbortSignal.timeout(30000),
  body: new URLSearchParams({ grant_type: 'password', client_id: 'juice-platform-cli', username: 'victor', password: env.KEYCLOAK_DEMO_PASSWORD }) })).json()).access_token;
const headers = { authorization: `Bearer ${token}`, 'content-type': 'application/json' };
const tenant = (await (await fetch(`${api}/tenants`, { headers, signal: AbortSignal.timeout(30000) })).json()).items[0].id;

let created = 0;
for (const rule of rules) {
  const res = await fetch(`${api}/tenants/${tenant}/rules`, { method: 'POST', headers, body: JSON.stringify(rule), signal: AbortSignal.timeout(30000) });
  if (res.status === 201) created++;
  else if (res.status !== 409) throw new Error(`${rule.Key}: HTTP ${res.status} ${await res.text()}`);
}
console.log(`${created} of ${rules.length} baseline rules created`);
