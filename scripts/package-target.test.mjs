import assert from 'node:assert/strict';
import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { buildTarget } from './package-target.mjs';

const nativeLinux = process.platform === 'linux' && process.arch === 'x64';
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

async function publish(target, args, missing) {
  const [server, fd, node, ...native] = platforms[target];
  const dest = args[args.indexOf('-o') + 1];
  const files = args[1].includes('Launcher') ? ['Start.exe'] : [server, 'agent-bin/urd', 'Urd.Server.dll',
    'Urd.Server.runtimeconfig.json', 'wwwroot/index.html', `fd/${target}/${fd}`,
    `.playwright/node/${node}`, '.playwright/package/cli.js', '.playwright/package/browsers.json', ...native];
  for (const file of files) if (file !== missing) await put(dest, file);
}

for (const [target, [server]] of Object.entries(platforms)) {
  test(`publishes and validates ${target}`, async () => {
    const root = await mkdtemp(path.join(os.tmpdir(), 'urd-target-'));
    try {
      const work = path.join(root, 'work');
      const output = path.join(root, 'output');
      const capture = path.join(root, 'capture');
      await put(work, 'source/ui/dist/index.html');
      for (const script of ['Start.sh', 'Host.sh', 'scripts/build.sh']) await put(output, script);
      const commands = [];
      const run = async (command, args, options) => {
        commands.push({ command, args, options });
        if (command === 'bash') {
          assert.deepEqual(args, [path.join(capture, 'scripts/publish-shell-supervisor.sh'), path.join(output, 'app')]);
          await put(args[1], 'Urd.ShellSupervisor');
        } else if (args[0] === 'publish') {
          await publish(target, args);
        } else if (args[1] === 'vsix') {
          assert.equal(args[2], path.join(capture, 'source/vscode'));
          await put(path.dirname(args[3]), path.basename(args[3]), 'vsix');
        }
      };
      await buildTarget({ target, capture, work, output, run, archiveDll: 'archive.dll' });
      assert.ok((await stat(path.join(output, 'app/portable'))).isFile());
      assert.equal(await readFile(path.join(output, 'app/vscode/urd.vsix'), 'utf8'), 'vsix');
      const vsixCommands = commands.filter(c => c.args[1] === 'vsix');
      assert.equal(vsixCommands.length, 1);
      assert.deepEqual(vsixCommands[0].args, ['archive.dll', 'vsix', path.join(capture, 'source/vscode'),
        path.join(output, 'app/vscode/urd.vsix')]);
      assert.ok(commands.filter(c => c.args[0] === 'restore').every(c => c.args.includes('--locked-mode')));
      assert.ok(commands.every(c => ['dotnet', 'bash'].includes(c.command) && c.options.cwd === path.join(work, 'source')));
      assert.equal(commands.filter(c => c.command === 'bash').length, target === 'linux-x64' && nativeLinux ? 1 : 0);
      assert.equal(commands.filter(c => c.args[0] === 'publish').length, target === 'win-x64' ? 2 : 1);
      if (target !== 'win-x64' && process.platform !== 'win32') {
        assert.ok((await stat(path.join(output, 'app', server))).mode & 0o111);
        assert.equal((await stat(path.join(output, 'app/agent-bin/urd'))).mode & 0o777, 0o755);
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

const localChecks = {
  'linux-x64': ['Urd.Server.dll', 'Urd.Server.runtimeconfig.json', '.playwright/package/browsers.json'],
  'win-x64': ['e_sqlite3.dll', 'libSkiaSharp.dll', 'agent-bin/urd'],
};

for (const [target, files] of Object.entries(localChecks)) {
  const required = target === 'linux-x64' && nativeLinux ? [...files, 'Urd.ShellSupervisor'] : files;
  for (const missing of required) {
    test(`rejects ${target} without ${missing}`, async () => {
      const root = await mkdtemp(path.join(os.tmpdir(), 'urd-target-'));
      try {
        const work = path.join(root, 'work');
        const output = path.join(root, 'output');
        await put(work, 'source/ui/dist/index.html');
        const run = async (command, args) => {
          if (args[0] === 'publish') await publish(target, args, missing);
          if (command === 'bash' && missing !== 'Urd.ShellSupervisor') await put(args[1], 'Urd.ShellSupervisor');
        };
        await assert.rejects(buildTarget({ target, work, output, capture: root, run, archiveDll: 'archive.dll' }),
          error => error.message === `Missing published file: ${path.join(output, 'app', missing)}`);
      } finally {
        await rm(root, { recursive: true, force: true });
      }
    });
  }
}

test('local wrappers check their additional runtime files before staging', async () => {
  const [unix, windows] = await Promise.all([
    readFile(new URL('./build.sh', import.meta.url), 'utf8'),
    readFile(new URL('./portable.ps1', import.meta.url), 'utf8'),
  ]);
  for (const file of localChecks['linux-x64'])
    assert.ok(unix.includes(` ${file}`), `Unix local check omits ${file}`);
  assert.ok(unix.includes('app/vscode/urd.vsix'), 'Unix local build omits the VS Code extension');
  for (const file of localChecks['win-x64'])
    assert.ok(windows.includes(`Require-File (Join-Path $app '${file}')`), `Windows local check omits ${file}`);
});
