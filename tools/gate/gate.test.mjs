// node --test tools/gate/*.test.mjs   (tools/gate/selftest.sh runs this): fixtures for the four gate scripts, built in temp folders.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, writeFileSync, rmSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const script = n => join(here, n);
const run = (file, args = [], env = {}) => spawnSync('bash', [script(file), ...args], { encoding: 'utf8', env: { ...process.env, ...env } });
const tmp = () => mkdtempSync(join(tmpdir(), 'gate-'));
const put = (root, rel, text) => { const p = join(root, rel); mkdirSync(dirname(p), { recursive: true }); writeFileSync(p, text, { mode: 0o755 }); return p; };

// ── check-stable-pins ──
const props = v => `<Project><ItemGroup><PackageVersion Include="X" Version="${v}" /></ItemGroup></Project>`;
const pkg = dep => JSON.stringify({ name: 'c', dependencies: dep });
function pins(version, dep = { '@juice-js/x': '1.0.0' }, eol = '\n') {
  const r = tmp();
  put(r, 'Directory.Packages.props', props(version).replaceAll('><', `>${eol}<`));
  put(r, 'console/package.json', pkg(dep));
  return r;
}
test('Stable_tag_refuses_prerelease_pin', () => {
  for (const [what, root] of [
    ['-alpha.73', pins('0.2.0-alpha.73')],
    ['upper-case -ALPHA', pins('0.2.0-ALPHA.73')],
    ['a $(Var) version', pins('$(NotificationsVersion)')],
    ['a CRLF props file', pins('0.2.0-rc.1', undefined, '\r\n')],
    ['a caret range with a label', pins('1.0.0', { '@juice-js/x': '^0.2.0-alpha.75' })],
    ['a tilde range with a label', pins('1.0.0', { '@juice-js/x': '~0.2.0-alpha.75' })],
    ['a dist-tag', pins('1.0.0', { '@juice-js/x': 'next' })],
    ['a float with any label', pins('1.*-*')],
    ['a float with a prerelease label', pins('1.0.*-alpha.*')],
    ['a bare *', pins('*')],
    ['a range', pins('[1.0,2.0)')],
  ]) {
    const r = run('check-stable-pins.sh', ['api-2.0.0', root]);
    assert.equal(r.status, 1, `${what}: ${r.stdout}${r.stderr}`);
    rmSync(root, { recursive: true, force: true });
  }
});
test('Stable_pins_pass_and_a_prerelease_tag_allows_prerelease_pins', () => {
  const ok = pins('1.2.3', { '@juice-js/x': '^1.0.0' });
  assert.equal(run('check-stable-pins.sh', ['console-2.0.0', ok]).status, 0);
  for (const float of ['1.*', '10.15.*']) assert.equal(run('check-stable-pins.sh', ['api-2.0.0', pins(float)]).status, 0, `${float} floats to stable only`);
  const alpha = pins('0.2.0-alpha.73');
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0-rc.1', alpha]).status, 0);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0-RC.1', alpha]).status, 0);
  assert.equal(run('check-stable-pins.sh', ['v2.0.0', alpha]).status, 2);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0 ', alpha]).status, 2);
});
test('A_locked_juice_package_must_be_stable_too', () => {
  const r = pins('1.0.0');
  put(r, 'console/package-lock.json', JSON.stringify({ packages: { 'node_modules/@juice-js/x': { version: '1.0.0-alpha.1' } } }));
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0', r]).status, 1);
});

