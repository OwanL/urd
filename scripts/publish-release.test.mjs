import test from 'node:test';
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { publishRelease } from './publish-release.mjs';

const revision = 'a'.repeat(40);
const version = '1.2.3-trial.1';
const archiveNames = version => [`Urd-win-x64-${version}.zip`, `Urd-linux-x64-${version}.tar.gz`, `Urd-osx-arm64-${version}.tar.gz`];
const archives = archiveNames(version);
const digest = bytes => createHash('sha256').update(bytes).digest('hex');

async function fixture(t, label = version) {
  const archives = archiveNames(label);
  const temp = await mkdtemp(join(tmpdir(), 'urd-publish-test-'));
  t.after(() => rm(temp, { recursive: true, force: true }));
  const directory = join(temp, label);
  await mkdir(directory);
  for (const name of archives) await writeFile(join(directory, name), `bytes of ${name}`);
  await writeFile(join(directory, 'REVISION'), `${revision}\n`);
  await writeFile(join(directory, 'SHA256SUMS'), archives.map(name => `${digest(`bytes of ${name}`)}  ${name}\n`).join(''));
  return directory;
}

function fake({ label = version, prerelease = true, existingTag = false, existingRelease = false, failUpload = false, badDigest = false, badTag = false, annotated = false } = {}) {
  const calls = [];
  let tagged = existingTag;
  let draft = existingRelease;
  let assets = [];
  const run = (file, args) => {
    calls.push([file, ...args]);
    if (file === 'git') return revision;
    if (args[0] === 'repo') return JSON.stringify({ nameWithOwner: 'owner/repo' });
    if (args[0] === 'api' && args.includes('--slurp')) return JSON.stringify([draft ? [{ tag_name: `v${label}`, name: `v${label}`, draft: true, prerelease, assets }] : []]);
    if (args[0] === 'api' && args.includes('--include')) {
      if (!tagged) throw Error('gh api failed: HTTP 404: Not Found');
      return `HTTP/2 200 OK\r\nContent-Type: application/json\r\n\r\n${JSON.stringify({ object: { type: annotated ? 'tag' : 'commit', sha: annotated ? 'c'.repeat(40) : badTag ? 'b'.repeat(40) : revision } })}`;
    }
    if (args[0] === 'api' && args[1]?.includes('/git/tags/')) return JSON.stringify({ object: { type: 'commit', sha: revision } });
    if (args[0] === 'api' && args.includes('POST')) { tagged = true; return '{}'; }
    if (args[0] === 'release' && args[1] === 'create') { draft = true; return ''; }
    if (args[0] === 'release' && args[1] === 'upload') {
      if (failUpload) throw Error('network failed');
      assets = args.slice(5).map(path => ({ name: path.split(/[\\/]/).at(-1), state: 'uploaded', digest: `sha256:${badDigest ? 'b'.repeat(64) : digest(readFileSync(path))}` }));
      return '';
    }
    if (args[0] === 'release' && args[1] === 'edit') return '';
    throw Error(`Unexpected call: ${args}`);
  };
  return { run, calls };
}

const edits = calls => calls.filter(call => call[1] === 'release' && call[2] === 'edit');

