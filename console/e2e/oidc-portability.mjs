// H2 (W-31): the platform against a second, non-Keycloak OIDC provider (mock-oauth2-server, deploy/local/e2e/compose.e2e.yml, profile oidc2).
// Its tokens carry the roles in `groups` (["admin"] or ["viewer"]), the name in `email`, the tenant in `platform_tenant` and the API's audience, and
// no `roles` and no `preferred_username` at all, so the defaults can't pass by accident. The API runs with Auth:Authority = the mock's issuer,
// Auth:RoleClaim=groups and Auth:NameClaim=email, and the Console's config.json (answered by this journey, in the browser) names the same two claims.
//   1. An admin signs in through the mock's login page, sees the admin controls, and saves a silence.
//   2. The audit row of that silence has the email as its actor.
//   3. A viewer signs in, sees no admin controls, and a direct admin API call answers 403 (and is audited under the viewer's email).
//   4. A Keycloak token, a token for another audience, a token with no role claim the API reads, and a tampered token are all refused with 401 or 403.
// deploy/local/e2e/run-all.sh runs it in its second phase: it recreates only platform-api with these settings, runs this, and restores Keycloak's.
// By hand, on a stack with the oidc2 profile up and the API recreated as above:
//   OIDC2_ISSUER=http://oidc2:<port>/juice OIDC2_PORT=<port> BASE=... KEYCLOAK=... node e2e/oidc-portability.mjs
// Skips (exit 0, "skipped: ...") when the second provider isn't configured or isn't up.
import { request } from 'node:http';
import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { chromium } from 'playwright-core';
import { base, env, expect, finish, steps, tokenFor } from './lib.mjs';

const issuer = process.env.OIDC2_ISSUER;
const port = Number(process.env.OIDC2_PORT ?? new URL(issuer ?? 'http://x:0').port);
if (!issuer || !port) { console.log('skipped: OIDC2_ISSUER and OIDC2_PORT name the second provider (run-all.sh sets them); it is not configured'); process.exit(0); }
const host = new URL(issuer).host; // oidc2:<port>
const run = randomBytes(4).toString('hex');
const problems = [];
const step = steps('oidc-portability', problems);

/** The provider, reached on loopback but addressed by its issuer's host name, so the `iss` it signs is the one the API trusts. */
const mock = (path, { method = 'GET', body } = {}) => new Promise((resolve, reject) => {
  const req = request({ host: '127.0.0.1', port, path: `${new URL(issuer).pathname}${path}`, method, timeout: 15000,
    headers: { Host: host, ...(body ? { 'Content-Type': 'application/x-www-form-urlencoded' } : {}) } },
  res => { let text = ''; res.on('data', c => text += c); res.on('end', () => resolve({ status: res.statusCode, text, headers: res.headers })); });
  req.on('error', reject); req.on('timeout', () => req.destroy(new Error('timeout')));
  req.end(body ? new URLSearchParams(body).toString() : undefined);
});
const discovery = await mock('/.well-known/openid-configuration').catch(e => ({ status: 0, text: e.message }));
if (discovery.status !== 200) { console.log(`skipped: the second provider (profile oidc2) isn't up on 127.0.0.1:${port} (${discovery.text.slice(0, 80)})`); process.exit(0); }
expect(JSON.parse(discovery.text).issuer === issuer, `the provider's issuer is ${issuer}`);

const tenantKey = env.JUICE_PLATFORM_TENANT_ID;
const people = { admin: { email: `admin-${run}@e2e.test`, groups: ['admin'] }, viewer: { email: `viewer-${run}@e2e.test`, groups: ['viewer'] } };
const claimsOf = p => ({ groups: p.groups, email: p.email, platform_tenant: tenantKey });