test('Quoting_and_spacing_of_a_version_attribute_cannot_hide_a_prerelease', () => {
  for (const text of [
    `<Project><ItemGroup><PackageVersion Include='Juice.Notifications' Version='0.2.0-alpha.73' /></ItemGroup></Project>`,
    `<Project><ItemGroup><PackageVersion Include="X" Version = "0.2.0-alpha.73" /></ItemGroup></Project>`,
    `<Project><ItemGroup><PackageVersion Include="X" Version\n  =\n  '0.2.0-alpha.73' /></ItemGroup></Project>`,
    `<Project><ItemGroup><PackageVersion Include="X" version="0.2.0-alpha.73" /></ItemGroup></Project>`,
  ]) {
    const r = tmp(); put(r, 'Directory.Packages.props', text);
    assert.equal(run('check-stable-pins.sh', ['api-2.0.0', r]).status, 1, text);
    assert.equal(run('gate1-state.sh', [r]).stdout.trim(), 'pending', text);
  }
  const ok = tmp(); put(ok, 'Directory.Packages.props', `<Project><ItemGroup><PackageVersion Include='X' Version = '1.2.3' /></ItemGroup></Project>`);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0', ok]).status, 0);
});
test('A_property_pin_is_checked_by_every_value_it_can_take', () => {
  const ref = (groups, pin = '$(XVersion)') => {
    const r = tmp();
    put(r, 'Directory.Build.props', `<Project>\n${groups}\n</Project>`);
    put(r, 'src/x.csproj', `<Project><ItemGroup><PackageReference Include="X" Version="${pin}" /></ItemGroup></Project>`);
    return run('check-stable-pins.sh', ['api-2.0.0', r]).status;
  };
  const suffix = cond => `<PropertyGroup><Suffix Condition="${cond}">-alpha.*</Suffix><XVersion>1.2.3$(Suffix)</XVersion></PropertyGroup>`;
  for (const [what, groups, pin, want] of [
    ['a stable property', '<PropertyGroup><XVersion>1.2.3</XVersion></PropertyGroup>', undefined, 0],
    ['a prerelease property', '<PropertyGroup><XVersion>1.2.3-alpha.1</XVersion></PropertyGroup>', undefined, 1],
    ['one framework group with a prerelease', `<PropertyGroup Condition="'$(TargetFramework)' == 'net8.0'"><XVersion>1.2.3</XVersion></PropertyGroup>
      <PropertyGroup Condition="'$(TargetFramework)' == 'net9.0'"><XVersion>1.2.3-rc.1</XVersion></PropertyGroup>`, undefined, 1],
    ['a property through another', '<PropertyGroup><Base>1.2</Base><XVersion>$(Base).3</XVersion></PropertyGroup>', undefined, 0],
    ['a suffix only for builds without CI', suffix(`'$(Suffix)' == '' And '$(CI)' == ''`), undefined, 0],
    ['a whole group only for builds without CI', `<PropertyGroup Condition="'$(CI)' == ''"><XVersion>1.0.0-alpha.1</XVersion></PropertyGroup>
      <PropertyGroup><XVersion>1.2.3</XVersion></PropertyGroup>`, undefined, 0],
    ['a suffix a CI build can also get (Or)', suffix(`'$(CI)' == '' Or '$(Local)' == 'true'`), undefined, 1],
    ['a suffix under another condition', suffix(`'$(Configuration)' == 'Debug'`), undefined, 1],
    ['an unknown property', '<PropertyGroup><Other>1.2.3</Other></PropertyGroup>', undefined, 1],
    ['a property that refers to itself', '<PropertyGroup><XVersion>$(XVersion)</XVersion></PropertyGroup>', undefined, 1],
  ]) assert.equal(ref(groups, pin), want, what);
});
test('An_or_range_is_stable_only_when_every_alternative_is', () => {
  assert.equal(run('check-stable-pins.sh', ['console-2.0.0', pins('1.0.0', { '@juice-js/x': '^2.0.1 || ^3.0.0' })]).status, 0);
  assert.equal(run('check-stable-pins.sh', ['console-2.0.0', pins('1.0.0', { '@juice-js/x': '^2.0.1 || ^3.0.0-alpha.1' })]).status, 1);
  assert.equal(run('check-stable-pins.sh', ['console-2.0.0', pins('1.0.0', { '@juice-js/x': '^2.0.1 || next' })]).status, 1);
});
test('Only_the_repos_own_build_output_and_fixtures_are_skipped_by_path', () => {
  const alpha = props('0.2.0-alpha.1');
  const nested = pins('1.0.0'); put(nested, 'src/build/Directory.Packages.props', alpha);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0', nested]).status, 1, 'a build folder below the root is scanned');
  const fx = pins('1.0.0'); put(fx, 'src/fixtures/x.props', alpha);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0', fx]).status, 1, 'so is a fixtures folder below the root');
  const own = pins('1.0.0'); put(own, 'build/obj/x.props', alpha); put(own, 'tools/gate/fixtures/x.props', alpha);
  assert.equal(run('check-stable-pins.sh', ['api-2.0.0', own]).status, 0, 'the root build/ and tools/gate/fixtures are skipped');
});

