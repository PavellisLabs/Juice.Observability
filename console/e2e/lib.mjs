// Shared by the browser journeys: the local stack's .env, the Console's address, sign-in through Keycloak, and numbered steps with a
// screenshot each. New journeys use it; the older ones still carry their own copies.
import { localDir, localPath, localUrl, keycloakUrl } from './stack.mjs';
import { chromium } from 'playwright-core';
import { readFileSync, mkdirSync, existsSync, statSync, readdirSync } from 'node:fs';
import { join, extname } from 'node:path';
import { fileURLToPath } from 'node:url';

/** deploy/local, with a trailing slash. */
export const local = localDir;

/** deploy/local/.env as an object (KEY=value lines; comments and CRLF ignored). */
export const env = Object.fromEntries(readFileSync(`${local}.env`, 'utf8').split(/\r?\n/)
  .filter(l => l.includes('=') && !l.startsWith('#')).map(l => [l.slice(0, l.indexOf('=')), l.slice(l.indexOf('=') + 1).trim()]));

export const base = process.env.BASE ?? 'http://localhost:5180';
export const keycloak = process.env.KEYCLOAK ?? 'http://localhost:8080';
/**
 * A Console build to try before it's deployed (`ng build juice-console`'s browser/ folder): served in place of the stack's pages, with
 * the stack's API and config.json. Journeys on lib.mjs pick it up: CONSOLE_DIST=dist/juice-console/browser node e2e/<journey>.mjs
 */
export const consoleDist = process.env.CONSOLE_DIST ?? null;

const shots = fileURLToPath(new URL('./shots/', import.meta.url));
mkdirSync(shots, { recursive: true });

export function launch() {
  return chromium.launch({ executablePath: process.env.BROWSER ?? 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe', headless: true,
    // Pages served by the route below count as public, which may not call the stack's private address (config.json, Keycloak).
    args: consoleDist ? ['--disable-features=LocalNetworkAccessChecks,PrivateNetworkAccessSendPreflights,BlockInsecurePrivateNetworkRequests'] : [] });
}

const types = { '.js': 'text/javascript', '.css': 'text/css', '.html': 'text/html', '.svg': 'image/svg+xml', '.png': 'image/png',
  '.ico': 'image/x-icon', '.woff2': 'font/woff2', '.json': 'application/json', '.webmanifest': 'application/manifest+json' };

/** Serves {@link consoleDist} to this context in place of the Console the stack serves. */
async function serveConsoleDist(context) {
  const own = readdirSync(consoleDist);
  const port = new URL(base).port;
  // The stack answers its API, the embedded inbox (`/notifications/api` and, for the hub's negotiate, `/notifications/hubs`) and config.json;
  // `/notifications` alone is a Console route, so it stays ours.
  await context.route(u => u.port === port && !u.pathname.startsWith('/api') && !u.pathname.startsWith('/notifications/api/')
    && !u.pathname.startsWith('/notifications/hubs/') && u.pathname !== '/config.json', route => {
    const path = new URL(route.request().url()).pathname;
    const file = join(consoleDist, decodeURIComponent(path));
    if (existsSync(file) && !statSync(file).isDirectory())
      return route.fulfill({ body: readFileSync(file), contentType: types[extname(file)] ?? 'application/octet-stream' });
    // Back from Keycloak the page comes through a redirect, which isn't routed: the stack's index.html, naming its own bundles.
    // Point those at ours (by importing it, so the build's chunks still load one copy).
    const kind = /^\/(main|styles|polyfills)-/.exec(path)?.[1];
    const ours = kind && own.find(n => n.startsWith(`${kind}-`) && extname(n) === extname(path));
    if (ours && extname(path) === '.js') return route.fulfill({ body: `import './${ours}';`, contentType: 'text/javascript' });
    if (ours) return route.fulfill({ body: readFileSync(join(consoleDist, ours)), contentType: types[extname(ours)] });
    return route.fulfill({ body: readFileSync(join(consoleDist, 'index.html')), contentType: 'text/html' });
  });
}

/**
 * A new page signed in as `user`. Page errors go to `problems`; console errors and API answers of 400 or more go to `onError`
 * (by default `problems` too), so a journey that expects refusals can collect them apart. The hub's WebSocket failing to open (isHubSocketNoise) never reaches
 * `onError`: it goes to `page.hubNoise` and is printed, for every journey; the real hub checks (`page.hub.refused`, an open socket) are separate.
 */
