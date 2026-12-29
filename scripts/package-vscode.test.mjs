import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { archiveName } from './release-files.mjs';
import { releaseTargets } from './package-target.mjs';
import { packageVsCode, windowsVsce } from './package-vscode.mjs';

const version = '0.1.0-preview.8';
const targets = [...releaseTargets].sort();
const projectRoot = fileURLToPath(new URL('..', import.meta.url));
const hash = data => createHash('sha256').update(data).digest('hex');

async function put(root, relative, content) {
  const file = path.join(root, relative);
  await mkdir(path.dirname(file), { recursive: true });
  await writeFile(file, content);
}

async function fixture() {
  const root = await mkdtemp(path.join(os.tmpdir(), 'urd-vscode-test-'));
  const manifest = {
    name: 'urd', publisher: 'urd', version: '0.1.1',
    activationEvents: ['onUri'], files: ['extension.js', 'sidebar.js', 'local-copy.js'],
    contributes: {
      commands: [
        { command: 'urd.open', title: 'Open' },
        { command: 'urd.chooseCopy', title: 'Choose Copy' },
        { command: 'urd.cancelInstall', title: 'Cancel install' },
      ],
      menus: { 'view/title': [{ command: 'urd.open' }], 'editor/title': [{ command: 'other.command' }] },
    },
  };
  await put(root, 'source/vscode/package.json', JSON.stringify(manifest));
  for (const file of ['extension.js', 'sidebar.js', 'local-copy.js', 'marketplace/controller.js', 'runtime/installer.js'])
    await put(root, `source/vscode/${file}`, file);
  await put(root, 'source/vscode/marketplace/README.md', 'Marketplace readme');
  await put(root, 'LICENSE', 'Root license');

  const assets = {};
  const sums = [];
  const releaseDir = path.join(root, 'release', version);
  await mkdir(releaseDir, { recursive: true });
  for (const target of targets) {
    const name = archiveName(target, version);
    const bytes = Buffer.from(`qualified ${target}`);
    await put(releaseDir, name, bytes);
    assets[target] = {
      url: `https://github.com/OwanL/urd/releases/download/v${version}/${name}`,
      size: bytes.length,
      sha256: hash(bytes),
    };
    sums.push(`${hash(bytes)}  ${name}`);
  }
  await put(releaseDir, 'SHA256SUMS', `${sums.join('\n')}\n`);
  await put(root, 'source/vscode/marketplace/release.json', JSON.stringify({ version, assets }, null, 2));
  return { root, releaseDir, release: { version, assets } };
}

function runFake(inspect) {
  return async (file, args, { cwd }) => {
    assert.equal(file, 'vsce');
    assert.deepEqual(args.slice(0, 4), ['package', '--no-dependencies', '--pre-release', '--out']);
    await inspect(cwd);
    await writeFile(args[4], 'fake VSIX');
  };
}

async function inspectStage(stage, release, { readme = 'Marketplace readme', license = 'Root license' } = {}) {
  const manifest = JSON.parse(await readFile(path.join(stage, 'package.json'), 'utf8'));
  assert.equal(manifest.name, 'urd');
  assert.equal(manifest.publisher, 'urd');
  assert.equal(manifest.version, '0.1.3');
  assert.equal(manifest.displayName, 'Urd');
  assert.equal(manifest.license, 'SEE LICENSE IN LICENSE');
  assert.equal(manifest.repository.url, 'https://github.com/OwanL/urd.git');
  if (manifest.capabilities?.untrustedWorkspaces?.description)
    assert.equal(manifest.capabilities.untrustedWorkspaces.description,
      'Urd runs locally under your account, with your permissions.');
  assert.deepEqual(manifest.urdRelease, release);
  assert.ok(manifest.activationEvents.includes('onUri'));
  assert.ok(manifest.activationEvents.includes('onStartupFinished'));
  assert.deepEqual(manifest.contributes.commands.map(command => command.command), ['urd.open']);
  assert.equal(manifest.contributes.menus?.['view/title'], undefined);
  if (manifest.contributes.menus?.['editor/title'])
    assert.deepEqual(manifest.contributes.menus['editor/title'], [{ command: 'other.command' }]);
  assert.equal(await readFile(path.join(stage, 'README.md'), 'utf8'), readme);
  assert.equal(await readFile(path.join(stage, 'LICENSE'), 'utf8'), license);
  assert.ok(manifest.files.includes('marketplace/controller.js'));
  assert.ok(manifest.files.includes('runtime/installer.js'));
  assert.ok(!manifest.files.includes('local-copy.js'));
  assert.ok(!manifest.files.some(file => file.startsWith('test/')));
  await assert.rejects(readFile(path.join(stage, 'local-copy.js')), { code: 'ENOENT' });
  return manifest;
}