const api = async (token, method, path, body) => {
  const r = await fetch(`${base}/api/v1${path}`, { method, headers: { ...(token ? { Authorization: `Bearer ${token}` } : {}), 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  let json = null; try { json = JSON.parse(text); } catch { /* not JSON */ }
  return { status: r.status, json, text };
};
const decode = jwt => JSON.parse(Buffer.from(jwt.split('.')[1], 'base64url').toString());

// The Console, with config.json naming the second provider and its claims (the deployment's own config.json is Keycloak's).
const browser = await chromium.launch({ executablePath: process.env.BROWSER ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true,
  args: [`--host-resolver-rules=MAP ${host.split(':')[0]} 127.0.0.1`] });
const consoleConfig = { apiBase: '', inbox: true, auth: { issuer, clientId: 'juice-console', scope: 'openid profile email', requireHttps: false, roleClaim: 'groups' } };

/** Signs in through the mock's own login page as `person` (its claims go in the page's claims box); returns the page and its access token. */
async function signInThroughMock(person) {
  const context = await browser.newContext({ viewport: { width: 1500, height: 1100 }, serviceWorkers: 'block' });
  await context.route('**/config.json', route => route.fulfill({ json: consoleConfig }));
  const page = await context.newPage();
  page.on('pageerror', e => problems.push(`${person.email} pageerror: ${e.message}`));
  page.on('response', r => { if (r.url().includes('/api/') && r.status() >= 400) problems.push(`${person.email} http ${r.status()} ${r.url()}`); });
  await page.goto(`${base}/`);
  await page.waitForURL(u => u.host === host, { timeout: 30000 });
  await page.fill('input[name=username]', person.email);
  await page.fill('textarea[name=claims]', JSON.stringify(claimsOf(person)));
  await page.click('input[type=submit], button[type=submit]');
  await page.waitForURL(u => u.toString().startsWith(base) && !u.toString().includes('login-completed'), { timeout: 30000 });
  const token = await page.evaluate(() => sessionStorage.getItem('access_token') ?? localStorage.getItem('access_token'));
  expect(token, 'the Console holds an access token after sign-in');
  return { page, token };
}

const psql = sql => execFileSync('docker', ['exec', '-i', process.env.POSTGRES_CONTAINER ?? `${process.env.COMPOSE_PROJECT_NAME ?? 'juice-observability'}-postgres-1`,
  'psql', '-U', 'juice', '-d', 'juice_observability', '-tA', '-v', 'ON_ERROR_STOP=1', '-c', sql]).toString().trim();

// ─── 1. The admin ───────────────────────────────────────────────────────────

const comment = `oidc-portability ${run}`;
const admin = await signInThroughMock(people.admin);
let tenant;
{
  const s = step(admin.page, 'admin');
  await s('token-claims', async () => {
    const t = decode(admin.token);
    expect(Array.isArray(t.groups) && t.groups.includes('admin'), `groups holds admin (${JSON.stringify(t.groups)})`);
    expect(t.email === people.admin.email, 'the name is in email');
    expect(t.roles === undefined && t.preferred_username === undefined, 'the token has no roles and no preferred_username');
    expect([t.aud].flat().includes('juice-platform'), `aud names the API (${JSON.stringify(t.aud)})`);
    expect(t.iss === issuer, `iss is the second provider's (${t.iss})`);
  });
  await s('admin-controls', async () => {
    await admin.page.goto(`${base}/rules`);
    await admin.page.getByTestId('rules').waitFor({ timeout: 15000 });
    await admin.page.getByTestId('rule-new').waitFor({ timeout: 15000 });
  });
  await s('reads', async () => {
    const t = await api(admin.token, 'GET', '/tenants');
    expect(t.status === 200 && t.json?.items?.length, `/tenants answered ${t.status}`);
    tenant = t.json.items[0].id;
    const services = await api(admin.token, 'GET', `/tenants/${tenant}/resources?type=service&limit=5`);
    expect(services.status === 200, `a read answered ${services.status}`);
  });
  await s('silence-saved', async () => {
    await admin.page.goto(`${base}/silences`);
    await admin.page.getByTestId('silence-new').click({ timeout: 15000 });   // the New silence form is behind its header button
    await admin.page.getByTestId('silence-form').waitFor({ timeout: 15000 });
    await admin.page.getByTestId('silence-comment').fill(comment);
    await admin.page.getByTestId('silence-hours').fill('1');
    // Held for a service that doesn't exist: the change is real, the effect is none.
    await admin.page.getByTestId('silence-service').fill(`oidc-portability-${run}`);
    await admin.page.getByTestId('silence-save').click();
    await admin.page.getByTestId('silences').getByText(comment).waitFor({ timeout: 15000 });
  });
  await s('audit-actor-is-the-email', async () => {
    const list = await api(admin.token, 'GET', `/tenants/${tenant}/silences`);
    const silence = list.json?.items?.find(x => x.comment === comment);
    expect(silence, 'the saved silence is listed');
    expect(silence.createdBy === people.admin.email, `the silence's creator is the email (${silence.createdBy})`);
    const actor = psql(`SELECT actor FROM audit_records WHERE operation = 'silence.create' AND target_id = '${silence.id}' AND outcome = 'Succeeded'`);
    expect(actor === people.admin.email, `the audit row's actor is the email (${actor || 'no row'})`);
    await api(admin.token, 'DELETE', `/tenants/${tenant}/silences/${silence.id}`);
  });
}

// ─── 2. The viewer ──────────────────────────────────────────────────────────

const viewer = await signInThroughMock(people.viewer);
{
  const s = step(viewer.page, 'viewer');
  await s('no-admin-controls', async () => {
    await viewer.page.goto(`${base}/rules`);
    await viewer.page.getByTestId('rules').waitFor({ timeout: 15000 });
    // UX1: the button is shown disabled with the role it needs: absent or enabled fails.
    const newRule = viewer.page.getByTestId('rule-new');
    await newRule.first().waitFor({ timeout: 15000 });
    expect(await newRule.first().isDisabled(), 'a viewer has New rule enabled');
    expect((await viewer.page.getByTestId('needs-role').first().innerText()).includes('Needs the admin role.'), 'the disabled New rule names the role it needs');
  });
  await s('reads-allowed', async () => {
    const r = await api(viewer.token, 'GET', `/tenants/${tenant}/silences`);
    expect(r.status === 200, `a viewer's read answered ${r.status}`);
  });
  await s('admin-api-403', async () => {
    const r = await api(viewer.token, 'POST', `/tenants/${tenant}/silences`, { comment: `viewer ${run}`, service: `oidc-portability-${run}`, endsAt: new Date(Date.now() + 3600e3).toISOString() });
    expect(r.status === 403, `a viewer's silence answered ${r.status}`);
    const denied = psql(`SELECT actor FROM audit_records WHERE operation = 'silence.create' AND outcome = 'Denied' AND actor = '${people.viewer.email}'`);
    expect(denied.includes(people.viewer.email), 'the denial is audited under the viewer\'s email');
  });
}

// ─── 3. Tokens that must be refused ─────────────────────────────────────────

{
  const s = step(viewer.page, 'refused');
  await s('keycloak-token-401', async () => {
    const r = await api(await tokenFor('alice'), 'GET', '/tenants');
    expect(r.status === 401, `a Keycloak token answered ${r.status}`);
  });
  await s('wrong-audience-401', async () => {
    const t = await mock('/token', { method: 'POST', body: { grant_type: 'client_credentials', client_id: 'x', client_secret: 'y', scope: 'wrong-audience' } });
    const token = JSON.parse(t.text).access_token;
    const claims = decode(token);
    expect(claims.iss === issuer && claims.groups?.includes('admin') && !claims.aud.includes('juice-platform'), 'the test token is the provider\'s, an admin, for another audience');
    const r = await api(token, 'GET', '/tenants');
    expect(r.status === 401, `a token for another audience answered ${r.status}`);
  });
  await s('role-in-the-wrong-claim-403', async () => {
    // The default claim names carry the admin role, but this deployment reads `groups`: `roles` is just a claim.
    const redirect_uri = `${base}/auth/login-completed`;
    const login = await mock('/authorize?' + new URLSearchParams({ response_type: 'code', client_id: 'juice-console', redirect_uri, scope: 'openid', state: 'x' }),
      { method: 'POST', body: { username: `wrong-claim-${run}@e2e.test`,
        claims: JSON.stringify({ roles: ['admin'], groups: ['staff'], preferred_username: 'mallory', platform_tenant: tenantKey }) } });
    expect(login.status === 302, `the provider's login answered ${login.status}`);
    const code = new URL(login.headers.location).searchParams.get('code');
    const access = JSON.parse((await mock('/token', { method: 'POST', body: { grant_type: 'authorization_code', code, client_id: 'juice-console', redirect_uri } })).text).access_token;
    expect(decode(access).roles?.includes('admin'), 'the test token carries the admin role in `roles`');
    // Signed in (a read is allowed to no one without a role of the claim read), so the answer is 403, never 200.
    const r = await api(access, 'GET', `/tenants/${tenant}/silences`);
    expect(r.status === 403, `a token with the role only in \`roles\` answered ${r.status}`);
    const w = await api(access, 'POST', `/tenants/${tenant}/silences`, { comment: `wrong claim ${run}`, service: `oidc-portability-${run}`, endsAt: new Date(Date.now() + 3600e3).toISOString() });
    expect(w.status === 403, `its admin change answered ${w.status}`);
  });
  await s('tampered-token-401', async () => {
    const parts = viewer.token.split('.');
    const forged = `${parts[0]}.${Buffer.from(JSON.stringify({ ...decode(viewer.token), groups: ['admin'] })).toString('base64url')}.${parts[2]}`;
    const r = await api(forged, 'GET', '/tenants');
    expect(r.status === 401, `a token with a changed payload answered ${r.status}`);
  });
  await s('no-token-401', async () => {
    const r = await api(null, 'GET', '/tenants');
    expect(r.status === 401, `no token answered ${r.status}`);
  });
}

await browser.close();
finish(problems);
