// Creates the 100 baseline rules (scale/config.mjs --baselines) on a running scale stack through the rules API, as alice (the realm's admin; victor is a viewer),
// then checks the cap: a 101st enabled baseline rule must be refused (Baselines:MaxRules, 409 "Too many baseline rules") and leave nothing behind.
//   node scale/config.mjs --baselines --out ../../build/scale/baselines-config
//   node scale/seed-baselines.mjs [../../build/scale/baselines-config]
// A rule that already exists (409 "Rule exists") is left as it is, so the script can be run again. Prints how many were created.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const dir = process.argv[2] ?? '../../build/scale/baselines-config';
const env = Object.fromEntries(readFileSync('.env', 'utf8').split('\n').filter(l => /^\w+=/.test(l)).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));
const api = `${process.env.BASE ?? 'http://localhost:5180'}/api/v1`;   // BASE: scale/lib.sh's, with SCALE_PORT_OFFSET

const rules = JSON.parse(readFileSync(join(dir, 'rules.json'), 'utf8')).Rules.Definitions.filter(r => r.ThresholdSource?.Provider === 'baseline');
if (rules.length !== 100) throw new Error(`${rules.length} baseline rules in ${dir}/rules.json: expected 100`);

const token = (await (await fetch('http://localhost:8080/realms/juice/protocol/openid-connect/token', { method: 'POST', signal: AbortSignal.timeout(30000),
  body: new URLSearchParams({ grant_type: 'password', client_id: 'juice-platform-cli', username: 'alice', password: env.KEYCLOAK_DEMO_PASSWORD }) })).json()).access_token;
const headers = { authorization: `Bearer ${token}`, 'content-type': 'application/json' };
const tenant = (await (await fetch(`${api}/tenants`, { headers, signal: AbortSignal.timeout(30000) })).json()).items[0].id;

// The API reads its body in camelCase: `template` and `threshold` are looked up by exact name.
const lower = k => k[0].toLowerCase() + k.slice(1);
const body = ({ ThresholdSource: t, ...rule }, enabled = true) => JSON.stringify({ ...Object.fromEntries(Object.entries(rule).map(([k, v]) => [lower(k), v])),
  enabled, thresholdSource: { provider: t.Provider, settings: t.Settings } });
const send = (method, path, rule, enabled) => fetch(`${api}/tenants/${tenant}/rules${path}`, { method, headers, body: body(rule, enabled), signal: AbortSignal.timeout(30000) });

let created = 0;
for (const rule of rules) {
  const res = await send('POST', '', rule);
  if (res.status === 201) created++;
  else if (res.status !== 409 || (await res.json()).title !== 'Rule exists') throw new Error(`${rule.Key}: HTTP ${res.status}`);
}

const probe = { ...rules[0], Key: 'baseline-cap-probe', Name: 'Baseline cap probe' };
const refused = await send('POST', '', probe);
if (refused.status === 201) {
  await send('PUT', `/${probe.Key}`, probe, false);   // rules are never deleted: leave it disabled
  throw new Error('the 101st enabled baseline rule was accepted: the cap is not enforced (the probe rule is left disabled)');
}
const problem = await refused.json();
if (refused.status !== 409 || problem.title !== 'Too many baseline rules') throw new Error(`the 101st baseline rule: expected 409 "Too many baseline rules", got HTTP ${refused.status} ${JSON.stringify(problem)}`);
console.log(`${created} of ${rules.length} baseline rules created; the 101st was refused: ${problem.detail}`);