// ── image-reuse: only an image that already verifies as this workflow's, at this commit, is reused; nothing is ever signed here ──
function reuse(digest, { cosignOk = true, ghOk = true } = {}) {
  const d = tmp();
  put(d, 'calls.log', '');
  put(d, "cosign", `#!/usr/bin/env bash\necho "cosign $*" >> "${d}/calls.log"\n${cosignOk ? 'exit 0' : 'exit 1'}\n`);
  put(d, 'gh', `#!/usr/bin/env bash\necho "gh $*" >> "${d}/calls.log"\n${ghOk ? 'exit 0' : 'exit 1'}\n`);
  const r = run('image-reuse.sh', ['ghcr.io/x/y', digest], { COSIGN: `${d}/cosign`, GH: `${d}/gh`, GITHUB_SHA: 'abc123', OIDC_ISSUER: 'iss', IDENTITY_REGEX: 'id' });
  return { ...r, calls: readFileSync(join(d, 'calls.log'), 'utf8') };
}
const digest = 'sha256:' + 'a'.repeat(64);
test('Image_reuse_builds_when_there_is_no_image', () => {
  const r = reuse(''); assert.equal(r.status, 0); assert.equal(r.stdout.trim(), 'build'); assert.equal(r.calls, '');
});
test('Image_reuse_accepts_only_an_image_that_verifies_for_this_commit', () => {
  const r = reuse(digest);
  assert.equal(r.status, 0); assert.equal(r.stdout.trim(), 'reuse');
  assert.match(r.calls, /cosign verify ghcr\.io\/x\/y@sha256:a+ .*--certificate-github-workflow-sha abc123/);
  assert.doesNotMatch(r.calls, /cosign sign|cosign attest/);
});
test('Image_reuse_refuses_a_foreign_image_with_a_forged_revision_and_never_signs', () => {
  // The pusher's labels and annotations say anything; what counts is the signature of this workflow at this commit.
  for (const opts of [{ cosignOk: false }, { ghOk: false }]) {
    const r = reuse(digest, opts);
    assert.equal(r.status, 1, JSON.stringify(opts)); assert.equal(r.stdout.trim(), '');
    assert.match(r.stderr, /not blessed, signed or retagged/);
    assert.doesNotMatch(r.calls, /cosign sign|cosign attest/);
  }
  assert.equal(reuse('latest').status, 2);
});
test('The_image_job_reuses_only_through_image_reuse_and_signs_only_what_it_built', async () => {
  const { readFileSync: rf } = await import('node:fs');
  const release = rf(join(here, '..', '..', '.github', 'workflows', 'release.yml'), 'utf8');
  const image = release.slice(release.indexOf('  image:'), release.indexOf('  image-dryrun:'));
  assert.match(image, /image-reuse\.sh/);
  assert.doesNotMatch(image, /org\.opencontainers\.image\.revision"\]\?\?/, 'the revision label is not trusted');
  assert.match(image, /cosign sign --yes "\$IMAGE@\$BUILT"/);
  assert.equal([...image.matchAll(/cosign sign/g)].length, 1);
  assert.match(image, /concurrency:\n\s+group: release-image\n\s+cancel-in-progress: false/);
  assert.match(image, /--certificate-github-workflow-sha "\$GITHUB_SHA"/);
});
test('Workflows_grant_nothing_by_default_and_pin_the_actions_of_the_release_jobs', async () => {
  const { readFileSync: rf } = await import('node:fs');
  const wf = f => rf(join(here, '..', '..', '.github', 'workflows', f), 'utf8');
  for (const f of ['build.yml', 'release.yml']) assert.match(wf(f), /^permissions: \{\}$/m, f);
  const build = wf('build.yml');
  assert.doesNotMatch(build, /^\s*packages: write/m);
  // every job of build.yml names its permissions
  const jobs = build.slice(build.indexOf('\njobs:')).split(/\n  (?=[a-z-]+:\n)/).slice(1);
  for (const j of jobs) assert.match(j, /permissions:/, j.split('\n')[0]);
  const release = wf('release.yml');
  assert.doesNotMatch(release, /uses: [^\n#]*@v\d/);
  // build.yml pins by commit SHA too; only our own org's shared-workflows may stay on a ref
  const external = [...build.matchAll(/^\s*(?:- )?uses: (\S+)/gm)].map(m => m[1]).filter(u => !u.startsWith('PavellisLabs/shared-workflows/'));
  assert.ok(external.length > 0);
  for (const u of external) assert.match(u, /^[\w.-]+\/[\w./-]+@[0-9a-f]{40}$/, `${u} is not pinned to a commit SHA`);
  assert.equal([...release.matchAll(/^\s*packages: write/gm)].length, 1);
});

// ── Gate 1: pending passes with a warning, ready does the real build, a stable tag needs ready ──
test('Gate1_state_is_pending_with_a_prerelease_pin_and_ready_with_stable_pins', () => {
  const pending = run('gate1-state.sh', [pins('0.2.0-alpha.73')]);
  assert.equal(pending.status, 0); assert.equal(pending.stdout.trim(), 'pending'); assert.match(pending.stderr, /alpha\.73/);
  assert.equal(run('gate1-state.sh', [pins('0.2.0-alpha.73', { '@juice-js/x': '^1.0.0' })]).stdout.trim(), 'pending');
  assert.equal(run('gate1-state.sh', [pins('1.0.0', { '@juice-js/x': '0.2.0-alpha.75' })]).stdout.trim(), 'pending');
  assert.equal(run('gate1-state.sh', [pins('1.2.3', { '@juice-js/x': '^1.0.0' })]).stdout.trim(), 'ready');
});
test('Workflows_wire_gate1_both_ways', async () => {
  const { readFileSync } = await import('node:fs');
  const read = f => readFileSync(join(here, '..', '..', '.github', 'workflows', f), 'utf8');
  const build = read('build.yml'), release = read('release.yml');
  // build.yml: the state step warns and writes the summary; every real step waits for ready.
  assert.match(build, /::warning::\$msg/); assert.match(build, /GITHUB_STEP_SUMMARY/);
  const job = build.slice(build.indexOf('  public-build:'), build.indexOf('  gate-tools:'));
  const steps = job.split('\n      - ').slice(1).filter(s => !/^name: Where Gate 1 stands|^uses: actions\/checkout/.test(s));
  assert.ok(steps.length >= 8);
  for (const s of steps) assert.match(s, /state\.outputs\.state == 'ready'/, s.split('\n')[0]);
  // release.yml: Gate 1 pending fails hard for every tag (rc too); nuget and the image wait for the gate; nuget carries no GitHub Packages credential.
  const gate = release.slice(release.indexOf('  gate1:'), release.indexOf('  nuget:'));
  assert.match(gate, /"\$state" != ready[\s\S]*?::error::[\s\S]*?exit 1/);
  assert.doesNotMatch(gate, /::warning::/); assert.doesNotMatch(gate, /\$VERSION" != \*-\*/);
  const nuget = release.slice(release.indexOf('  nuget:'), release.indexOf('  image:'));
  assert.doesNotMatch(nuget, /GIT_HUB_PAT|GITHUB_PACKAGE_TOKEN|secrets\.(?!NUGET_USER)/);
  assert.match(release, /nuget:\n    needs: \[check, gate1\]/); assert.match(release, /image:\n    needs: \[check, gate1, nuget\]/);
});

// ── image-tags ──
const tags = (...a) => run('image-tags.sh', a);
test('Image_tags', () => {
  assert.equal(tags('2.0.0').stdout.trim(), '2.0.0 2.0 2 latest');
  assert.equal(tags('2.0.0-rc.1', '1.3.1').stdout.trim(), '2.0.0-rc.1');
  assert.equal(tags('2.0.1', '2.1.0 2.0.0').stdout.trim(), '2.0.1 2.0');
  assert.equal(tags('2.0.1', '2.0.5').stdout.trim(), '2.0.1');
  assert.equal(tags('2.0.0', '2.0.0').stdout.trim(), '2.0.0 2.0 2 latest', 'a rerun of the newest keeps its tags');
  assert.equal(tags('1.4.0', '2.0.0', '1.3.1').stdout.trim(), '1.4.0 1.4 1');
  assert.equal(tags('2.0.0', '3.0.0-rc.1').stdout.trim(), '2.0.0 2.0 2 latest', 'a prerelease is not newer');
});
test('Image_tags_refuses_non_canonical_versions', () => {
  for (const v of ['API-2.0.0', 'v2.0.0', '2.0.0+meta', '2.0.0 ', ' 2.0.0', '02.0.0', '2.0', '']) assert.equal(tags(v).status, 2, JSON.stringify(v));
  assert.equal(tags('2.0.0', 'garbage').status, 2, 'a listing that cannot be read is not "nothing newer"');
});

// ── parity-union ──
const trx = results => `<?xml version="1.0"?><TestRun><Results>${results.map(([n, o]) => `<UnitTestResult testName="${n}" outcome="${o}" />`).join('')}</Results></TestRun>`;
function parityRoot(results) { const r = tmp(); put(r, 'trx/a.trx', trx(results)); put(r, 'baseline.txt', 'A.One\nA.Theory\nA.Two\n'); put(r, 'retired.txt', '# none\n'); put(r, 'parity.txt', ''); return r; }
const parity = (r, env = {}) => run('parity-union.sh', [join(r, 'baseline.txt'), join(r, 'trx'), '--', join(r, 'parity.txt')], { RETIRED: join(r, 'retired.txt'), ...env });
test('Parity_name_missing_everywhere_fails', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  const res = parity(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /MISSED A\.Two/);
});
test('Parity_accepts_private_list_and_retired_with_reason', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  put(r, 'parity.txt', 'A.Two\tpro\n');
  assert.equal(parity(r).status, 0);
  put(r, 'parity.txt', ''); put(r, 'retired.txt', 'A.Two\tmoved and tested again in the module under another name\n');
  assert.equal(parity(r).status, 0);
});
test('Retired_without_reason_fails', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  put(r, 'retired.txt', 'A.Two\n');
  const res = parity(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /no reason/);
  put(r, 'retired.txt', 'A.Two\t   \n'); assert.equal(parity(r).status, 1);
});
test('Theory_rows_match_by_prefix_with_args', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(a: 1, b: "x.y")', 'Passed'], ['Ns.A.Theory(a: 2, b: "z")', 'Passed']]);
  assert.equal(parity(r).status, 0);
  const f = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(a: 1)', 'Passed'], ['Ns.A.Theory(a: 2)', 'Failed']]);
  assert.equal(parity(f).status, 1, 'one failed row fails the theory');
});
test('A_display_named_theory_is_keyed_by_its_method', () => {
  const def = (id, cls) => `<UnitTest name="x" id="${id}"><Execution id="e"/><TestMethod className="${cls}" name="Theory" /></UnitTest>`;
  const row = (id, name, o) => `<UnitTestResult testName="${name}" testId="${id}" outcome="${o}" />`;
  const build = second => {
    const r = parityRoot([]);
    put(r, 'trx/a.trx', `<TestRun><Results>${row('1', 'Shows a sentence(x: 1)', 'Passed')}${row('2', 'Shows a sentence(x: 2)', second)}${row('3', 'Ns.A.One', 'Passed')}${row('4', 'Ns.A.Two', 'Passed')}</Results>` +
      `<TestDefinitions>${def('1', 'Ns.A')}${def('2', 'Ns.Outer+A')}</TestDefinitions></TestRun>`);
    return r;
  };
  assert.equal(parity(build('Passed')).status, 0, 'two passing rows map to A.Theory; a nested class keeps its innermost name');
  assert.equal(parity(build('Failed')).status, 1, 'one failed row fails the method');
});
test('Strict_skip_fails', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed'], ['Ns.A.Two', 'NotExecuted']]);
  put(r, 'parity.txt', ''); put(r, 'retired.txt', '');
  assert.equal(parity(r).status, 1, 'a skip alone passes nothing');
  const rows = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed'], ['Ns.A.Theory(x: 2)', 'NotExecuted']]);
  assert.equal(parity(rows).status, 0);
  assert.equal(parity(rows, { STRICT: '1' }).status, 1);
});
test('A_failure_anywhere_is_a_miss_even_if_a_parity_list_has_the_name', () => {
  const r = parityRoot([['Ns.A.One', 'Failed'], ['Ns.A.Two', 'Passed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  put(r, 'parity.txt', 'A.One\tpro\n');
  assert.equal(parity(r).status, 1);
});
test('A_dir_with_no_trx_is_bad_input', () => {
  const r = parityRoot([]); put(r, 'empty/x.txt', '');
  const res = run('parity-union.sh', [join(r, 'baseline.txt'), join(r, 'empty'), '--', join(r, 'parity.txt')], { RETIRED: join(r, 'retired.txt') });
  assert.equal(res.status, 2);
});
test('Parity_list_writes_what_passed', () => {
  const r = parityRoot([['Ns.A.One', 'Passed'], ['Ns.A.Two', 'Failed'], ['Ns.A.Theory(x: 1)', 'Passed']]);
  const res = run('parity-union.sh', ['--list', 'pro', join(r, 'trx')]);
  assert.equal(res.stdout, 'A.One\tpro\nA.Theory\tpro\n');
});

// ── moved-residue ──
function residueRoot(files, allow = '') {
  const r = tmp();
  put(r, 'names.txt', '# names\nSloEndpoints\nSloBurn\n'); put(r, 'allow.txt', allow);
  for (const [p, t] of Object.entries(files)) put(r, p, t);
  return r;
}
const residue = r => run('moved-residue.sh', [r], { MOVED_NAMES: join(r, 'names.txt'), MOVED_ALLOW: join(r, 'allow.txt') });
test('Residue_planted_moved_type_fails', () => {
  const r = residueRoot({ 'src/A/Planted.cs': 'public class SloEndpoints { }\n' });
  const res = residue(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /src\/A\/Planted\.cs:1: moved name SloEndpoints/);
});
test('Residue_is_a_whole_identifier_and_comments_are_allowed', () => {
  const r = residueRoot({ 'src/A/Ok.cs': 'var x = SloBurnRate;\n// SloEndpoints moved\n/// <see cref="SloEndpoints"/>\nvar y = 1; // SloBurn too\n' });
  assert.equal(residue(r).status, 0);
});
test('Residue_in_migration_designer_allowed', () => {
  const r = residueRoot({ 'src/Juice.Observability.Data/Migrations/2026_X.Designer.cs': 'b.Entity("SloEndpoints", x => { });\n' });
  assert.equal(residue(r).status, 0);
});
test('Residue_allowed_by_a_glob_with_a_reason', () => {
  const r = residueRoot({ 'src/Data/CoreMovedThings.cs': 'enum E { SloBurn }\n' }, 'CoreMoved*  SloBurn  the core records what moved\n');
  assert.equal(residue(r).status, 0);
});
test('Stale_allow_entry_fails', () => {
  const r = residueRoot({ 'src/A/Clean.cs': 'class C { }\n' }, 'Gone*.cs  SloBurn  was needed once\n');
  const res = residue(r);
  assert.equal(res.status, 1); assert.match(res.stderr, /stale/);
});
test('An_allowed_file_allows_only_the_names_listed', () => {
  const allow = 'src/A/Seam.cs  SloBurn  a public seam\n';
  assert.equal(residue(residueRoot({ 'src/A/Seam.cs': 'enum E { SloBurn }\n' }, allow)).status, 0);
  const r = residue(residueRoot({ 'src/A/Seam.cs': 'enum E { SloBurn }\nclass SloEndpoints { }\n' }, allow));
  assert.equal(r.status, 1); assert.match(r.stderr, /Seam\.cs:2: moved name SloEndpoints \(the allow list covers this file for other names only\)/);
  assert.equal(residue(residueRoot({ 'src/A/Seam.cs': 'class SloEndpoints { }\n' }, 'src/A/Seam.cs  *  anything, by choice\n')).status, 0);
});
test('An_allow_entry_names_a_moved_name_and_each_listed_name_must_be_used', () => {
  const files = { 'src/A/Seam.cs': 'enum E { SloBurn }\n' };
  assert.equal(residue(residueRoot(files, 'src/A/Seam.cs  NotMoved  x\n')).status, 1);
  const stale = residue(residueRoot(files, 'src/A/Seam.cs  SloBurn,SloEndpoints  both\n'));
  assert.equal(stale.status, 1); assert.match(stale.stderr, /SloEndpoints matches no use/);
});
test('Allow_entry_without_reason_fails', () => {
  const r = residueRoot({ 'src/A/X.cs': 'enum E { SloBurn }\n' }, 'X.cs\n');
  assert.equal(residue(r).status, 1);
});

// The gate1 step of release.yml, run for real with a stub gate1-state.sh: pending fails for a stable tag and for an rc tag alike; ready passes.
test('Release_gate1_step_fails_pending_for_rc_and_stable_tags', () => {
  const release = readFileSync(join(here, '..', '..', '.github', 'workflows', 'release.yml'), 'utf8').replace(/\r/g, '');
  const job = release.slice(release.indexOf('  gate1:'), release.indexOf('  nuget:'));
  const marker = '        run: |\n';
  const step = job.slice(job.indexOf(marker, job.indexOf('id: state')) + marker.length);
  const script = step.slice(0, step.indexOf('\n      - ')).split('\n').map(l => l.replace(/^          /, '')).join('\n');
  assert.match(script, /gate1-state\.sh/);
  for (const [state, version, want] of [['pending', '2.0.0-rc.1', 1], ['pending', '2.0.0', 1], ['pending', '2.0.0-beta.2', 1], ['', '2.0.0-rc.1', 1], ['ready', '2.0.0-rc.1', 0], ['ready', '2.0.0', 0]]) {
    const r = tmp(); put(r, 'tools/gate/gate1-state.sh', '#!/usr/bin/env bash\necho "${STUB_STATE}"\n'); put(r, 'out.txt', '');
    const res = spawnSync('bash', ['-c', script], { cwd: r, encoding: 'utf8', env: { ...process.env, VERSION: version, STUB_STATE: state, GITHUB_OUTPUT: join(r, 'out.txt'), GITHUB_STEP_SUMMARY: join(r, 'sum.txt') } });
    assert.equal(res.status, want, `${state || '(empty)'} ${version}: ${res.stdout}${res.stderr}`);
    if (want) assert.match(res.stdout + res.stderr, /::error::/);
    rmSync(r, { recursive: true, force: true });
  }
});

// ── make-baseline: braces inside literals and comments don't move the class in force ──
const git = (cwd, ...a) => spawnSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@t', ...a], { cwd, encoding: 'utf8' });
test('Baseline_tokenizer_ignores_braces_in_literals_and_comments', () => {
  const r = tmp();
  git(r, 'init', '-q');
  put(r, 'test/Juice.Observability.Tests/Tokenizer.cs', readFileSync(join(here, 'fixtures', 'Tokenizer.cs.txt'), 'utf8'));
  put(r, 'console/e2e/some-journey.mjs', ''); put(r, 'console/e2e/lib.mjs', '');
  git(r, 'add', '-A'); git(r, 'commit', '-q', '-m', 'x');
  const res = spawnSync('node', [script('make-baseline.mjs'), 'HEAD'], { cwd: r, encoding: 'utf8' });
  assert.equal(res.status, 0, res.stderr);
  const want = ['Tokenized.After_comments', 'Tokenized.After_nested', 'Tokenized.Brace_in_a_char', 'Tokenized.Brace_in_a_string', 'Tokenized.Interpolated',
    'Tokenized.Raw_strings', 'Tokenized.Verbatim_and_escaped', 'Nested.In_nested', 'Second.Of_second', 'journey:some-journey'];
  assert.deepEqual(res.stdout.trim().split('\n'), want.sort((a, b) => (a < b ? -1 : a > b ? 1 : 0)));
});

// ── moved-residue: only the Data project's Migrations folder (and no folder named build) is skipped ──
test('Residue_in_other_migrations_and_build_folders_fails', () => {
  for (const p of ['src/Other.Project/Migrations/Planted.cs', 'src/Juice.Observability.Api/Integrations/Migrations/Planted.cs', 'src/A/build/Planted.cs', 'console/build/planted.ts', 'deploy/build/planted.sh', 'src/A/Migrations/Sub/Planted.cs']) {
    const res = residue(residueRoot({ [p]: 'public class SloEndpoints { }\n' }));
    assert.equal(res.status, 1, p); assert.ok(res.stderr.includes(`${p}:1: moved name SloEndpoints`), res.stderr);
  }
});

// ── retry: three tries, 30 s then 60 s apart (scaled to 0 here); fails with the last status only when all three fail ──
function retry(failures, status = 7) {
  const d = tmp();
  put(d, 'flaky', `#!/usr/bin/env bash\nn=$(( $(cat "${d}/n" 2>/dev/null || echo 0) + 1 )); echo $n > "${d}/n"\n(( n > ${failures} )) || exit ${status}\n`);
  const r = run('retry.sh', [`${d}/flaky`], { RETRY_SLEEP: '0' });
  return { ...r, tries: Number(readFileSync(join(d, 'n'), 'utf8')) };
}
test('Retry_passes_on_the_first_success_and_does_not_run_again', () => {
  for (const [failures, tries] of [[0, 1], [1, 2], [2, 3]]) {
    const r = retry(failures);
    assert.equal(r.status, 0, `${failures} failures: ${r.stderr}`); assert.equal(r.tries, tries);
  }
});
test('Retry_fails_with_the_last_status_after_three_tries', () => {
  const r = retry(3);
  assert.equal(r.status, 7); assert.equal(r.tries, 3);
  assert.equal([...r.stderr.matchAll(/::warning::/g)].length, 2);
});
test('The_image_job_retries_every_sigstore_call', async () => {
  const release = readFileSync(join(here, '..', '..', '.github', 'workflows', 'release.yml'), 'utf8');
  const image = release.slice(release.indexOf('  image:'), release.indexOf('  # The standalone quickstart'));
  for (const call of image.matchAll(/^\s*(.*\b(?:cosign (?:sign|verify)|gh attestation verify)\b.*)$/gm)) {
    if (call[1].startsWith('echo') || call[1].startsWith('#')) continue;
    assert.match(call[1], /^bash tools\/gate\/retry\.sh /, call[1]);
  }
  assert.equal([...image.matchAll(/uses: actions\/attest-build-provenance/g)].length, 3, 'three attest tries');
});
