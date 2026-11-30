// See check-stable-pins.sh.
import { readFileSync, readdirSync, existsSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';

const [tag = '', root = '.'] = process.argv.slice(2);
const num = '(?:0|[1-9][0-9]*)';
const tagRe = new RegExp(`^(api|console)-(${num}\\.${num}\\.${num})(-[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?$`);
const m = tagRe.exec(tag);
if (!m) { console.error(`check-stable-pins: '${tag}' is not api-X.Y.Z[-label] or console-X.Y.Z[-label]`); process.exit(2); }
if (m[3]) { console.log(`${tag} is a prerelease: pins not checked`); process.exit(0); }

// Generated or foreign folders, by name anywhere (a restore or a build makes them); and by path from the repo root only the repo's own build output and the
// test fixtures: a folder merely called "build" or "fixtures" elsewhere is scanned, so a pin can't hide in one.
const skip = new Set(['node_modules', 'bin', 'obj', 'dist', '.angular', '.git']);
const skipPaths = new Set(['build', '.claude', 'tools/gate/fixtures', 'deploy/local/scale/fixtures']);
function* walk(dir) {
  for (const name of readdirSync(dir)) {
    if (skip.has(name)) continue;
    const p = join(dir, name);
    if (skipPaths.has(relative(root, p).replaceAll('\\', '/'))) continue;
    if (statSync(p).isDirectory()) yield* walk(p); else yield p;
  }
}
const bad = [];
const here = p => relative(root, p).replaceAll('\\', '/');
// A NuGet version a release may use: plain 2-4 part numbers, or the same in [exact] brackets. Anything else (a label in any case, a
// $(Variable) that can't be read here, a floating 1.*, a range) is refused.
const plainNuget = /^\[?[0-9]+(\.[0-9]+){1,3}\]?$/;

for (const file of walk(root)) {
  if (!/\.(props|csproj|targets)$/i.test(file)) continue;
  // CRLF files, and the XML declaration (its version="1.0" is not a package).
  const text = readFileSync(file, 'utf8').replace(/\r/g, '').replace(/<\?xml[^>]*\?>/i, '');
  // Double or single quotes, with space (or a line break) around the "=".
  const pins = [...text.matchAll(/\b(Version|VersionOverride)\s*=\s*(["'])(.*?)\2/gis)].map(x => [x[1], x[3].trim()])
    .concat([...text.matchAll(/<(Version|VersionOverride)>\s*([^<]*?)\s*<\/\1>/gi)].map(x => [x[1], x[2]]));
  for (const [kind, v] of pins) {
    if (!plainNuget.test(v)) bad.push(`${here(file)}: ${kind}="${v}" is not a stable, literal version`);
  }
}

const jsPkg = /^@juice-js\//;
const plainNpm = /^[\^~]?[0-9]+\.[0-9]+\.[0-9]+$/;
const exactNpm = /^[0-9]+\.[0-9]+\.[0-9]+$/;
const consoleDir = join(root, 'console');
if (existsSync(consoleDir)) {
  for (const file of walk(consoleDir)) {
    if (!file.endsWith('package.json')) continue;
    let pkg;
    try { pkg = JSON.parse(readFileSync(file, 'utf8').replace(/^﻿/, '')); } catch { bad.push(`${here(file)}: not valid JSON`); continue; }
    for (const section of ['dependencies', 'devDependencies', 'peerDependencies', 'optionalDependencies']) {
      for (const [name, spec] of Object.entries(pkg[section] ?? {})) {
        if (jsPkg.test(name) && !plainNpm.test(String(spec).trim())) bad.push(`${here(file)}: ${section} ${name} "${spec}" is not a stable X.Y.Z (or ^X.Y.Z, ~X.Y.Z)`);
      }
    }
  }
  const lock = join(consoleDir, 'package-lock.json');
  if (existsSync(lock)) {
    const j = JSON.parse(readFileSync(lock, 'utf8'));
    for (const [path, e] of Object.entries(j.packages ?? {})) {
      const name = path.replace(/^.*node_modules\//, '');
      if (jsPkg.test(name) && !exactNpm.test(String(e.version ?? ''))) bad.push(`console/package-lock.json: ${name} resolves to "${e.version}"`);
    }
  }
}

if (bad.length) {
  console.error(bad.join('\n'));
  console.error(`::error::${tag} is a stable tag but ${bad.length} pin(s) are not stable. A stable core pins no prerelease: release the dependency's stable version first (for the Juice.Notifications alphas that is Notifications 0.2.0, owner action O1), then pin it.`);
  process.exit(1);
}
console.log(`${tag}: every pin is stable`);
