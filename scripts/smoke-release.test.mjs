import { strict as assert } from 'node:assert';
import { test } from 'node:test';
import { nativeTarget } from './smoke-release.mjs';

import { parseChecksums } from './release-files.mjs';

const hash = 'a'.repeat(64);
test('native target selection rejects unsupported architectures', () => {
  assert.equal(nativeTarget('linux', 'x64'), 'linux-x64');
  assert.equal(nativeTarget('darwin', 'arm64'), 'osx-arm64');
  assert.equal(nativeTarget('win32', 'x64'), 'win-x64');
  assert.throws(() => nativeTarget('linux', 'arm64'), /Unsupported/);
});
test('checksum selection is exact and unambiguous', () => {
  const entry = `${hash}  Urd-linux-x64-v1.tar.gz`;
  assert.equal(parseChecksums(`${entry}\r\n`).get('Urd-linux-x64-v1.tar.gz'), hash);
  for (const text of [`${entry}\n${entry}`, `${hash}  ../Urd-linux-x64-v1.tar.gz`, 'bad checksum'])
    assert.throws(() => parseChecksums(text), /SHA256SUMS/);
});
