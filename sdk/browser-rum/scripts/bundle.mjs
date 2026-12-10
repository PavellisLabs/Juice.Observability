// The SDK as one minified file for a <script> tag (global JuiceRum), and its size against the budget (spec RUM-1 §3.4: 60 KB min+gzip).
//   node scripts/bundle.mjs     writes dist/observability-rum.min.js; fails over budget; adds the size to the CI step summary
import { build } from 'esbuild';
import { appendFileSync, mkdirSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { gzipSync } from 'node:zlib';

export const budget = 60 * 1024;
const root = fileURLToPath(new URL('..', import.meta.url));

/** The minified bundle and its gzip size in bytes. */
export async function bundle() {
  const out = await build({ entryPoints: [`${root}src/index.ts`], bundle: true, minify: true, format: 'iife', globalName: 'JuiceRum',
    platform: 'browser', target: 'es2020', write: false, legalComments: 'none' });
  const code = out.outputFiles[0].contents;
  return { code, gzip: gzipSync(code, { level: 9 }).length };
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
  const { code, gzip } = await bundle();
  mkdirSync(`${root}dist`, { recursive: true });
  writeFileSync(`${root}dist/observability-rum.min.js`, code);
  const line = `@juice-js/observability-rum: ${code.length} bytes minified, ${gzip} bytes min+gzip (budget ${budget})`;
  console.log(line);
  if (process.env.GITHUB_STEP_SUMMARY) appendFileSync(process.env.GITHUB_STEP_SUMMARY, `${line}\n`);
  if (gzip > budget) { console.error('over the size budget'); process.exit(1); }
}
