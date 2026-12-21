import { chmod, copyFile, mkdir, stat, writeFile } from 'node:fs/promises';
import path from 'node:path';

const targets = {
  'win-x64': { server: 'Urd.Server.exe', fd: 'fd.exe', node: 'win32_x64/node.exe', native: ['hostfxr.dll', 'e_sqlite3.dll', 'libSkiaSharp.dll'] },
  'linux-x64': { server: 'Urd.Server', fd: 'fd', node: 'linux-x64/node', native: ['libhostfxr.so', 'libe_sqlite3.so', 'libSkiaSharp.so'] },
  'osx-arm64': { server: 'Urd.Server', fd: 'fd', node: 'darwin-arm64/node', native: ['libhostfxr.dylib', 'libe_sqlite3.dylib', 'libSkiaSharp.dylib'] },
};
export const releaseTargets = Object.keys(targets);

async function requireFile(root, relative) {
  const file = path.join(root, relative);
  let info;
  try {
    info = await stat(file);
  } catch (error) {
    if (error.code !== 'ENOENT') throw error;
    throw new Error(`Missing published file: ${file}`);
  }
  if (!info.isFile()) throw new Error(`Not a published file: ${file}`);
}

// work is an isolated copy with a built UI; output already contains the clean capture.
// run resolves the pinned dotnet tool and rejects on a nonzero exit code.
export async function buildTarget({ target, capture, work, output, run, archiveDll }) {
  if (!Object.hasOwn(targets, target)) throw new Error(`Unsupported package target: ${target}`);
  const platform = targets[target];
  const source = path.join(work, 'source');
  const app = path.join(output, 'app');
  const launcherOutput = path.join(work, 'launcher-output');
  const server = 'hosting/server/Urd.Server.csproj';
  const launcher = 'hosting/launcher/Urd.Launcher.csproj';
  const properties = [`-p:RuntimeIdentifier=${target}`, `-p:UrdPackageRuntime=${target}`, '-p:SelfContained=true'];
  const restore = ['--locked-mode', '--disable-parallel', '-m:1', '-nodeReuse:false'];
  const publish = ['-c', 'Release', '--no-restore', '--disable-build-servers', '-m:1', '-p:UseSharedCompilation=false'];
  const dotnet = args => run('dotnet', args, { cwd: source });

  await requireFile(source, 'ui/dist/index.html');
  for (const directory of [app, launcherOutput]) {
    try {
      await stat(directory);
    } catch (error) {
      if (error.code === 'ENOENT') continue;
      throw error;
    }
    throw new Error(`Build output already exists: ${directory}`);
  }
  await dotnet(['restore', server, ...properties, ...restore]);
  if (target === 'win-x64')
    await dotnet(['restore', launcher, ...properties, '-p:PublishSingleFile=true', ...restore]);
  await dotnet(['publish', server, ...properties, ...publish, '-o', app]);
  // Native AOT can't cross-publish across operating systems. Other hosts retain the managed supervisor.
  if (target === 'linux-x64' && process.platform === 'linux' && process.arch === 'x64') {
    await run('bash', [path.join(capture, 'scripts/publish-shell-supervisor.sh'), app], { cwd: source });
    await requireFile(app, 'Urd.ShellSupervisor');
  }
  if (target === 'win-x64') {
    await dotnet(['publish', launcher, ...properties, '-p:PublishSingleFile=true', ...publish, '-o', launcherOutput]);
    await requireFile(launcherOutput, 'Start.exe');
    await copyFile(path.join(launcherOutput, 'Start.exe'), path.join(output, 'Start.exe'));
  }

  const files = [platform.server, 'agent-bin/urd', 'Urd.Server.dll', 'Urd.Server.runtimeconfig.json',
    'wwwroot/index.html', `fd/${target}/${platform.fd}`, `.playwright/node/${platform.node}`,
    '.playwright/package/cli.js', '.playwright/package/browsers.json', ...platform.native];
  for (const file of files) await requireFile(app, file);
  await writeFile(path.join(app, 'portable'), '', { flag: 'wx' });

  if (target === 'win-x64') {
    await mkdir(path.join(app, 'vscode'), { recursive: true });
    await dotnet([archiveDll, 'vsix', path.join(capture, 'source/vscode'), path.join(app, 'vscode/urd.vsix')]);
    await requireFile(app, 'vscode/urd.vsix');
  }

  if (target !== 'win-x64' && process.platform !== 'win32') {
    for (const file of [platform.server, 'agent-bin/urd', `fd/${target}/${platform.fd}`, `.playwright/node/${platform.node}`])
      await chmod(path.join(app, file), 0o755);
    for (const file of ['Start.sh', 'Host.sh', 'scripts/build.sh']) {
      await requireFile(output, file);
      await chmod(path.join(output, file), 0o755);
    }
  }
}
