'use strict';

// GitHub's /releases/latest endpoint omits previews. Use publication time, not
// tag order or the date of the commit that was packaged.
const releasesUrl = 'https://api.github.com/repos/OwanL/urd/releases?per_page=10';
const releaseTag = /^v(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$/;

class ReleaseUnavailable extends Error {}

async function publishedReleases(signal) {
  const timeout = AbortSignal.timeout(5000);
  try {
    const response = await fetch(releasesUrl, {
      headers: { Accept: 'application/vnd.github+json', 'User-Agent': 'Urd-VSCode' },
      redirect: 'error', signal: signal ? AbortSignal.any([signal, timeout]) : timeout,
    });
    if (response.ok) return await response.json();
    await response.body?.cancel();
    if (response.status === 429 || response.headers.get('x-ratelimit-remaining') === '0')
      throw new ReleaseUnavailable('GitHub’s request limit was reached. Try again later.');
    throw new ReleaseUnavailable(`Cannot check for Urd releases on GitHub (HTTP ${response.status}). Try again later.`);
  } catch (error) {
    signal?.throwIfAborted();
    if (error instanceof ReleaseUnavailable) throw error;
    if (error instanceof SyntaxError) throw new Error('Invalid Urd release list from GitHub.', { cause: error });
    throw new ReleaseUnavailable('Cannot check for Urd releases on GitHub. Check your connection.', { cause: error });
  }
}

async function latestAsset(target, signal) {
  const releases = await publishedReleases(signal);
  if (!Array.isArray(releases)) throw new Error('Invalid Urd release list from GitHub.');
  const latest = releases.filter(item => item?.draft === false && Number.isFinite(Date.parse(item.published_at)))
    .sort((a, b) => Date.parse(b.published_at) - Date.parse(a.published_at))[0];
  if (!latest || typeof latest.tag_name !== 'string' || !releaseTag.test(latest.tag_name) || !Array.isArray(latest.assets))
    throw new Error('No valid published Urd release found on GitHub.');

  const version = latest.tag_name.slice(1);
  const name = `Urd-${target}-${version}.${target === 'win-x64' ? 'zip' : 'tar.gz'}`;
  const url = `https://github.com/OwanL/urd/releases/download/${latest.tag_name}/${name}`;
  const matches = latest.assets.filter(asset => asset?.name === name);
  const [asset] = matches;
  if (matches.length !== 1 || asset.state !== 'uploaded' || asset.browser_download_url !== url ||
      !Number.isSafeInteger(asset.size) || asset.size <= 0 || typeof asset.digest !== 'string' ||
      !/^sha256:[0-9a-f]{64}$/.test(asset.digest))
    throw new Error(`Missing or invalid ${target} archive in Urd ${version}.`);
  return { url, size: asset.size, sha256: asset.digest.slice(7), publishedAt: Date.parse(latest.published_at) };
}

module.exports = { latestAsset, ReleaseUnavailable };