export async function signIn(browser, user, problems, onError = e => problems.push(e)) {
  // The stack's service worker would serve its own pages past the route.
  const context = await browser.newContext({ viewport: { width: 1500, height: 1100 }, serviceWorkers: consoleDist ? 'block' : 'allow' });
  if (consoleDist) await serveConsoleDist(context);
  const page = await context.newPage();
  // #271: on this Windows host Chrome can fail to open a socket under a full run (net::ERR_NO_BUFFER_SPACE). If that happens while the Console boots, its
  // lazy chunk doesn't load and the page stays blank. That is the test host, not the product: those boot errors are set aside and the sign-in reloads once.
  let booting = true, hostSocket = false, onHostSocket;
  const hostSocketFailed = new Promise(r => onHostSocket = r);
  const hostBootError = text => booting && (/net::ERR_NO_BUFFER_SPACE/.test(text) ? (hostSocket = true, onHostSocket(), true)
    : hostSocket && /Failed to fetch dynamically imported module/.test(text));
  page.on('pageerror', e => { if (!hostBootError(e.message)) problems.push(`${user} pageerror: ${e.message}`); });
  // The resource a console error is about (a failed load names none in its text) goes after it, so a journey can tell the hub's from any other URL's.
  page.hubNoise = [];
  signedIn.push(page);
  page.on('console', m => {
    if (m.type() !== 'error') return;
    const text = `${user} console: ${m.text()}${m.location()?.url ? ` [at ${m.location().url}]` : ''}`;
    if (hostBootError(text)) return;
    if (isHubSocketNoise(text)) { const line = maskHubNoise(text); page.hubNoise.push(line); console.log(`hub websocket noise tolerated (${user}): ${line.slice(0, 220)}`); } else onError(text);
  });
  page.on('response', r => { if (r.url().includes('/api/') && r.status() >= 400) onError(`${user} http ${r.status()} ${r.url()}`); });
  // The inbox hub (the bell's SignalR connection), seen from outside: how many of its WebSockets are open now, how many were ever opened, and the
  // answers that refused the person (401/403: a transport failure is not one). A journey that tolerates the hub's reconnecting reads this instead.
  const hub = page.hub = { opened: 0, open: 0, refused: [] };
  page.on('websocket', ws => {
    if (!ws.url().includes('/notifications/hubs/')) return;
    hub.opened++; hub.open++;
    ws.on('close', () => hub.open--);
  });
  page.on('response', r => { if (r.url().includes('/notifications/hubs/') && (r.status() === 401 || r.status() === 403)) hub.refused.push(`${r.status()} ${r.url().split('?')[0]}`); });
  // #271: a sign-in that stalls says where it stalled, with the documents and XHRs it made (">" sent, "<" answered with its status, "!" failed; no "<" means no answer yet) and the console.
  const t0 = Date.now(), trace = [];
  const note = text => trace.push(`+${Date.now() - t0}ms ${text}`);
  const traced = r => ['document', 'xhr', 'fetch'].includes(r.resourceType());
  const onRequest = r => { if (traced(r)) note(`> ${r.method()} ${r.url().split('?')[0]}`); };
  const onFinished = async r => { if (traced(r)) note(`< ${(await r.response())?.status() ?? '?'} ${r.url().split('?')[0]}`); };
  const onFailed = r => { if (traced(r)) note(`! ${r.failure()?.errorText} ${r.url().split('?')[0]}`); };
  const onConsole = m => note(`console.${m.type()}: ${m.text().slice(0, 200)}`);
  page.on('request', onRequest); page.on('requestfinished', onFinished); page.on('requestfailed', onFailed); page.on('console', onConsole);
  const waitOrTell = (what, url) => page.waitForURL(url, { timeout: 30000 }).catch(async e => {
    const shown = (await page.locator('body').innerText().catch(() => '')).trim().slice(0, 200);
    e.message += `\n#271 ${user}: stalled ${what} at ${page.url()} showing "${shown}"\n  ${trace.join('\n  ')}`;
    throw e;
  });
  await page.goto(`${base}/`);
  if (await Promise.race([waitOrTell('before the Keycloak page', /realms\/juice/).then(() => false), hostSocketFailed.then(() => true)])) {
    console.log(`#271 ${user}: the Console didn't boot (host socket error, net::ERR_NO_BUFFER_SPACE); reloading once`);
    await page.goto(`${base}/`);
    await waitOrTell('before the Keycloak page, after the reload', /realms\/juice/);
  }
  booting = false;
  await page.fill('#username', user);
  await page.fill('#password', env.KEYCLOAK_DEMO_PASSWORD);
  await page.click('#kc-login');
  await waitOrTell('after the Keycloak login', u => u.toString().startsWith(base) && !u.toString().includes('login-completed'));
  page.off('request', onRequest); page.off('requestfinished', onFinished); page.off('requestfailed', onFailed); page.off('console', onConsole);
  return page;
}

