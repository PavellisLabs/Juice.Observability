// UX2 slice K (kit): the type and radius scale, the severity badge, and the chart font, at 1440 and 390 px, as a viewer and an operator, in light and dark.
//   - the --jc-font-* and --jc-radius-* tokens exist and have the spec's values;
//   - offScale (computed font sizes and radii of .jc-* elements outside Material) is empty on Overview, Traces, Alerts, Resources, Rules and a Service;
//   - a jc-severity badge of every level reads at 4.5:1 or better in light and dark (the health badges are ux1-badges), and Critical differs from Warning;
//   - the chart's text is set in the Console's font, not a fallback (the graph's font is slice O's: it takes consoleFont in the topology page);
//   - .jc-row-actions does not wrap at 600 px and wider.
//   node e2e/ux2-kit.mjs
// Needs the stack up. Screenshots land in e2e/shots/.
import { launch, signIn, steps, expect, finish, base, offScale } from './lib.mjs';

const problems = [];
const browser = await launch();
const step = steps('ux2-kit', problems);

const PAGES = [['overview', '/?env=production&range=15m'], ['traces', '/traces?env=production&range=15m'], ['alerts', '/alerts?env=production'],
  ['resources', '/resources?type=service'], ['rules', '/rules']];
const SCALE = { '--jc-font-xs': '11px', '--jc-font-sm': '12px', '--jc-font-md': '13px', '--jc-font-lg': '14px', '--jc-font-xl': '16px', '--jc-font-2xl': '20px', '--jc-font-fig': '24px',
  '--jc-radius-sm': '4px', '--jc-radius': '8px', '--jc-radius-pill': '999px' };

/** A jc-severity badge of each level and its contrast ratio in the current theme (the same measure as ux1-badges). */
function severities() {
  const rgba = css => {
    const c = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
    c.clearRect(0, 0, 1, 1); c.fillStyle = '#000'; c.fillStyle = css; c.fillRect(0, 0, 1, 1);
    return [...c.getImageData(0, 0, 1, 1).data];
  };
  const lin = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; };
  const lum = ([r, g, b]) => 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
  const ratio = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
  document.getElementById('ux2-probe')?.remove();
  const box = document.createElement('div');
  box.id = 'ux2-probe';
  document.body.appendChild(box);
  const out = [];
  for (const tone of ['critical', 'warning', 'info', 'none']) {
    const span = document.createElement('span');
    span.className = `jc-badge jc-sev jc-sev-${tone}`;
    span.textContent = tone;
    box.appendChild(span);
    const cs = getComputedStyle(span);
    out.push({ tone, ratio: ratio(rgba(cs.color), rgba(cs.backgroundColor)), bg: cs.backgroundColor, opaque: rgba(cs.backgroundColor)[3] === 255 });
  }
  box.remove();
  return out;
}

for (const [who, user] of [['viewer', 'victor'], ['operator', 'alice']]) {
  const page = await signIn(browser, user, problems);
  const s = step(page, who);
  for (const [width, height] of [[1440, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const dark of [false, true]) {
      const mode = `${width}-${dark ? 'dark' : 'light'}`;
      await s(`${mode} tokens`, async () => {
        await page.goto(`${base}/?env=production&range=15m`);
        await page.waitForSelector('.juice-shell__content > :not(router-outlet)', { timeout: 30000 });
        await page.evaluate(d => { document.body.classList.toggle('dark', d); document.documentElement.classList.toggle('dark', d); }, dark);
        const got = await page.evaluate(names => Object.fromEntries(names.map(n => [n, getComputedStyle(document.documentElement).getPropertyValue(n).trim()])), Object.keys(SCALE));
        for (const [name, want] of Object.entries(SCALE)) expect(got[name] === want, `${name} is ${got[name]}, want ${want}`);
      });
      await s(`${mode} severity`, async () => {
        const rows = await page.evaluate(severities);
        const low = rows.filter(r => !r.opaque || r.ratio < 4.5);
        expect(low.length === 0, `severity contrast: ${low.map(r => `${r.tone} ${r.ratio.toFixed(2)}`).join(', ')} (need 4.5)`);
        const by = Object.fromEntries(rows.map(r => [r.tone, r.bg]));
        expect(by.critical !== by.warning, 'Critical and Warning have one tone');
      });
      for (const [name, path] of PAGES) {
        await s(`${mode} ${name}`, async () => {
          await page.goto(`${base}${path}`);
          await page.waitForLoadState('networkidle').catch(() => {});
          await page.waitForTimeout(500);
          const off = await offScale(page);
          expect(off.length === 0, `off the scale: ${off.slice(0, 8).join('; ')}`);
        });
      }
      await s(`${mode} service`, async () => {
        await page.goto(`${base}/services?env=production&range=15m`);
        await page.waitForSelector('text=demo-shop/payments');
        await page.click('text=demo-shop/payments');
        await page.waitForSelector('svg text', { timeout: 20000 });
        await page.waitForTimeout(500);
        const off = await offScale(page);
        expect(off.length === 0, `off the scale: ${off.slice(0, 8).join('; ')}`);
        // The chart's text is in the Console's font (its first family), not a fallback.
        const fonts = await page.evaluate(() => {
          const body = getComputedStyle(document.body).fontFamily.split(',')[0].trim().replace(/["']/g, '');
          const texts = [...document.querySelectorAll('.jc-chart svg text')];
          return { body, count: texts.length, wrong: [...new Set(texts.map(t => getComputedStyle(t).fontFamily).filter(f => !f.includes(body)))] };
        });
        expect(fonts.count > 0, 'a chart with text is on the service page');
        expect(fonts.wrong.length === 0, `chart text is set in ${fonts.wrong.join(' | ')}, not in ${fonts.body}`);
      });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
  await s('row actions do not wrap', async () => {
    await page.goto(`${base}/rules`);
    await page.waitForLoadState('networkidle').catch(() => {});
    const ws = await page.evaluate(() => [...document.querySelectorAll('.jc-row-actions')].map(e => getComputedStyle(e).whiteSpace));
    expect(ws.every(w => w === 'nowrap'), `.jc-row-actions white-space at 1440: ${ws.join(', ')}`);
  });
  await page.context().close();
}

await browser.close();
finish(problems);
