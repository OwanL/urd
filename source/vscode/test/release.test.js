'use strict';

const assert = require('node:assert/strict');
const test = require('node:test');
const { latestAsset } = require('../runtime/release.js');

const targets = ['linux-x64', 'osx-arm64', 'win-x64'];

function release(version, day) {
  const assets = targets.map((target, index) => {
    const name = `Urd-${target}-${version}.${target === 'win-x64' ? 'zip' : 'tar.gz'}`;
    return {
      name, state: 'uploaded', size: 100 + index, digest: `sha256:${String(index).repeat(64)}`,
      browser_download_url: `https://github.com/OwanL/urd/releases/download/v${version}/${name}`,
    };
  });
  return {
    draft: false, prerelease: version.includes('-'), tag_name: `v${version}`, assets,
    published_at: `2026-12-0${day}T00:00:00Z`,
  };
}

test('resolves the newest published release for each desktop, including previews after stable', async t => {
  const stable = release('1.0.0', 2);
  const preview = release('1.1.0-preview.10', 3);
  const releases = [stable, { ...release('1.2.0', 5), draft: true }, preview, release('1.1.0-preview.9', 1)];
  t.mock.method(globalThis, 'fetch', async (url, options) => {
    const api = new URL(url);
    assert.equal(api.origin + api.pathname, 'https://api.github.com/repos/OwanL/urd/releases');
    assert.equal(options.redirect, 'error');
    return Response.json(releases);
  });
  for (const [index, target] of targets.entries()) {
    const asset = await latestAsset(target);
    assert.equal(asset.url, preview.assets[index].browser_download_url);
    assert.equal(asset.size, 100 + index);
    assert.equal(asset.sha256, String(index).repeat(64));
  }
  releases.push(release('1.1.0', 4));
  assert.equal((await latestAsset('linux-x64')).url, releases.at(-1).assets[0].browser_download_url);
});

test('does not substitute an older release or use ambiguous, incomplete or untrusted assets', async t => {
  const current = release('1.0.0', 2);
  const asset = current.assets[0];
  let response;
  t.mock.method(globalThis, 'fetch', async () => Response.json(response));
  for (const assets of [
    [], [asset, asset], [{ ...asset, name: '../Urd.tar.gz' }], [{ ...asset, state: 'new' }],
    [{ ...asset, digest: null }], [{ ...asset, digest: `sha256:${'g'.repeat(64)}` }],
    [{ ...asset, size: 0 }], [{ ...asset, size: 1.5 }],
    [{ ...asset, browser_download_url: asset.browser_download_url.replace('OwanL', 'Other') }],
    [{ ...asset, browser_download_url: asset.browser_download_url.replace('github.com', 'example.org') }],
  ]) {
    response = [{ ...current, assets }, release('0.9.0', 1)];
    await assert.rejects(latestAsset('linux-x64'), /release|archive/i);
  }
  for (const invalid of [[], {}, [{ ...current, published_at: null }], [{ ...current, tag_name: 'v../other' }]]) {
    response = invalid;
    await assert.rejects(latestAsset('linux-x64'), /release/i);
  }
});

test('rate limiting and invalid API responses explain a failed first install', async t => {
  const request = t.mock.method(globalThis, 'fetch', async () => new Response(null, {
    status: 403, headers: { 'x-ratelimit-remaining': '0' },
  }));
  await assert.rejects(latestAsset('linux-x64'), /GitHub.*limit/);
  request.mock.mockImplementation(() => new Response('<html>'));
  await assert.rejects(latestAsset('linux-x64'), /Invalid Urd release list/);
});
