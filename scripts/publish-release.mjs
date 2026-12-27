// Publish only complete, verified release sets. A failed attempt is never resumed automatically.
import { spawnSync } from 'node:child_process';
import { archiveName, checksum, parseChecksums } from './release-files.mjs';
import { lstat, readFile } from 'node:fs/promises';
import { basename, dirname, join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { releaseTargets } from './package-target.mjs';
import { validateVersion } from './package.mjs';

const help = `Usage: node scripts/publish-release.mjs <release-directory>

Publishes a verified release set as a GitHub release. Requires gh authentication.
On failure, the tag or a draft may remain, and publication may have succeeded despite
an error. Inspect GitHub before retrying. An existing release is never overwritten;
after inspection, manually remove any unwanted draft before starting again. An existing
tag is reused only when it resolves to the exact checkout commit.`;

function command(file, args, cwd) {
  const result = spawnSync(file, args, { cwd, encoding: 'utf8' });
  if (result.error) throw result.error;
  if (result.status !== 0) throw Error(`${file} ${args[0]} failed: ${(result.stderr || result.signal || result.status).toString().trim()}`);
  return result.stdout.trim();
}

async function releaseDigests(directory, version, revision) {
  const archives = releaseTargets.map(target => archiveName(target, version));
  const digests = new Map();
  for (const name of [...archives, 'SHA256SUMS', 'REVISION']) {
    const path = join(directory, name);
    if (!(await lstat(path)).isFile()) throw Error(`Not a regular file: ${path}`);
    digests.set(name, await checksum(path));
  }
  if ((await readFile(join(directory, 'REVISION'), 'utf8')).trim() !== revision)
    throw Error('REVISION must be the full checkout HEAD commit.');
  const sums = parseChecksums(await readFile(join(directory, 'SHA256SUMS'), 'utf8'));
  if (sums.size !== archives.length || archives.some(name => sums.get(name) !== digests.get(name)))
    throw Error('SHA256SUMS must match exactly the three release archives.');
  return digests;
}

async function releaseNotes({ root, repo, version, tag, prerelease }) {
  let changes = '';
  try {
    changes = (await readFile(join(root, 'docs', 'releases', `${tag}.md`), 'utf8')).trim();
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
  }
  const url = `https://github.com/${repo}`;
  const downloads = `${url}/releases/download/${tag}`;
  const archive = target => `${downloads}/${archiveName(target, version)}`;
  return `${changes ? `${changes}\n\n` : ''}## Download Urd

| Platform | Download | Launch |
| --- | --- | --- |
| Windows x64 | [Download .zip](${archive('win-x64')}) | \`Start.exe\` |
| Linux x64 | [Download .tar.gz](${archive('linux-x64')}) | \`./Start.sh\` |
| macOS (Apple Silicon) | [Download .tar.gz](${archive('osx-arm64')}) | \`./Start.sh\` |

Extract the archive into a writable folder and run the launcher from there. Urd opens in your browser.

${prerelease ? 'These preview builds' : 'These builds'} are unsigned.

[Getting started](${url}/blob/${tag}/README.md) · [Report an issue](${url}/issues) · [Checksums](${downloads}/SHA256SUMS)`;
}

function json(run, args, root) {
  return JSON.parse(run('gh', args, root));
}

function releases(run, root, repo) {
  return json(run, ['api', '--paginate', '--slurp', `repos/${repo}/releases?per_page=100`], root).flat();
}

function remoteTag(run, root, repo, tag) {
  // --include preserves the HTTP status, so only a genuine 404 means absent.
  try {
    const response = run('gh', ['api', '--include', `repos/${repo}/git/ref/tags/${tag}`], root);
    const separator = /\r?\n\r?\n/.exec(response);
    if (!separator) throw Error('Invalid GitHub response for tag.');
    let object = JSON.parse(response.slice(separator.index + separator[0].length)).object;
    for (let depth = 0; object.type === 'tag' && depth < 20; depth++)
      object = json(run, ['api', `repos/${repo}/git/tags/${object.sha}`], root).object;
    if (object.type !== 'commit' || !/^[0-9a-f]{40}$/.test(object.sha))
      throw Error('Tag does not resolve to a commit.');
    return object.sha;
  } catch (error) {
    if (/HTTP 404\b/.test(error.message)) return null;
    throw error;
  }
}

export async function publishRelease(directory, { root = dirname(import.meta.dirname), run = command } = {}) {
  const version = basename(resolve(directory));
  validateVersion(version);
  const prerelease = version.includes('-');
  const revision = run('git', ['rev-parse', '--verify', 'HEAD^{commit}'], root);
  if (!/^[0-9a-f]{40}$/.test(revision)) throw Error('Expected a full GitHub commit SHA for checkout HEAD.');
  try {
    const digests = await releaseDigests(directory, version, revision);
    const names = [...digests.keys()];
    const tag = `v${version}`;
    const repo = json(run, ['repo', 'view', '--json', 'nameWithOwner'], root).nameWithOwner;
    if (!/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repo)) throw Error('Invalid GitHub repository.');
    if (releases(run, root, repo).some(release => release.tag_name === tag))
      throw Error(`Release ${tag} already exists; refusing to overwrite it.`);
    const existing = remoteTag(run, root, repo, tag);
    if (existing && existing !== revision) throw Error(`Tag ${tag} does not point to checkout HEAD.`);
    const notes = await releaseNotes({ root, repo, version, tag, prerelease });
    // Creating the ref is atomic and binds the tag before the draft can be published.
    if (!existing)
      run('gh', ['api', '-X', 'POST', `repos/${repo}/git/refs`, '-f', `ref=refs/tags/${tag}`, '-f', `sha=${revision}`], root);
    run('gh', ['release', 'create', tag, '--repo', repo, '--draft', ...(prerelease ? ['--prerelease'] : []),
      '--verify-tag', '--title', `Urd ${tag}`, '--notes', notes], root);
    run('gh', ['release', 'upload', tag, '--repo', repo, ...names.map(name => resolve(directory, name))], root);
    const release = releases(run, root, repo).find(item => item.tag_name === tag);
    if (!release || !release.draft || release.prerelease !== prerelease ||
        release.assets.length !== names.length || names.some(name => !release.assets.some(asset => asset.name === name && asset.state === 'uploaded')) ||
        remoteTag(run, root, repo, tag) !== revision)
      throw Error('Remote draft, assets or tag do not match the intended release.');
    for (const name of names) {
      const asset = release.assets.find(item => item.name === name);
      if (asset.digest !== `sha256:${digests.get(name)}`)
        throw Error(`Remote asset digest differs or is unavailable: ${name}`);
    }
    run('gh', ['release', 'edit', tag, '--repo', repo, '--draft=false'], root);
    return tag;
  } catch (error) {
    throw Error(`${error.message}\n${help.split('\n\n')[1]}`);
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  try {
    if (process.argv.length !== 3 || process.argv[2] === '--help') {
      console.log(help);
      if (process.argv[2] !== '--help' || process.argv.length !== 3) process.exitCode = 1;
    } else console.log(`Published ${await publishRelease(process.argv[2])}`);
  } catch (error) {
    console.error(error.message);
    process.exitCode = 1;
  }
}
