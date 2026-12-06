import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';

export function archiveName(target, version) {
  return `Urd-${target}-${version}.${target === 'win-x64' ? 'zip' : 'tar.gz'}`;
}

export async function checksum(file) {
  const hash = createHash('sha256');
  for await (const chunk of createReadStream(file)) hash.update(chunk);
  return hash.digest('hex');
}

export function parseChecksums(text) {
  const sums = new Map();
  for (const line of text.trimEnd().split(/\r?\n/)) {
    const entry = /^([0-9a-f]{64})  ([A-Za-z0-9.-]+)$/.exec(line);
    if (!entry || sums.has(entry[2])) throw Error('Invalid or duplicate entry in SHA256SUMS.');
    sums.set(entry[2], entry[1]);
  }
  return sums;
}