test('stages, verifies remote digests and publishes a prerelease at the exact new tag', async t => {
  const directory = await fixture(t);
  const { run, calls } = fake();
  const root = join(directory, '..');
  const releases = join(root, 'docs', 'releases');
  await mkdir(releases, { recursive: true });
  await writeFile(join(releases, `v${version}.md`), '## Changes\n\nNew sidebar.\n');
  assert.equal(await publishRelease(directory, { root, run }), `v${version}`);
  const createRef = calls.find(call => call.includes('repos/owner/repo/git/refs'));
  assert.ok(createRef.includes(`sha=${revision}`));
  assert.ok(createRef.includes(`ref=refs/tags/v${version}`));
  const create = calls.find(call => call[2] === 'create');
  assert.ok(create.includes('--draft') && create.includes('--prerelease') && create.includes('--verify-tag'));
  const notes = create[create.indexOf('--notes') + 1];
  assert.ok(notes.startsWith('## Changes\n\nNew sidebar.\n\n## Download Urd'));
  const repo = 'https://github.com/owner/repo';
  const downloads = `${repo}/releases/download/v${version}`;
  assert.ok(notes.includes(`Windows x64 | [Download .zip](${downloads}/${archives[0]}) | \`Start.exe\``));
  assert.ok(notes.includes(`Linux x64 | [Download .tar.gz](${downloads}/${archives[1]}) | \`./Start.sh\``));
  assert.ok(notes.includes(`macOS (Apple Silicon) | [Download .tar.gz](${downloads}/${archives[2]}) | \`./Start.sh\``));
  assert.ok(notes.includes(`(${repo}/blob/v${version}/README.md)`));
  assert.ok(notes.includes(`(${repo}/issues)`));
  assert.ok(notes.includes(`(${downloads}/SHA256SUMS)`));
  assert.match(notes, /preview builds are unsigned/);
  assert.equal(edits(calls).length, 1);
  assert.ok(!calls.flat().some(arg => arg.startsWith('--latest')));
});

test('stable versions publish only after verifying a stable draft', async t => {
  const label = '1.2.3';
  const directory = await fixture(t, label);
  const { run, calls } = fake({ label, prerelease: false });
  assert.equal(await publishRelease(directory, { run }), `v${label}`);
  const create = calls.find(call => call[2] === 'create');
  assert.ok(!create.includes('--prerelease'));
  const notes = create[create.indexOf('--notes') + 1];
  assert.ok(notes.includes(`/releases/download/v${label}/SHA256SUMS`));
  assert.match(notes, /unsigned/);
  assert.doesNotMatch(notes, /preview/i);
  const mismatch = fake({ label });
  await assert.rejects(publishRelease(directory, mismatch), /Remote draft/);
  assert.equal(edits(mismatch.calls).length, 0);
});

test('rejects invalid local inputs before calling gh', async t => {
  for (const corrupt of [
    async dir => writeFile(join(dir, archives[0]), 'changed'),
    async dir => writeFile(join(dir, 'REVISION'), 'a'.repeat(12)),
    async dir => writeFile(join(dir, 'SHA256SUMS'), `${digest('x')}  ../file\n`),
    async dir => rm(join(dir, archives[0])),
  ]) {
    const dir = await fixture(t);
    await corrupt(dir);
    const { run, calls } = fake();
    await assert.rejects(publishRelease(dir, { run }));
    assert.ok(calls.every(call => call[0] === 'git'));
  }
  const { run, calls } = fake();
  await assert.rejects(publishRelease('/tmp/not-a-version', { run }), /version/);
  assert.equal(calls.length, 0);
});

test('refuses an existing release or mismatched tag without mutation', async t => {
  const directory = await fixture(t);
  for (const options of [{ existingTag: true, badTag: true }, { existingRelease: true }]) {
    const { run, calls } = fake(options);
    await assert.rejects(publishRelease(directory, { run }), /already exists|does not point/);
    assert.ok(!calls.some(call => call.includes('POST') || call[2] === 'create'));
  }
});

test('reuses a matching lightweight or annotated tag without moving it', async t => {
  const directory = await fixture(t);
  for (const options of [{ existingTag: true }, { existingTag: true, annotated: true }]) {
    const { run, calls } = fake(options);
    assert.equal(await publishRelease(directory, { run }), `v${version}`);
    assert.ok(!calls.some(call => call.includes('POST')));
  }
});

test('network, tag and remote digest failures never publish and explain recovery', async t => {
  const directory = await fixture(t);
  for (const options of [{ failUpload: true }, { badDigest: true }, { badTag: true }]) {
    const { run, calls } = fake(options);
    await assert.rejects(publishRelease(directory, { run }), /Inspect GitHub before retrying/);
    assert.equal(edits(calls).length, 0);
  }
  assert.equal(await readFile(join(directory, 'REVISION'), 'utf8'), `${revision}\n`);
});
