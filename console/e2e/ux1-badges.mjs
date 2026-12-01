// UX1 slice A (badge-contrast): the text of every `.jc-health-*` badge reads at 4.5:1 or better on its own tint, in the light and the dark theme of EVERY
// palette the palette switch offers. In the dark theme the text is still the status colour itself (what it was before: the values are unchanged).
// Spans of every health class are injected into the page, so the check doesn't depend on which states the demo data shows.
//   node e2e/ux1-badges.mjs
// Needs the stack up. Screenshots land in e2e/shots/.
import { launch, signIn, steps, expect, finish, base } from './lib.mjs';

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'victor', problems);
const step = steps('ux1-badges', problems)(page);

// class -> the --jc-* status its text is. UX2 K: the jc-severity badge too (jc-sev-*), under the same contrast rule.
const CLASSES = { healthy: 'ok', degraded: 'warn', unhealthy: 'bad', critical: 'crit', offline: 'off', unknown: 'none', none: 'none',
  'sev:critical': 'crit', 'sev:warning': 'warn', 'sev:info': 'none', 'sev:none': 'none' };
const MIN = 4.5;

/** Injects one badge per class (and a plain .jc-badge) and measures them in the current theme. */
function measure(classes) {
  const rgba = css => {
    const c = document.createElement('canvas').getContext('2d', { willReadFrequently: true });
    c.clearRect(0, 0, 1, 1);
    c.fillStyle = '#000';
    c.fillStyle = css;
    c.fillRect(0, 0, 1, 1);
    const [r, g, b, a] = c.getImageData(0, 0, 1, 1).data;
    return [r, g, b, a];
  };
  const lum = ([r, g, b]) => 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
  const lin = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; };
  const ratio = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
  document.getElementById('ux1-probe')?.remove();
  const box = document.createElement('div');
  box.id = 'ux1-probe';
  document.body.appendChild(box);
  const out = [];
  for (const [cls, status] of Object.entries(classes).concat([['', 'none']])) {
    const span = document.createElement('span');
    span.className = cls.startsWith('sev:') ? `jc-badge jc-sev jc-sev-${cls.slice(4)}` : cls ? `jc-badge jc-health-${cls}` : 'jc-badge';
    span.textContent = cls || 'plain';
    box.appendChild(span);
    const cs = getComputedStyle(span);
    const fg = rgba(cs.color);
    const bg = rgba(cs.backgroundColor);
    const probe = document.createElement('span');
    probe.style.color = `var(--jc-${status})`;
    box.appendChild(probe);
    const status_colour = rgba(getComputedStyle(probe).color);
    out.push({ cls: cls || 'plain', ratio: ratio(fg, bg), fg, bg, same: fg.join() === status_colour.join(), opaque: bg[3] === 255 });
  }
  box.remove();
  return out;
}

const theme = dark => page.evaluate(d => { document.body.classList.toggle('dark', d); document.documentElement.classList.toggle('dark', d); }, dark);

await step('open', async () => {
  await page.goto(`${base}/`);
  await page.waitForSelector('[data-testid="palette-switch"]', { timeout: 30000 });
});

const palettes = [];
await step('palettes', async () => {
  await page.click('[data-testid="palette-switch"]');
  const items = page.locator('[role="menuitemradio"]');
  await items.first().waitFor();
  for (let i = 0; i < await items.count(); i++) palettes.push((await items.nth(i).innerText()).trim());
  await page.keyboard.press('Escape');
  expect(palettes.length >= 2, `the palette switch offers several palettes (${palettes.join(', ')})`);
});

for (const [i, name] of palettes.entries()) {
  await step(`palette-${name.toLowerCase().replace(/\W+/g, '-')}`, async () => {
    await page.click('[data-testid="palette-switch"]');
    await page.locator('[role="menuitemradio"]').nth(i).click();
    await page.waitForTimeout(300);
    await theme(false);
    const light = await page.evaluate(measure, CLASSES);
    const row = ms => ms.map(m => `${m.cls} ${m.ratio.toFixed(2)}`).join(', ');
    console.log(`  ${name} light: ${row(light)}`);
    const lowLight = light.filter(m => !m.opaque || m.ratio < MIN);
    expect(lowLight.length === 0, `${name} light: ${lowLight.map(m => `${m.cls} ${m.ratio.toFixed(2)}`).join(', ')} (need ${MIN})`);
    await theme(true);
    const dark = await page.evaluate(measure, CLASSES);
    console.log(`  ${name} dark: ${row(dark)}`);
    const lowDark = dark.filter(m => !m.opaque || m.ratio < MIN);
    expect(lowDark.length === 0, `${name} dark: ${lowDark.map(m => `${m.cls} ${m.ratio.toFixed(2)}`).join(', ')} (need ${MIN})`);
    // The "no data" grey is the one dark tone that reads below 4.5:1 as it was: it is lightened (CLASSES that map to `none`), the rest are unchanged.
    const changed = dark.filter(m => !m.same && !(m.cls in CLASSES ? CLASSES[m.cls] : 'none').match(/^none$/));
    expect(changed.length === 0, `${name} dark: text is not the status colour for ${changed.map(m => m.cls).join(', ')}`);
    console.log(`  ${name}: light min ${Math.min(...light.map(m => m.ratio)).toFixed(2)}, dark min ${Math.min(...dark.map(m => m.ratio)).toFixed(2)}`);
  });
}

await step('restore', async () => { await theme(false); });

await browser.close();
finish(problems);
