// run-all.sh, beside console/e2e/demo-traffic.mjs: a third demo-shop service, `orders`, whose calls to payments fail like checkout's. Three services with a
// failing service-error-rate alert each give console/e2e/correlation.mjs three suggested pairs (dependency, fired together) to dismiss and accept from;
// the SLO burn alerts that used to supply them don't come up on a stack whose services discovery met before their traffic.
// To THIS stack's Collector only (console/e2e/stack.mjs).
//   node deploy/local/e2e/demo-orders.mjs [seconds]     default 7200
import { request } from 'node:https';
import { randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { localDir, collectorPort } from '../../../console/e2e/stack.mjs';

const ca = readFileSync(`${localDir}secrets/tls/ca.crt`);
const token = readFileSync(`${localDir}secrets/otlp-tokens`, 'utf8').split(/\s/)[0];
const seconds = Number(process.argv[2] ?? 7200);
const started = Date.now();
const hex = bytes => randomBytes(bytes).toString('hex');
const nanos = ms => `${BigInt(Math.round(ms)) * 1000000n}`;
const attributes = values => Object.entries(values).map(([key, value]) => ({ key, value: { stringValue: value } }));
const resource = (service, instance) => ({ attributes: attributes({ 'service.name': service, 'service.namespace': 'demo-shop', 'service.instance.id': instance,
  'host.name': `${instance}-host`, 'deployment.environment.name': 'production' }) });

function post(signal, body) {
  return new Promise((resolve, reject) => {
    const req = request(`https://localhost:${collectorPort}/v1/${signal}`, { method: 'POST', ca, headers: { authorization: `Bearer ${token}`, 'content-type': 'application/json' } },
      res => { res.resume(); res.on('end', () => (res.statusCode === 200 ? resolve() : reject(new Error(`${signal}: HTTP ${res.statusCode}`)))); });
    req.on('error', reject);
    req.end(JSON.stringify(body));
  });
}
const span = (trace, id, parent, name, kind, ok, at, ms, values) => ({ traceId: trace, spanId: id, ...(parent ? { parentSpanId: parent } : {}), name, kind,
  startTimeUnixNano: nanos(at), endTimeUnixNano: nanos(at + ms), attributes: attributes(values), status: { code: ok ? 1 : 2 } });

while (Date.now() - started < seconds * 1000) {
  const at0 = Date.now();
  const orders = [], payments = [];
  for (let i = 0; i < 10; i++) {
    const at = at0 - 2000 + i * 100;
    const [trace, root, call, charge] = [hex(16), hex(8), hex(8), hex(8)];
    orders.push(span(trace, root, null, 'POST /orders', 2, false, at, 40, { 'http.request.method': 'POST', 'http.route': '/orders' }),
      span(trace, call, root, 'POST payments/charge', 3, false, at + 5, 30, { 'http.request.method': 'POST', 'server.address': 'payments' }));
    payments.push(span(trace, charge, call, 'POST /charge', 2, false, at + 8, 24, { 'http.route': '/charge' }));
  }
  await post('traces', { resourceSpans: [
    { resource: resource('orders', 'orders-1'), scopeSpans: [{ spans: orders }] },
    { resource: resource('payments', 'payments-2'), scopeSpans: [{ spans: payments }] }] }).catch(e => console.error(e.message));
  await new Promise(r => setTimeout(r, Math.max(0, 5000 - (Date.now() - at0))));
}
