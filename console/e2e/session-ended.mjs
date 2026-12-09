// juice-layout #103: when the identity provider has ended the session, a nav click signs in again and comes back to the clicked page.
// The session is ended from Keycloak's admin API and the stored tokens are marked expired past the client's clock skew (60 s), as an
// idle browser's would be; the refresh is then refused, so the click has to go through Keycloak's login page.
import { base, keycloak, env, launch, signIn, steps, expect, finish } from './lib.mjs';

const problems = [];
let ended = false;
// Once the session is ended, the refused refresh and the reads it fails are the point of the journey, not problems.
const onError = e => { if (!(ended && /http 401|status of 40[01]|Error refreshing token|\/notifications\/hubs\//.test(e))) problems.push(e); };
const browser = await launch();
const page = await signIn(browser, 'victor', problems, onError);
const step = steps('session-ended', problems)(page);
const nav = label => page.locator('nav a', { hasText: label }).first().click();

await step('signed-in', async () => {
  await nav('Alerts');
  await page.waitForURL(`${base}/alerts**`, { timeout: 15000 });
});

await step('session-ended-at-keycloak', async () => {
  const admin = await (await fetch(`${keycloak}/realms/master/protocol/openid-connect/token`, { method: 'POST',
    body: new URLSearchParams({ grant_type: 'password', client_id: 'admin-cli', username: 'admin', password: env.KEYCLOAK_ADMIN_PASSWORD }) })).json();
  const headers = { Authorization: `Bearer ${admin.access_token}` };
  const [user] = await (await fetch(`${keycloak}/admin/realms/juice/users?username=victor&exact=true`, { headers })).json();
  expect((await fetch(`${keycloak}/admin/realms/juice/users/${user.id}/logout`, { method: 'POST', headers })).ok, 'Keycloak admin logout refused');
  ended = true;
  await page.evaluate(() => {
    const past = String(Date.now() - 2 * 3600 * 1000);
    sessionStorage.setItem('expires_at', past);
    sessionStorage.setItem('id_token_expires_at', past);
  });
});

await step('nav-click-goes-to-keycloak', async () => {
  await nav('Logs');
  await page.waitForURL(/realms\/juice\/protocol\/openid-connect\/auth/, { timeout: 30000 });
  await page.locator('#username').waitFor({ timeout: 15000 });
});

await step('back-on-the-clicked-page', async () => {
  await page.fill('#username', 'victor');
  await page.fill('#password', env.KEYCLOAK_DEMO_PASSWORD);
  await page.click('#kc-login');
  await page.waitForURL(u => u.toString().startsWith(`${base}/logs`), { timeout: 30000 });
  await page.locator('h1', { hasText: 'Logs' }).waitFor({ timeout: 15000 });
  ended = false; // signed in again: from here on, a 401 is a problem
  await page.waitForTimeout(3000);
});

await browser.close();
finish(problems);