test('locates the Windows npm CLI for local and global installs without a shell', async t => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'urd vsce & test-'));
  t.after(() => rm(root, { recursive: true, force: true }));
  const cli = path.join(root, 'node_modules/@vscode/vsce/vsce');
  await put(root, 'node_modules/@vscode/vsce/vsce', '');
  assert.throws(() => windowsVsce([root]), /PATH/);
  for (const directory of [root, path.join(root, 'node_modules/.bin')]) {
    await put(directory, 'vsce.cmd', '');
    assert.equal(windowsVsce([directory]), cli);
  }
});

test('packages generated pins from exact local archive sizes and SHA256SUMS', async () => {
  const { root, releaseDir, release } = await fixture();
  const output = path.join(root, 'out', 'urd.vsix');
  let stage;
  try {
    const result = await packageVsCode({ releaseDirectory: releaseDir, output, root,
      run: runFake(async cwd => { stage = cwd; await inspectStage(cwd, release); }) });
    assert.equal(result.output, output);
    assert.deepEqual(result.release, release);
    assert.equal(await readFile(output, 'utf8'), 'fake VSIX');
    await assert.rejects(stat(stage), { code: 'ENOENT' });
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('packages the real pinned release.json and Marketplace staging', async () => {
  const scratch = await mkdtemp(path.join(os.tmpdir(), 'urd-vscode-package-test-'));
  const release = JSON.parse(await readFile(path.join(projectRoot, 'source/vscode/marketplace/release.json'), 'utf8'));
  const readme = await readFile(path.join(projectRoot, 'source/vscode/marketplace/README.md'), 'utf8');
  const license = await readFile(path.join(projectRoot, 'LICENSE'), 'utf8');
  const output = path.join(scratch, 'pinned.vsix');
  try {
    await packageVsCode({ pinned: true, output, run: runFake(cwd => inspectStage(cwd, release, {
      readme, license,
    })) });
    assert.equal(await readFile(output, 'utf8'), 'fake VSIX');
  } finally {
    await rm(scratch, { recursive: true, force: true });
  }
});

test('rejects corrupt or non-exact archive checksums', async () => {
  const { root, releaseDir } = await fixture();
  try {
    const archive = path.join(releaseDir, archiveName('linux-x64', version));
    await writeFile(archive, 'changed');
    await assert.rejects(packageVsCode({ releaseDirectory: releaseDir, output: path.join(root, 'bad.vsix'), root,
      run: () => assert.fail('vsce must not run') }), /SHA256 mismatch/);
    await writeFile(archive, Buffer.from('qualified linux-x64'));
    await rm(path.join(releaseDir, archiveName('osx-arm64', version)));
    await assert.rejects(packageVsCode({ releaseDirectory: releaseDir, output: path.join(root, 'bad.vsix'), root,
      run: () => assert.fail('vsce must not run') }), /Missing file:/);
    const sums = (await readFile(path.join(releaseDir, 'SHA256SUMS'), 'utf8')).trimEnd();
    await writeFile(path.join(releaseDir, 'SHA256SUMS'), `${sums}\n${'a'.repeat(64)}  extra.zip\n`);
    await assert.rejects(packageVsCode({ releaseDirectory: releaseDir, output: path.join(root, 'bad.vsix'), root,
      run: () => assert.fail('vsce must not run') }), /exactly the three release archives/);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('rejects invalid pinned URLs, digests, sizes and target sets', async () => {
  const { root, release } = await fixture();
  const pinFile = path.join(root, 'source/vscode/marketplace/release.json');
  try {
    const invalid = [
      data => { data.version = '01.0.0'; },
      data => { data.assets['linux-x64'].url = 'https://example.invalid/archive'; },
      data => { data.assets['linux-x64'].sha256 = 'g'.repeat(64); },
      data => { data.assets['linux-x64'].size = 0; },
      data => { delete data.assets['linux-x64']; },
      data => { data.assets.extra = release.assets['linux-x64']; },
    ];
    for (const mutate of invalid) {
      const data = structuredClone(release);
      mutate(data);
      await writeFile(pinFile, JSON.stringify(data));
      await assert.rejects(packageVsCode({ pinned: true, output: path.join(root, 'bad.vsix'), root,
        run: () => assert.fail('vsce must not run') }));
    }
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});
