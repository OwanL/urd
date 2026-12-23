// Native packaged smoke, not a browser automation or installer test. SHA256SUMS
// detects corruption; it is not a signature and does not authenticate a release.
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { archiveName, checksum, parseChecksums } from './release-files.mjs';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

export function nativeTarget(platform, arch) {
  const target = { 'linux:x64': 'linux-x64', 'darwin:arm64': 'osx-arm64', 'win32:x64': 'win-x64' }[`${platform}:${arch}`];
  if (!target) throw Error(`Unsupported native platform: ${platform}/${arch}`);
  return target;
}

// Only disposable Windows runners may exercise default-profile startup and change HKCU.
export async function claimWindowsSmokeRoot(env, powershell) {
  if (env.GITHUB_ACTIONS !== 'true' || env.RUNNER_ENVIRONMENT !== 'github-hosted') return;
  const local = powershell(`if (Test-Path 'HKCU:\\Software\\Urd' -ErrorAction Stop) { throw 'Urd registry state already exists.' }
    if (-not [Environment]::UserInteractive) { throw 'Automatic setup requires an interactive Windows session.' }
    [Environment]::GetFolderPath('LocalApplicationData')`);
  if (!path.isAbsolute(local)) throw Error('Windows local application data is unavailable.');
  const root = path.join(local, 'Urd');
  await mkdir(root); // Exclusive: never launch against or clean up an existing profile.
  return root;
}

const pause = ms => new Promise(resolve => setTimeout(resolve, ms));

