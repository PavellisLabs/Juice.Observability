// run-all.sh, after the demo traffic and the agent: waits (up to WAIT_MS, default 20 min) until the isolated stack has what the journeys read:
// the service-error-rate alerts of the demo shop (the failing payments-2 of e2e/demo-traffic.mjs), the agent linked to its host, the host Collector's memory metric and the sample service's metrics.
// Prints one line at the end; exits 1 when something is still missing (the journeys then run anyway and say what they lack).
import { readFileSync } from 'node:fs';
import { localDir, keycloakUrl } from '../../../console/e2e/stack.mjs';

const env = Object.fromEntries(readFileSync(`${localDir}.env`, 'utf8').split(/\r?\n/)
  .filter(l => l.includes('=') && !l.startsWith('#')).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));
const base = process.env.BASE;
const until = Date.now() + Number(process.env.WAIT_MS ?? 1200000);
const sleep = ms => new Promise(r => setTimeout(r, ms));

const token = (await (await fetch(`${keycloakUrl}/realms/juice/protocol/openid-connect/token`, { method: 'POST',
  body: new URLSearchParams({ grant_type: 'password', client_id: 'juice-platform-cli', username: 'alice', password: env.KEYCLOAK_DEMO_PASSWORD }) })).json()).access_token;
const get = async path => { try { const r = await fetch(`${base}/api/v1${path}`, { headers: { Authorization: `Bearer ${token}` } }); return r.ok ? await r.json() : null; } catch { return null; } };
const tenant = (await get('/tenants'))?.items?.[0]?.id;
if (!tenant) { console.log('no tenant answered'); process.exit(1); }

// `node wait-for-demo.mjs host`: only until discovery knows this machine's host (the host Collector's host.name), which run-all.sh waits for BEFORE
// enrolling the agent: an agent links to the host resource it finds by name when it enrolls, and looks again only every 10 minutes (HostLinks.Interval).
if (process.argv[2] === 'host') {
  const host = (process.env.JUICE_HOST_NAME ?? 'local-docker-host').toLowerCase();
  for (;;) {
    const found = ((await get(`/tenants/${tenant}/resources?limit=200`))?.items ?? []).some(r => r.type?.toLowerCase() === 'host' && r.key?.toLowerCase() === host);
    if (found) { console.log(`host ${host} discovered`); process.exit(0); }
    if (Date.now() > until) { console.log(`host ${host} not discovered`); process.exit(1); }
    await sleep(5000);
  }
}

let state;
for (;;) {
  const alerts = (await get(`/tenants/${tenant}/alerts?state=firing&limit=200`))?.items ?? [];
  const catalog = await get(`/tenants/${tenant}/telemetry/metrics`);
  const names = new Set((catalog?.items ?? catalog ?? []).map?.(m => m.name) ?? []);
  const agents = (await get(`/tenants/${tenant}/agents`))?.items ?? [];
  state = { firing: alerts.length, agentLinked: agents.some(a => a.online && a.resourceId), errorRate: alerts.some(a => a.rule === 'service-error-rate' && /demo-shop.*production/.test(a.subjectKey ?? '')), hostMemory: names.has('system.memory.usage'), sample: names.has('sample.queue.depth') };
  console.log(JSON.stringify(state));
  if (state.errorRate && state.agentLinked && state.hostMemory && state.sample) break;
  if (Date.now() > until) break;
  await sleep(10000);
}
const ok = state.errorRate && state.agentLinked && state.hostMemory && state.sample;
console.log(`${state.firing} firing alerts (service-error-rate ${state.errorRate ? 'among them' : 'MISSING'}), agent ${state.agentLinked ? 'linked to its host' : 'NOT linked to a host'}, host memory metric ${state.hostMemory ? 'present' : 'MISSING'}, sample service metrics ${state.sample ? 'present' : 'MISSING'}`);
process.exit(ok ? 0 : 1);
