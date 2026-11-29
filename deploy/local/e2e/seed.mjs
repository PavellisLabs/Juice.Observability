// run-all.sh: the demo data the journeys read that demo-traffic.mjs (environment "production") and the sample service don't give a fresh stack, sent to
// THIS stack's Collector only (its port and token, from console/e2e/stack.mjs): the shared stack has weeks of real traffic in environment "local",
// which e2e/paging-check.mjs pages through (400+ logs, error traces with a waterfall of more than 3 spans).
//   node deploy/local/e2e/seed.mjs
import { request } from 'node:https';
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { localDir, collectorPort } from '../../../console/e2e/stack.mjs';

const ca = readFileSync(`${localDir}secrets/tls/ca.crt`);
const token = readFileSync(`${localDir}secrets/otlp-tokens`, 'utf8').split(/\s/)[0];
const hex = bytes => randomBytes(bytes).toString('hex');
const nanos = ms => `${BigInt(Math.round(ms)) * 1000000n}`;
const attributes = values => Object.entries(values).map(([key, value]) => ({ key, value: { stringValue: value } }));
const resource = { attributes: attributes({
  'service.name': 'e2e-local-app', 'service.namespace': 'e2e', 'service.instance.id': 'e2e-local-app-1', 'host.name': 'e2e-local-app-host',
  'deployment.environment.name': 'local' }) };

function post(signal, body) {
  return new Promise((resolve, reject) => {
    const req = request(`https://localhost:${collectorPort}/v1/${signal}`, { method: 'POST', ca, headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' } },
      res => { res.resume(); res.on('end', () => (res.statusCode === 200 ? resolve() : reject(new Error(`${signal}: HTTP ${res.statusCode}`)))); });
    req.on('error', reject);
    req.end(JSON.stringify(body));
  });
}

const now = Date.now();
const logs = [];
const spans = [];
// 500 log records over the last 3 hours, a trace's worth of 6 spans for each of 30 failing requests.
for (let i = 0; i < 500; i++) {
  logs.push({ timeUnixNano: nanos(now - i * 20000), severityText: i % 7 ? 'Information' : 'Warning', severityNumber: i % 7 ? 9 : 13,
    body: { stringValue: `e2e-local-app handled request ${i}` }, attributes: attributes({ 'http.route': `/orders/${i % 10}` }) });
}
for (let i = 0; i < 30; i++) {
  const trace = hex(16);
  const at = now - i * 60000;
  const root = hex(8);
  const ids = Array.from({ length: 5 }, () => hex(8));
  const span = (id, parent, name, kind, ok, offset, ms, values = {}) => ({ traceId: trace, spanId: id, ...(parent ? { parentSpanId: parent } : {}), name, kind,
    startTimeUnixNano: nanos(at + offset), endTimeUnixNano: nanos(at + offset + ms), attributes: attributes(values), status: { code: ok ? 1 : 2 } });
  spans.push(
    span(root, null, 'POST /orders', 2, false, 0, 120, { 'http.request.method': 'POST', 'http.route': '/orders' }),
    span(ids[0], root, 'validate order', 1, true, 5, 10),
    span(ids[1], root, 'SELECT stock', 3, true, 20, 15, { 'db.system.name': 'postgresql', 'db.namespace': 'orders', 'server.address': 'orders-db' }),
    span(ids[2], root, 'POST pricing/quote', 3, true, 40, 30, { 'http.request.method': 'POST', 'server.address': 'pricing' }),
    span(ids[3], root, 'INSERT orders', 3, false, 80, 25, { 'db.system.name': 'postgresql', 'db.namespace': 'orders', 'server.address': 'orders-db' }),
    span(ids[4], ids[3], 'retry INSERT orders', 1, false, 90, 10));
}
await post('logs', { resourceLogs: [{ resource, scopeLogs: [{ logRecords: logs }] }] });
await post('traces', { resourceSpans: [{ resource, scopeSpans: [{ spans }] }] });

// The demo shop of e2e/demo-traffic.mjs, introduced to discovery BEFORE its traffic starts: a short, healthy burst of the same two services in the same
// environment. A rule alert that fires before discovery has met its service is stored without the service's environment and id, and then never shows under
// an environment filter (the Alerts page, journey.mjs: see the report of the run); with the services known first, the alerts are made with them. Healthy
// calls only, so no rule breaches here.
const shop = (service, instance) => ({ attributes: attributes({
  'service.name': service, 'service.namespace': 'demo-shop', 'service.instance.id': instance, 'host.name': `${instance}-host`, 'deployment.environment.name': 'production' }) });
const route = { checkout: '/checkout', payments: '/charge', orders: '/orders' };
const healthy = service => Array.from({ length: 40 }, (_, i) => {
  const trace = hex(16);
  const at = now - 30000 + i * 500;
  return { traceId: trace, spanId: hex(8), name: `POST ${route[service]}`, kind: 2, startTimeUnixNano: nanos(at), endTimeUnixNano: nanos(at + 20),
    attributes: attributes({ 'http.request.method': 'POST', 'http.route': route[service] }), status: { code: 1 } };
});
await post('traces', { resourceSpans: [
  { resource: shop('checkout', 'checkout-1'), scopeSpans: [{ spans: healthy('checkout') }] },
  { resource: shop('payments', 'payments-1'), scopeSpans: [{ spans: healthy('payments') }] },
  { resource: shop('orders', 'orders-1'), scopeSpans: [{ spans: healthy('orders') }] }] });
console.log(`seeded ${logs.length} logs and ${spans.length} spans of e2e-local-app (environment local), and healthy demo-shop calls, through port ${collectorPort}`);
