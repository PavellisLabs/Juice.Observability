// run-all.sh, after the demo traffic and the agent: waits (up to WAIT_MS, default 20 min) until the isolated stack has what the journeys read:
// the service-error-rate and SLO burn alerts of the demo shop (the failing payments-2 of e2e/demo-traffic.mjs: several alerts firing together, which correlation.mjs pairs), the agent linked to its host, the host Collector's memory metric and the sample service's metrics.
// Prints one line at the end; exits 1 when something is still missing (the journeys then run anyway and say what they lack).
import { readFileSync } from 'node:fs';
import { localDir, keycloakUrl } from '../../../console/e2e/stack.mjs';

const env = Object.fromEntries(readFileSync(`${localDir}.env`, 'utf8').split(/\r?\n/)
  .filter(l => l.includes('=') && !l.startsWith('#')).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));
const base = process.env.BASE;
const until = Date.now() + Number(process.env.WAIT_MS ?? 1200000);
const sleep = ms => new Promise(r => setTimeout(r, ms));

let token = null, tokenAt = 0;
const freshToken = async () => { if (token && Date.now() - tokenAt < 120000) return token; token = (await (await fetch(`${keycloakUrl}/realms/juice/protocol/openid-connect/token`, { method: 'POST',
  body: new URLSearchParams({ grant_type: 'password', client_id: 'juice-platform-cli', username: 'alice', password: env.KEYCLOAK_DEMO_PASSWORD }) })).json()).access_token; tokenAt = Date.now(); return token; };
const get = async path => { try { const r = await fetch(`${base}/api/v1${path}`, { headers: { Authorization: `Bearer ${await freshToken()}` } }); return r.ok ? await r.json() : null; } catch { return null; } };
const tenant = (await get('/tenants'))?.items?.[0]?.id;
if (!tenant) { console.log('no tenant answered'); process.exit(1); }

// `node wait-for-demo.mjs discovery`: only until discovery knows this machine's host (the host Collector's host.name) and the two demo-shop services seed.mjs introduced.
// run-all.sh waits for that BEFORE it starts the demo traffic and enrolls the agent: an alert that fires before discovery has met its service is stored without
// the service's environment (and so is missing under an environment filter), and an agent links to the host resource it finds by name when it enrolls, looking
// again only every 10 minutes (HostLinks.Interval).
if (process.argv[2] === 'discovery') {
  const host = (process.env.JUICE_HOST_NAME ?? 'local-docker-host').toLowerCase();
  const wanted = [["host", host], ["service", "demo-shop/checkout"], ["service", "demo-shop/payments"], ["service", "demo-shop/orders"]];
  for (;;) {
    const known = (await get(`/tenants/${tenant}/resources?limit=200`))?.items ?? [];
    const missing = wanted.filter(([type, key]) => !known.some(r => r.type?.toLowerCase() === type && r.key?.toLowerCase() === key)).map(([, key]) => key);
    if (!missing.length) { console.log(`discovered: ${wanted.map(([, key]) => key).join(", ")}`); process.exit(0); }
    if (Date.now() > until) { console.log(`not discovered: ${missing.join(", ")}`); process.exit(1); }
    await sleep(5000);
  }
}

let state;
for (;;) {
  const alerts = (await get(`/tenants/${tenant}/alerts?state=firing&limit=200`))?.items ?? [];
  const catalog = await get(`/tenants/${tenant}/telemetry/metrics`);
  const names = new Set((catalog?.items ?? catalog ?? []).map?.(m => m.name) ?? []);
  const agents = (await get(`/tenants/${tenant}/agents`))?.items ?? [];
  state = { firing: alerts.length, agentLinked: agents.some(a => a.online && a.resourceId), errorRate: alerts.filter(a => a.rule === 'service-error-rate' && a.environment === 'production').length >= 2 && alerts.some(a => a.rule === 'service-latency-p95'), sloBurn: alerts.some(a => a.rule === 'slo-fast-burn'), hostMemory: names.has('system.memory.usage'), sample: names.has('sample.queue.depth') };
  console.log(JSON.stringify(state));
  if (state.errorRate && state.agentLinked && state.hostMemory && state.sample) break;
  if (Date.now() > until) break;
  await sleep(10000);
}
const ok = state.errorRate && state.agentLinked && state.hostMemory && state.sample;
console.log(`${state.firing} firing alerts (service-error-rate ${state.errorRate ? 'among them' : 'MISSING'}, slo-fast-burn ${state.sloBurn ? 'too' : 'MISSING'}), agent ${state.agentLinked ? 'linked to its host' : 'NOT linked to a host'}, host memory metric ${state.hostMemory ? 'present' : 'MISSING'}, sample service metrics ${state.sample ? 'present' : 'MISSING'}`);
process.exit(ok ? 0 : 1);
