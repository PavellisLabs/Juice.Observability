// The extra lag lines of a scale run (SCALE_EXTRA_LAGS, core 2.0 M6): workers the core doesn't know (a module's) whose lag the report judges like the built-in
// ones. The file is JSON: [{ "label": "SLO burn evaluation", "worker": "slos", "lineSeconds": 60 }, ...]
//   worker       the name in worker_heartbeats (what the platform's workers report), [a-z0-9._-] only
//   lineSeconds  how many seconds past its configured interval the worker may be behind (the §9 line is 60)
// The sample of a line is the oldest live row of that worker: now - last_ended_at - interval_seconds (sample.sh). A worker with no samples is a miss.
//   node scale/extra-lags.mjs <file>     exits 2 and says why when the file is not valid, 0 otherwise (scale/lib.sh calls it before anything starts)
import { readFileSync } from 'node:fs';

export function parseExtraLags(text) {
  let list;
  try { list = JSON.parse(text.replace(/^﻿/, '')); } catch (e) { throw new Error(`not valid JSON: ${e.message}`); }
  if (!Array.isArray(list) || list.length === 0) throw new Error('must be a non-empty JSON array');
  const seen = new Set();
  return list.map((e, i) => {
    const at = `entry ${i}`;
    if (!e || typeof e !== 'object') throw new Error(`${at}: not an object`);
    if (typeof e.label !== 'string' || !e.label.trim() || /[\r\n|]/.test(e.label)) throw new Error(`${at}: label must be a one-line string`);
    if (typeof e.worker !== 'string' || !/^[a-z0-9._-]{1,63}$/.test(e.worker)) throw new Error(`${at}: worker must match [a-z0-9._-]{1,63}`);
    if (typeof e.lineSeconds !== 'number' || !Number.isFinite(e.lineSeconds) || e.lineSeconds <= 0) throw new Error(`${at}: lineSeconds must be a positive number`);
    if (seen.has(e.worker)) throw new Error(`${at}: worker ${e.worker} is listed twice`);
    seen.add(e.worker);
    return { label: e.label.trim(), worker: e.worker, lineSeconds: e.lineSeconds };
  });
}

if (process.argv[1]?.endsWith('extra-lags.mjs')) {
  const file = process.argv[2];
  try {
    const entries = parseExtraLags(readFileSync(file, 'utf8'));
    console.log(entries.map((e, i) => `${i} ${e.worker}`).join('\n'));
  } catch (e) { console.error(`SCALE_EXTRA_LAGS ${file}: ${e.message}`); process.exit(2); }
}