/** A token for `user` from the CLI client (password grant), for API calls beside the browser. */
export async function tokenFor(user) {
  const r = await fetch(`${keycloak}/realms/juice/protocol/openid-connect/token`, { method: 'POST',
    body: new URLSearchParams({ grant_type: 'password', client_id: 'juice-platform-cli', username: user, password: env.KEYCLOAK_DEMO_PASSWORD }) });
  if (!r.ok) throw new Error(`token for ${user}: ${r.status}`);
  return (await r.json()).access_token;
}

/**
 * Numbered steps for one journey: each runs, records its failure in `problems` instead of stopping the journey, and leaves a
 * screenshot `<journey>-NN-<name>.png` in e2e/shots.
 */
export function steps(journey, problems) {
  let n = 0;
  return (page, prefix = '') => async (name, fn) => {
    const label = prefix ? `${prefix} ${name}` : name;
    try { await fn(); } catch (e) { problems.push(`${label}: ${e.message.split('\n')[0]}`); name += '-FAILED'; }
    await page.waitForTimeout(300);
    await page.screenshot({ path: `${shots}${journey}-${String(++n).padStart(2, '0')}${prefix ? `-${prefix}` : ''}-${name}.png`, fullPage: true });
    console.log(new Date().toISOString().slice(11, 19), 'step', label);
  };
}

/**
 * Whether a console error (as signIn passes it to onError) is the inbox hub's transport failing, which SignalR's client retries by itself: a message about
 * a resource under /notifications/hubs/ (its `[at url]`), or SignalR's own log line (`[timestamp] Error|Warning: ...`) about starting, negotiating or losing
 * the connection. The same wording about any other URL (a failed /api/ fetch with ERR_NO_BUFFER_SPACE) is not the hub's, and stays an error.
 */
const signedIn = [];

/** A hub noise line without the tokens in its URL (the access token and the connection id). */
export const maskHubNoise = text => text.replace(/(access_token|[?&]id)=[^&' ]*/g, (m, k) => `${k === 'access_token' ? 'access_token' : k}=…`);

/**
 * The two lines a failed hub WebSocket leaves (the machine out of ephemeral ports, ERR_NO_BUFFER_SPACE, or a refused upgrade), after which SignalR falls back
 * to server-sent events or long polling: the browser's `WebSocket connection to '<host>/notifications/hubs/...' failed` (the URL is in the text; the `[at]` names
 * a JS chunk) and SignalR's `Failed to start the transport 'WebSockets'`. Nothing else: a failed WebSocket to another URL, or any other error, is not it.
 */
export function isHubSocketNoise(text) {
  return /console: WebSocket connection to '[^']*\/notifications\/hubs\/[^']*' failed: Error in connection establishment: net::ERR_NO_BUFFER_SPACE/.test(text)
    || /console: (\[[^\]]*\] )?Error: Failed to start the transport 'WebSockets'/.test(text);
}

export function isHubTransportError(text) {
  if (isHubSocketNoise(text)) return true;
  if (/\[at [^\]]*\/notifications\/hubs\/[^\]]*\]$/.test(text)) return true;
  return /console: \[\d{4}-[^\]]*\] (Error|Warning): (Failed to start the connection|Failed to complete negotiation|Connection disconnected|WebSocket failed to connect)/.test(text);
}

export const expect =(cond, what) => { if (!cond) throw new Error(what); };

/** Prints the problems and exits 1 if there are any. */
export function finish(problems) {
  const noise = signedIn.flatMap(p => p.hubNoise ?? []);
  if (noise.length) console.log(`hub websocket noise tolerated in this run: ${noise.length} (first: ${noise[0].slice(0, 220)})`);
  console.log(problems.length ? `PROBLEMS:\n  ${problems.join('\n  ')}` : 'PROBLEMS: none');
  process.exit(problems.length ? 1 : 0);
}

// ─── UX2 K: audit helpers (add-only) ───

/** Every table header (th) on the page with no accessible text: no visible text and no aria-label (a visually hidden label counts as text). Describes each. */
export async function emptyHeaders(page) {
  return page.evaluate(() => [...document.querySelectorAll('th')]
    .filter(th => !(th.textContent ?? '').trim() && !th.getAttribute('aria-label')?.trim())
    .map(th => `${th.closest('table')?.className || 'table'} th#${[...th.parentElement.children].indexOf(th)}`));
}

/** The visible headings (h1 to h6) that skip a level on the way down (an h3 right after an h1). Returns "h1>h3 text" for each. */
export async function headingSkips(page) {
  return page.evaluate(() => {
    const out = [];
    let last = 0;
    for (const h of document.querySelectorAll('h1,h2,h3,h4,h5,h6')) {
      if (!h.getClientRects().length) continue;
      const level = Number(h.tagName[1]);
      if (last && level > last + 1) out.push(`h${last}>h${level} ${(h.textContent ?? '').trim().slice(0, 40)}`);
      last = level;
    }
    return out;
  });
}