async function smoke(directory) {
  const target = nativeTarget(process.platform, process.arch);
  const name = archiveName(target, path.basename(directory));
  const sums = parseChecksums(await readFile(path.join(directory, 'SHA256SUMS'), 'utf8'));
  const archive = path.join(directory, name);
  if (await checksum(archive) !== sums.get(name)) throw Error(`SHA256 mismatch or missing entry for ${name}.`);
  console.log(`Verified ${name} (${target}).`);

  const trial = await mkdtemp(path.join(tmpdir(), 'urd-smoke-'));
  let child, windowsRoot, removed = false, exited = false, spawnError, log = '', interrupted;
  const onInterrupt = signal => { interrupted = signal; if (child && !exited) child.kill('SIGTERM'); };
  const onSigint = () => onInterrupt('SIGINT');
  const onSigterm = () => onInterrupt('SIGTERM');
  process.on('SIGINT', onSigint);
  process.on('SIGTERM', onSigterm);
  try {
    const extraction = path.join(trial, 'package');
    const windows = process.platform === 'win32';
    // Windows ZIPs are flat; Unix tarballs contain one directory named for the archive.
    const root = windows ? extraction : path.join(extraction, name.slice(0, -'.tar.gz'.length));
    const home = path.join(trial, 'home');
    await Promise.all([mkdir(extraction), mkdir(home)]);
    // System tar handles both tar.gz and zip (including Windows' built-in bsdtar).
    // Only extract release sets from a trusted source: checksums are not authentication.
    const tar = windows ? path.join(process.env.SystemRoot, 'System32', 'tar.exe') : 'tar';
    const extract = spawnSync(tar, ['-xf', archive, '-C', extraction], { encoding: 'utf8', timeout: 120000, maxBuffer: 1024 * 1024 });
    if (extract.error || extract.status !== 0) throw Error(`Archive extraction failed: ${extract.error?.message ?? extract.stderr ?? extract.status}`);
    // Start.sh execs the server in the foreground. Start.exe detaches its server;
    // use the owned packaged server on Windows instead to guarantee cleanup.
    const executable = windows ? path.join(root, 'app', 'Urd.Server.exe') : path.join(root, 'Start.sh');
    const env = { ...process.env, HOME: home, XDG_DATA_HOME: path.join(home, 'data'), XDG_CONFIG_HOME: path.join(home, 'config'),
      XDG_CACHE_HOME: path.join(home, 'cache'), TMPDIR: trial, TEMP: trial, TMP: trial, NO_PROXY: '127.0.0.1', no_proxy: '127.0.0.1' };
    for (const key of Object.keys(env))
      if (key.startsWith('URD_') || key.startsWith('SUPERVISOR_') ||
          ['INVOCATION_ID', 'NOTIFY_SOCKET', 'SYSTEMD_EXEC_PID', 'WATCHDOG_PID', 'LISTEN_PID', 'CREDENTIALS_DIRECTORY'].includes(key)) delete env[key];
    const shell = process.platform === 'darwin' ? '/bin/zsh' : '/bin/bash';
    const startup = path.join(home, shell.endsWith('zsh') ? '.zshrc' : '.bashrc');
    const run = (file, ...args) => execFileSync(file, args, { env, cwd: home, timeout: 30000, encoding: 'utf8' });
    const powershell = script => run('powershell.exe', '-NoProfile', '-NonInteractive', '-Command', script).trimEnd();
    const userPath = () => powershell("[Environment]::GetEnvironmentVariable('Path', 'User')");
    if (windows) windowsRoot = await claimWindowsSmokeRoot(env, powershell);
    if (!windowsRoot)
      Object.assign(env, { USERPROFILE: home, LOCALAPPDATA: path.join(home, 'local'), APPDATA: path.join(home, 'roaming') });
    const profile = path.join(windowsRoot ?? trial, 'profile');
    const args = windows ? ['--data-root', profile, '--port', '0', '--no-tray'] : ['--no-open'];
    const before = windowsRoot ? userPath() : '# test\n';
    if (!windows) {
      env.SHELL = shell;
      env.PATH = '/usr/bin:/bin:/usr/sbin:/sbin';
      delete env.ZDOTDIR;
      await writeFile(startup, before);
    } else if (windowsRoot) {
      env.URD_PORTABLE_START = 'launcher';
      args.push('--portable');
    }
    child = spawn(executable, args, { cwd: root, env, stdio: ['ignore', 'pipe', 'pipe'] });
    child.on('error', error => { spawnError = error; exited = true; });
    child.on('exit', () => { exited = true; });
    const record = data => { log = (log + data.toString()).slice(-65536); };
    child.stdout.on('data', record);
    child.stderr.on('data', record);
    let origin;
    const deadline = Date.now() + 30000;
    while (Date.now() < deadline && !origin) {
      if (interrupted) throw Error(`Interrupted by ${interrupted}.`);
      if (exited) throw Error(`Native process exited before readiness: ${spawnError?.message ?? log}`);
      const pattern = windows ? /^\{"event":"urd-ready","origin":"(http:\/\/127\.0\.0\.1:\d+)"\}\r?$/m : /^(http:\/\/127\.0\.0\.1:\d+)\r?$/m;
      origin = log.match(pattern)?.[1];
      if (!origin) await pause(100);
    }
    if (!origin) throw Error(`Native process did not report readiness within 30s.\n${log}`);
    if (!windows || windowsRoot) {
      const server = windows ? executable : path.join(root, 'app', 'Urd.Server');
      let setupError;
      try {
        if (windows) {
          const key = Object.keys(env).find(name => name.toLowerCase() === 'path');
          env[key] = `${env[key]};${userPath()}`;
        }
        const output = windows ? run('urd.exe', '--help') : run(shell, '-c', 'source "$1"; urd --help', 'verify', startup);
        if (!output.includes('Usage: urd') || !output.includes('package [')) throw Error('Missing package command.');
        run(server, '--cli', 'setup');
      } catch (error) {
        setupError = error;
        console.error(`Command setup failed: ${error.message}\n${log}`);
      }
      try {
        run(server, '--cli', 'remove');
        const after = windows ? userPath() : await readFile(startup, 'utf8');
        if (after !== before) throw Error('Removal changed unrelated PATH settings.');
        removed = true;
      } catch (error) {
        if (!setupError) throw error;
        console.error(`Command removal also failed: ${error.message}`);
      }
      if (setupError) throw setupError;
      console.log('Automatic command setup, PATH lookup and removal OK.');
    }
    for (const route of ['/health', '/']) {
      const response = await fetch(origin + route, { signal: AbortSignal.timeout(10000), redirect: 'error' });
      if (route === '/health' && response.status !== 204) throw Error(`/health returned ${response.status}, expected 204.`);
      if (route === '/') {
        const html = await response.text();
        if (response.status !== 200 || !response.headers.get('content-type')?.includes('text/html') || !html.includes('<title>Urd</title>') || !html.includes('id="app"'))
          throw Error(`Packaged UI returned unexpected response (${response.status}, ${response.headers.get('content-type')}).`);
      }
    }
    if (interrupted) throw Error(`Interrupted by ${interrupted}.`);
    console.log(`Native ${windows ? 'packaged server' : 'launcher'}: health and packaged UI OK (${origin}).`);
  } finally {
    process.off('SIGINT', onSigint);
    process.off('SIGTERM', onSigterm);
    if (child && !exited) {
      child.kill('SIGTERM');
      for (let i = 0; i < 50 && !exited; i++) await pause(100);
      if (!exited) {
        child.kill('SIGKILL');
        for (let i = 0; i < 50 && !exited; i++) await pause(100);
      }
      if (!exited) throw Error(`Could not confirm native process shutdown; retained ${trial} for inspection.`);
    }
    if (windowsRoot && !removed) {
      console.error(`Command removal not confirmed; retaining ${windowsRoot} and ${trial} until runner teardown.`);
    } else {
      const cleanup = directory => rm(directory, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
      await Promise.all([cleanup(trial), windowsRoot && cleanup(windowsRoot)]);
    }
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  try {
    if (process.argv.length !== 3) throw Error('Usage: node scripts/smoke-release.mjs <release-directory>');
    await smoke(path.resolve(process.argv[2]));
  } catch (error) {
    console.error(`Release smoke failed: ${error.message}`);
    process.exitCode = 1;
  }
}
