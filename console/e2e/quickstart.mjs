// The quickstart stack (quickstart/compose.yaml): signs in as demo, then waits for Services to list sample-orders and every name in argv
// (discovery runs every 30 s with a 60 s lag, so a new service shows after about 2 minutes).
//   JUICE_STACK_DEPLOY=$PWD/../quickstart BASE=http://localhost:18180 KEYCLOAK=http://localhost:18181 node e2e/quickstart.mjs [service ...]
import { base, finish, launch, signIn } from './lib.mjs';

const problems = [];
const browser = await launch();
const page = await signIn(browser, 'demo', problems);
const deadline = Date.now() + Number(process.env.WAIT_MS ?? 300000);
for (const name of ['sample-orders', ...process.argv.slice(2)]) {
  for (;;) {
    await page.goto(`${base}/services?env=local&range=1h`);
    const row = page.locator('table.jc-table tbody tr a', { hasText: name }).first();
    if (await row.waitFor({ timeout: 10000 }).then(() => true, () => false)) { console.log(`${new Date().toISOString().slice(11, 19)} listed: ${name}`); break; }
    if (Date.now() > deadline) { problems.push(`${name} is not listed in Services`); break; }
  }
}
await browser.close();
finish(problems);
