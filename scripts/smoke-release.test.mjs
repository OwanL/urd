import { strict as assert } from 'node:assert';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { parseChecksums } from './release-files.mjs';
import { claimWindowsSmokeRoot, nativeTarget } from './smoke-release.mjs';

const hash = 'a'.repeat(64);
test('native target selection rejects unsupported architectures', () => {
  assert.equal(nativeTarget('linux', 'x64'), 'linux-x64');
  assert.equal(nativeTarget('darwin', 'arm64'), 'osx-arm64');
  assert.equal(nativeTarget('win32', 'x64'), 'win-x64');
  assert.throws(() => nativeTarget('linux', 'arm64'), /Unsupported/);
});

test('Windows smoke claims a fresh default root only on disposable GitHub runners', async t => {
  const hosted = { GITHUB_ACTIONS: 'true', RUNNER_ENVIRONMENT: 'github-hosted' };
  for (const env of [{ RUNNER_ENVIRONMENT: 'github-hosted' }, { ...hosted, RUNNER_ENVIRONMENT: 'self-hosted' }])
    assert.equal(await claimWindowsSmokeRoot(env, () => assert.fail('queried Windows profile')), undefined);
  await assert.rejects(claimWindowsSmokeRoot(hosted, () => ''), /local application data/);
  const local = await mkdtemp(join(tmpdir(), 'urd-smoke-local-'));
  t.after(() => rm(local, { recursive: true, force: true }));
  assert.equal(await claimWindowsSmokeRoot(hosted, () => local), join(local, 'Urd'));
  await assert.rejects(claimWindowsSmokeRoot(hosted, () => local), { code: 'EEXIST' });
});

test('checksum selection is exact and unambiguous', () => {
  const entry = `${hash}  Urd-linux-x64-v1.tar.gz`;
  assert.equal(parseChecksums(`${entry}\r\n`).get('Urd-linux-x64-v1.tar.gz'), hash);
  for (const text of [`${entry}\n${entry}`, `${hash}  ../Urd-linux-x64-v1.tar.gz`, 'bad checksum'])
    assert.throws(() => parseChecksums(text), /SHA256SUMS/);
});
