import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { buildTarget } from './package-target.mjs';

const platforms = {
  'win-x64': ['Urd.Server.exe', 'fd.exe', 'win32_x64/node.exe', 'hostfxr.dll', 'e_sqlite3.dll', 'libSkiaSharp.dll'],
  'linux-x64': ['Urd.Server', 'fd', 'linux-x64/node', 'libhostfxr.so', 'libe_sqlite3.so', 'libSkiaSharp.so'],
  'osx-arm64': ['Urd.Server', 'fd', 'darwin-arm64/node', 'libhostfxr.dylib', 'libe_sqlite3.dylib', 'libSkiaSharp.dylib'],
};

async function put(root, file, content = '') {
  const full = path.join(root, file);
  await mkdir(path.dirname(full), { recursive: true });
  await writeFile(full, content);
}

for (const [target, [server, fd, node, ...native]] of Object.entries(platforms)) {
  test(`publishes and validates ${target}`, async () => {
    const root = await mkdtemp(path.join(os.tmpdir(), 'urd-target-'));
    try {
      const work = path.join(root, 'work');
      const output = path.join(root, 'output');
      const capture = path.join(root, 'capture');
      await put(work, 'source/ui/dist/index.html');
      for (const script of ['Start.sh', 'Host.sh', 'Build.sh', 'Package.sh']) await put(output, script);
      const commands = [];
      const run = async (command, args, options) => {
        commands.push({ command, args, options });
        if (args[0] === 'publish') {
          const dest = args[args.indexOf('-o') + 1];
          const files = args[1].includes('Launcher') ? ['Start.exe'] : [server, 'Urd.Server.dll',
            'Urd.Server.runtimeconfig.json', 'wwwroot/index.html', `fd/${target}/${fd}`,
            `.playwright/node/${node}`, '.playwright/package/cli.js', '.playwright/package/browsers.json', ...native];
          for (const file of files) await put(dest, file);
        } else if (args[1] === 'vsix') {
          assert.equal(args[2], path.join(capture, 'source/vscode'));
          await put(path.dirname(args[3]), path.basename(args[3]), 'vsix');
        }
      };
      await buildTarget({ target, capture, work, output, run, archiveDll: 'archive.dll' });
      const marker = path.join(output, 'app/portable');
      if (target === 'linux-x64')
        assert.ok((await stat(marker)).isFile());
      else
        await assert.rejects(stat(marker), { code: 'ENOENT' });
      if (target === 'win-x64')
        assert.equal(await readFile(path.join(output, 'app/vscode/urd.vsix'), 'utf8'), 'vsix');
      else
        await assert.rejects(stat(path.join(output, 'app/vscode/urd.vsix')), { code: 'ENOENT' });
      assert.ok(commands.filter(c => c.args[0] === 'restore').every(c => c.args.includes('--locked-mode')));
      assert.ok(commands.every(c => c.command === 'dotnet' && c.options.cwd === path.join(work, 'source')));
      assert.equal(commands.filter(c => c.args[0] === 'publish').length, target === 'win-x64' ? 2 : 1);
      if (target !== 'win-x64' && process.platform !== 'win32') {
        assert.ok((await stat(path.join(output, 'app', server))).mode & 0o111);
        assert.equal((await stat(path.join(output, 'Host.sh'))).mode & 0o777, 0o755);
      }
    } finally {
      await rm(root, { recursive: true, force: true });
    }
  });
}

test('rejects unsupported targets', async () => {
  await assert.rejects(buildTarget({ target: 'toString' }), /Unsupported package target/);
});

test('refuses existing output', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'urd-target-'));
  try {
    await put(root, 'work/source/ui/dist/index.html');
    await put(root, 'output/app/keep', 'keep');
    await assert.rejects(buildTarget({ target: 'linux-x64', work: path.join(root, 'work'),
      output: path.join(root, 'output') }), /Build output already exists/);
    assert.equal(await readFile(path.join(root, 'output/app/keep'), 'utf8'), 'keep');
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});

test('rejects incomplete published payload', async () => {
  const root = await mkdtemp(path.join(os.tmpdir(), 'urd-target-'));
  try {
    await put(root, 'work/source/ui/dist/index.html');
    await assert.rejects(buildTarget({ target: 'linux-x64', work: path.join(root, 'work'),
      output: path.join(root, 'output'), run: async () => {} }), /Missing published file/);
  } finally {
    await rm(root, { recursive: true, force: true });
  }
});