/**
 * The computed font sizes and border radii of the visible `.jc-*` elements matching `selector` that are not on the Console's scale (--jc-font-* and
 * --jc-radius-*), leaving out Material's own (.mat-mdc-*, .mdc-*). Returns "<class> font 15px" and "<class> radius 5px" entries.
 */
export async function offScale(page, selector = '[class*="jc-"]') {
  return page.evaluate(sel => {
    const read = name => getComputedStyle(document.documentElement).getPropertyValue(name).trim();
    const fonts = new Set(['xs', 'sm', 'md', 'lg', 'xl', '2xl', 'fig'].map(n => read('--jc-font-' + n)));
    const radii = new Set(['-sm', '', '-pill'].map(n => read('--jc-radius' + n)));
    const out = new Set();
    for (const el of document.querySelectorAll(sel)) {
      const cls = [...el.classList];
      if (!cls.some(c => c.startsWith('jc-')) || cls.some(c => c.startsWith('mat-mdc-') || c.startsWith('mdc-'))) continue;
      if (!el.getClientRects().length) continue;
      const cs = getComputedStyle(el);
      const name = '.' + (cls.find(c => c.startsWith('jc-')) ?? el.tagName.toLowerCase());
      if (!fonts.has(cs.fontSize)) out.add(`${name} font ${cs.fontSize}`);
      for (const r of [cs.borderTopLeftRadius, cs.borderTopRightRadius, cs.borderBottomLeftRadius, cs.borderBottomRightRadius]) {
        if (r !== '0px' && !r.endsWith('%') && !radii.has(r) && parseFloat(r) < 500) out.add(`${name} radius ${r}`);
      }
    }
    return [...out];
  }, selector);
}

/**
 * The layout shell's DOM (the side menu, its entries, the scrolling content region, the toolbar and the bell), named in this one place: a journey
 * that needs the shell asks for it here, so moving to another layout version changes these lines and no journey. Selectors match both the 2.5
 * shell (mat-sidenav, mat-list-item) and the 3.x one (juice-sidebar, .juice-nav__item); everything else in the journeys is roles, test ids or `jc-` classes.
 */
export const shell = {
  /** The side menu. */
  sidebar: ':is(mat-sidenav, juice-sidebar, .juice-sidebar)',
  /** One entry of the side menu (a group's header is one too). */
  navItem: ':is(mat-list-item, .juice-nav__item)',
  /** The scrolling content region (the skip link's target). */
  content: '#main-content',
  /** Text fields in the toolbar. */
  toolbarInput: ':is(mat-toolbar, juice-header) input',
  /** What decorates an entry and is not its text (stripped from its label). */
  decoration: ':is(mat-icon, juice-icon)',
  /** The elements a geometry journey measures (forms-layout): the form-field, its fill, infix and labels, and the checkbox and its box. */
  form: {
    field: ':is(mat-form-field, juice-field)', fieldFill: ':is(.mdc-text-field, .juice-field__control)', fieldLabel: ':is(mat-label, .juice-field__label)',
    fieldLabels: ':is(mat-form-field, juice-field) label',
    fieldInfix: ':is(.mat-mdc-form-field-infix input, .mat-mdc-form-field-infix mat-select, .mat-mdc-form-field-infix, .juice-field__control)',
    checkbox: ':is(mat-checkbox, label.jc-check)', checkboxControl: ':is(.mdc-checkbox__background, input[juiceCheckbox])',
  },
  /** An enabled select (a disabled one carries this class, or a disabled trigger), and a flat (primary) button, as the journeys count them. */
  enabledSelect: ':is(mat-select:not(.mat-mdc-select-disabled), juice-select:has(> button:not([disabled])))',
  flatButton: ':is(.mat-mdc-unelevated-button, [juiceButton][variant="primary"])',
  navItems: page => page.locator(`${shell.sidebar} ${shell.navItem}`),
  /** The text of the whole side menu. */
  menuText: page => page.locator(shell.sidebar).first().innerText(),
  /** The page's loader(s) while a read is in flight: the spinner of a first load (`jc-loading-area`) or the bar of a refresh (`jc-loading-bar`). */
  loadingBar: page => page.locator('.jc-loading-area, juice-progress.jc-loading-bar').first(),
  /** The header bell's button. */
  bell: page => page.locator('[data-testid="notification-bell"]'),
  /** The unread count from the bell's name ("Notifications N unread", "99+" capped, no number at 0): the same on layout 2.5 and 3. */
  bellCount: async page => {
    const label = await shell.bell(page).getAttribute('aria-label').catch(() => '');
    return Number(/(\d+)\+?\s+unread/i.exec(label ?? '')?.[1] ?? 0);
  },
};
