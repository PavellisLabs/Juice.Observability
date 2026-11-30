// node --test tools/docs/check-doc-links.test.mjs
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { anchors, checkFeatures, checkLinks, readmeFeatures, slug } from './check-doc-links.mjs';

function repo(files) {
  const root = mkdtempSync(join(tmpdir(), 'doc-links-'));
  for (const [name, text] of Object.entries(files)) {
    mkdirSync(dirname(join(root, name)), { recursive: true });
    writeFileSync(join(root, name), text);
  }
  return root;
}
const reasons = root => checkLinks(root).map(p => `${p.target}: ${p.reason}`);

test('mixed-case anchor, trailing slash, ./ and ../ resolve', () => {
  const root = repo({
    'README.md': '# Title\n[a](docs/guide.md#The-Second-Part) [b](./docs/) [c](docs/) [d](docs/sub/../guide.md) [e](#title)\n',
    'docs/guide.md': '# Guide\n\n## The second part\n[up](../README.md#Title) [same](./guide.md#guide)\n',
  });
  try { assert.deepEqual(reasons(root), []); } finally { rmSync(root, { recursive: true, force: true }); }
});

test('a link inside code is ignored', () => {
  const root = repo({ 'README.md': 'Use `[x](missing.md)` here.\n\n```\n[y](also-missing.md)\n```\n\n    plain\n' });
  try { assert.deepEqual(reasons(root), []); } finally { rmSync(root, { recursive: true, force: true }); }
});

test('a missing file and a missing anchor fail', () => {
  const root = repo({
    'README.md': '[a](docs/nope.md) [b](docs/guide.md#nothing) [c](#absent)\n',
    'docs/guide.md': '# Guide\n',
  });
  try {
    assert.deepEqual(reasons(root), ['docs/nope.md: file not found', 'docs/guide.md#nothing: anchor not found', '#absent: anchor not found']);
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test('a link out of the repository, and an external one', () => {
  const root = repo({ 'README.md': '[a](../outside.md) [b](https://example.com/x.md#y) [c](mailto:a@b.c)\n' });
  try { assert.deepEqual(reasons(root), ['../outside.md: points outside the repository']); } finally { rmSync(root, { recursive: true, force: true }); }
});

test('repeated headings get a numbered anchor, and slugs follow GitHub', () => {
  assert.equal(slug('The `Agents:Enabled` refusal (2.0)'), 'the-agentsenabled-refusal-20');
  assert.deepEqual([...anchors('# A\n## A\n## A\n')].sort(), ['a', 'a-1', 'a-2']);
});

test('README features must be named in public-core.md', () => {
  const files = {
    'README.md': '# T\n\n## Features\n\n- **Health**: x\n- **Silences**: y\n\n## Other\n- **Not a feature**\n',
    'docs/public-core.md': '# What is in the public core\n\n| Health | ok |\n',
  };
  assert.deepEqual(readmeFeatures(files['README.md']), ['Health', 'Silences']);
  const root = repo(files);
  try { assert.deepEqual(checkFeatures(root).map(p => p.target), ['Silences']); } finally { rmSync(root, { recursive: true, force: true }); }
});
