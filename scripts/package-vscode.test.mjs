import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { packageVsCode, windowsVsce } from './package-vscode.mjs';

const projectRoot = fileURLToPath(new URL('..', import.meta.url));

async function put(root, relative, content) {
  const file = path.join(root, relative);
  await mkdir(path.dirname(file), { recursive: true });
  await writeFile(file, content);
}

async function fixture() {
  const root = await mkdtemp(path.join(os.tmpdir(), 'urd-vscode-test-'));
  const manifest = {
    name: 'urd', publisher: 'urd', version: '0.1.1', urdRelease: { version: 'old-pin' },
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
  for (const file of ['extension.js', 'sidebar.js', 'local-copy.js', 'marketplace/controller.js',
    'runtime/installer.js', 'runtime/release.js']) await put(root, `source/vscode/${file}`, file);
  await put(root, 'source/vscode/marketplace/release.json', '{"version":"pinned"}');
  await put(root, 'source/vscode/marketplace/README.md', 'Marketplace readme');
  await put(root, 'LICENSE', 'Root license');
  return root;
}

function runFake(inspect) {
  return async (file, args, { cwd }) => {
    assert.equal(file, 'vsce');
    assert.deepEqual(args.slice(0, 4), ['package', '--no-dependencies', '--pre-release', '--out']);
    await inspect(cwd);
    await writeFile(args[4], 'fake VSIX');
  };
}

async function inspectStage(stage, root) {
  const manifest = JSON.parse(await readFile(path.join(stage, 'package.json'), 'utf8'));
  assert.equal(manifest.name, 'urd');
  assert.equal(manifest.publisher, 'urd');
  assert.equal(manifest.version, '0.1.4');
  assert.equal(manifest.displayName, 'Urd');
  assert.deepEqual(manifest.categories, ['AI', 'Chat']);
  assert.match(manifest.description, /VS Code sidebar/);
  assert.ok(manifest.keywords.includes('coding agent'));
  assert.equal(manifest.license, 'SEE LICENSE IN LICENSE');
  assert.equal(manifest.repository.url, 'https://github.com/OwanL/urd.git');
  assert.equal(manifest.urdManaged, true);
  assert.equal(Object.hasOwn(manifest, 'urdRelease'), false);
  if (manifest.capabilities?.untrustedWorkspaces?.description)
    assert.equal(manifest.capabilities.untrustedWorkspaces.description,
      'Urd runs locally under your account, with your permissions.');
  assert.ok(manifest.activationEvents.includes('onUri'));
  assert.ok(manifest.activationEvents.includes('onStartupFinished'));
  assert.deepEqual(manifest.contributes.commands.map(command => command.command), ['urd.open']);
  assert.equal(manifest.contributes.menus?.['view/title'], undefined);
  if (manifest.contributes.menus?.['editor/title'])
    assert.deepEqual(manifest.contributes.menus['editor/title'], [{ command: 'other.command' }]);
  const sources = { 'LICENSE': 'LICENSE', 'README.md': 'source/vscode/marketplace/README.md' };
  for (const file of ['marketplace/controller.js', 'runtime/installer.js', 'runtime/release.js', 'README.md', 'LICENSE']) {
    assert.ok(manifest.files.includes(file));
    const source = sources[file] ?? `source/vscode/${file}`;
    assert.equal(await readFile(path.join(stage, file), 'utf8'), await readFile(path.join(root, source), 'utf8'));
  }
  assert.ok(!manifest.files.includes('local-copy.js'));
  assert.ok(!manifest.files.some(file => file.startsWith('test/')));
  for (const file of ['local-copy.js', 'marketplace/release.json'])
    await assert.rejects(readFile(path.join(stage, file)), { code: 'ENOENT' });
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

test('packages the managed extension without local-copy or release pins', async () => {
  const root = await fixture();
  const output = path.join(root, 'out', 'urd.vsix');
  let stage;
  try {
    const result = await packageVsCode({ output, root,
      run: runFake(async cwd => { stage = cwd; await inspectStage(cwd, root); }) });
    assert.equal(result.output, output);
    assert.deepEqual(Object.keys(result).sort(), ['output']);
    assert.equal(await readFile(output, 'utf8'), 'fake VSIX');
    await assert.rejects(stat(stage), { code: 'ENOENT' });
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('stages the real resolver, Marketplace readme and root license', async t => {
  const scratch = await mkdtemp(path.join(os.tmpdir(), 'urd-vscode-package-test-'));
  t.after(() => rm(scratch, { recursive: true, force: true }));
  await packageVsCode({ output: path.join(scratch, 'out.vsix'), run: runFake(cwd => inspectStage(cwd, projectRoot)) });
});

test('rejects invalid output arguments and non-regular staged files', async () => {
  await assert.rejects(packageVsCode({ output: '' }), /Usage: node scripts\/package-vscode.mjs <output.vsix>/);
  const root = await fixture();
  try {
    const releaseFile = path.join(root, 'source/vscode/runtime/release.js');
    await rm(releaseFile);
    await assert.rejects(packageVsCode({ output: path.join(root, 'bad.vsix'), root,
      run: () => assert.fail('vsce must not run') }), /ENOENT/);
    await mkdir(releaseFile);
    await assert.rejects(packageVsCode({ output: path.join(root, 'bad.vsix'), root,
      run: () => assert.fail('vsce must not run') }), /Not a regular Marketplace package file/);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});
