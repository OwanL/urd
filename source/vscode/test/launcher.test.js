'use strict';

const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const { PassThrough } = require('node:stream');
const test = require('node:test');
const {
  StartLauncher,
  launcherEnvironment,
  normalizeCopyRoot,
  parseLoopbackOrigin,
} = require('../launcher.js');

const file = async () => ({ isFile: () => true });
const fileSystem = { stat: file, lstat: file, access: async () => {} };

function fakeSpawn({ stdout = '', stderr = '', code = 0 } = {}) {
  const calls = [];
  const children = [];
  const spawnProcess = (...args) => {
    calls.push(args);
    const child = new EventEmitter();
    child.stdout = new PassThrough();
    child.stderr = new PassThrough();
    child.kill = () => { child.killed = true; };
    child.unref = () => { child.unreferenced = true; };
    children.push(child);
    queueMicrotask(() => {
      child.stdout.end(stdout);
      child.stderr.end(stderr);
      child.emit('close', code);
    });
    return child;
  };
  return { calls, children, spawnProcess };
}

test('uses only the selected launcher URL and keeps setup progress on stderr', async () => {
  const process = fakeSpawn({
    stdout: 'http://127.0.0.1:43123\r\n',
    stderr: 'Installing portable Git...\r\nPortable Git is ready.\r\n',
  });
  const launcher = new StartLauncher({
    spawnProcess: process.spawnProcess,
    fileSystem,
    platform: 'win32',
    environment: {
      PATH: 'C:\\Windows',
      LOCALAPPDATA: 'C:\\Users\\User\\AppData\\Local',
      VSCODE_IPC_HOOK: 'secret-socket',
      vscode_pid: '123',
      ELECTRON_RUN_AS_NODE: '1',
      NODE_OPTIONS: '--require=module',
      node_path: 'other-modules',
    },
  });
  assert.equal(await launcher.launch('C:\\Tools\\Urd'), 'http://127.0.0.1:43123');
  assert.equal(process.calls.length, 1);
  const [executable, args, options] = process.calls[0];
  assert.equal(executable, 'C:\\Tools\\Urd\\Start.exe');
  assert.deepEqual(args, ['--no-open']);
  assert.equal(options.cwd, 'C:\\Tools\\Urd');
  assert.equal(options.shell, false);
  assert.equal(options.windowsHide, true);
  assert.deepEqual(options.env, {
    PATH: 'C:\\Windows',
    LOCALAPPDATA: 'C:\\Users\\User\\AppData\\Local',
  });
});

test('managed Windows launch is detached and uses only its own chat CLI path', async () => {
  const process = fakeSpawn({ stdout: 'http://127.0.0.1:43123\r\n' });
  const environment = {
    Path: 'C:\\Windows',
    LOCALAPPDATA: 'C:\\Users\\User\\AppData\\Local',
    URD_PROFILE_ROOT: 'C:\\Other\\profile',
    URD_SESSION_ID: 'untrusted-session',
    URD_HOST_STATE: 'untrusted-host',
    URD_PORTABLE_START: 'host',
    URD_BUILD_OUTPUT_ROOT: 'C:\\Other\\builds',
    URD_SKIP_CLI_SETUP: '0',
    VSCODE_IPC_HOOK: 'secret-socket',
  };
  const launcher = new StartLauncher({
    spawnProcess: process.spawnProcess,
    runCommand: async (executable, args, options) => {
      assert.equal(executable, 'C:\\Tools\\Urd\\app\\Urd.Server.exe');
      assert.deepEqual(args, ['--cli', 'status']);
      assert.equal(options.cwd, 'C:\\Tools\\Urd');
      assert.equal(options.shell, false);
      assert.equal(options.env.URD_SKIP_CLI_SETUP, '1');
      throw Object.assign(new Error('Could not verify a reply.'), { code: 1 });
    },
    fileSystem,
    platform: 'win32',
    environment,
  });

  assert.equal(await launcher.launch('C:\\Tools\\Urd', { managed: true }), 'http://127.0.0.1:43123');
  const [executable, args, options] = process.calls[0];
  assert.equal(executable, 'C:\\Tools\\Urd\\Start.exe');
  assert.deepEqual(args, ['--no-open']);
  assert.equal(options.detached, true);
  assert.equal(options.env.Path, 'C:\\Tools\\Urd\\app\\agent-bin;C:\\Windows');
  assert.equal(options.env.URD_SKIP_CLI_SETUP, '1');
  assert.equal('URD_PROFILE_ROOT' in options.env, false);
  assert.equal('URD_SESSION_ID' in options.env, false);
  assert.equal('URD_HOST_STATE' in options.env, false);
  assert.equal('URD_PORTABLE_START' in options.env, false);
  assert.equal('URD_BUILD_OUTPUT_ROOT' in options.env, false);
  assert.equal('VSCODE_IPC_HOOK' in options.env, false);
  assert.ok(process.children[0].unreferenced);
  assert.equal(environment.URD_SKIP_CLI_SETUP, '0');
});

test('managed Windows launch reuses a verified profile through its bundled CLI', async () => {
  let starts = 0;
  const launcher = new StartLauncher({
    runCommand: async (executable, args, options) => {
      assert.equal(executable, 'C:\\Tools\\Urd\\app\\Urd.Server.exe');
      assert.deepEqual(args, ['--cli', 'status']);
      assert.equal(options.cwd, 'C:\\Tools\\Urd');
      assert.equal(options.env.URD_SKIP_CLI_SETUP, '1');
      return { stdout: 'http://127.0.0.1:43210\n' };
    },
    spawnProcess: () => { starts++; throw new Error('A verified profile must be reused.'); },
    fileSystem,
    platform: 'win32',
    environment: { LOCALAPPDATA: 'C:\\Users\\User\\AppData\\Local', PATH: 'C:\\Windows' },
  });
  assert.equal(await launcher.launch('C:\\Tools\\Urd', { managed: true }), 'http://127.0.0.1:43210');
  assert.equal(starts, 0);
});

test('offline checks require a regular server executable, not just a Windows launcher', async () => {
  const launcher = new StartLauncher({
    platform: 'win32',
    fileSystem: { ...fileSystem, lstat: async path => ({ isFile: () => path.endsWith('Start.exe') }) },
    runCommand: () => assert.fail('Do not execute an unchecked server'),
  });
  await assert.rejects(launcher.running('C:\\Trusted Urd'), /does not contain app\/Urd\.Server\.exe/);
});

test('offline local checks only run status for the normal profile and reject unverified origins', async () => {
  for (const platform of ['win32', 'darwin', 'linux']) {
    const root = platform === 'win32' ? 'C:\\Trusted Urd' : '/Trusted Urd';
    const file = platform === 'win32' ? 'C:\\Trusted Urd\\app\\Urd.Server.exe' : '/Trusted Urd/app/Urd.Server';
    let stdout;
    const launcher = new StartLauncher({
      platform, fileSystem, environment: { URD_PROFILE_ROOT: '/other', URD_BUILD_OUTPUT_ROOT: '/other' },
      spawnProcess: () => assert.fail('Never start a new server'),
      runCommand: async (executable, args, options) => {
        assert.equal(executable, file);
        assert.deepEqual(args, ['--cli', 'status']);
        assert.equal(options.shell, false);
        assert.deepEqual(options.env, {});
        if (!stdout) throw Object.assign(new Error('not running'), { code: 1 });
        return { stdout };
      },
    });
    assert.equal(await launcher.running(root), null);
    stdout = 'https://example.com';
    await assert.rejects(launcher.running(root), /invalid address/);
    stdout = 'http://127.0.0.1:8765';
    assert.equal(await launcher.running(root), stdout);
  }
});

test('older launchers may exit while the detached server still holds their pipes', async () => {
  const child = new EventEmitter();
  child.stdout = new PassThrough();
  child.stderr = new PassThrough();
  const launcher = new StartLauncher({ fileSystem, platform: 'win32', spawnProcess: () => {
    queueMicrotask(() => {
      child.emit('exit', 0);
      child.stdout.write('http://127.0.0.1:43210\r\n');
    });
    return child;
  } });
  assert.equal(await launcher.launch('C:\\Urd'), 'http://127.0.0.1:43210');
  assert.ok(child.stdout.destroyed && child.stderr.destroyed);
});

test('does not spawn for a missing launcher or unsupported platform', async () => {
  let spawns = 0;
  const missing = new StartLauncher({
    spawnProcess: () => { spawns += 1; },
    fileSystem: { stat: async () => { throw new Error('missing'); } },
    platform: 'win32',
  });
  await assert.rejects(missing.launch('C:\\Missing'), /does not contain Start.exe/);
  const missingManagedServer = new StartLauncher({
    spawnProcess: () => { spawns += 1; },
    fileSystem: { lstat: async name => ({ isFile: () => name !== 'C:\\Urd\\app\\Urd.Server.exe' }) },
    platform: 'win32',
  });
  await assert.rejects(missingManagedServer.launch('C:\\Urd', { managed: true }), /does not contain app\/Urd\.Server\.exe/);
  const unsupported = new StartLauncher({ spawnProcess: () => { spawns += 1; }, platform: 'freebsd' });
  await assert.rejects(unsupported.launch('/tmp/Urd'), /requires Windows, Linux or macOS/);
  assert.equal(spawns, 0);
});

const unixRoot = '/Tools/My Urd';
const origin = 'http://127.0.0.1:43123';
const unverified = async () => { throw Object.assign(new Error('Could not verify a reply.'), { code: 1 }); };

function unixLauncher(overrides = {}) {
  return new StartLauncher({
    platform: 'linux', fileSystem, runCommand: unverified, startupTimeoutMs: 1000,
    spawnProcess: () => assert.fail('Unexpected launch'),
    environment: { HOME: '/test', URD_PROFILE_ROOT: '/other', URD_HOST_STATE: 'host', URD_SESSION_ID: 'session' },
    ...overrides,
  });
}

function foregroundServer() {
  const child = new EventEmitter();
  child.stdout = new PassThrough();
  child.unref = () => { child.unreferenced = true; };
  child.kill = () => assert.fail('Must not kill the server');
  return child;
}

test('Unix requires an absolute local path and an executable launcher and server', async () => {
  for (const root of ['relative', '\\\\server\\share', 'C:\\Urd', '//remote/folder', '/bad\0path'])
    assert.throws(() => normalizeCopyRoot(root, 'linux'), /local folder containing Start\.sh/);
  const denied = unixLauncher({ fileSystem: {
    ...fileSystem, access: async name => { if (name.endsWith('Start.sh')) throw new Error('not executable'); },
  } });
  await assert.rejects(denied.launch(unixRoot), /Start\.sh is not executable/);
  const missing = unixLauncher({ fileSystem: {
    ...fileSystem, stat: async name => ({ isFile: () => name.endsWith('Start.sh') }),
  } });
  await assert.rejects(missing.launch(unixRoot), /does not contain app\/Urd\.Server/);
});

test('managed Unix launch requires the bundled chat CLI and filters inherited Urd state', async () => {
  const child = foregroundServer();
  const environment = {
    HOME: '/test',
    XDG_DATA_HOME: '/test/data',
    PATH: '/usr/bin',
    URD_PROFILE_ROOT: '/other/profile',
    URD_SESSION_ID: 'untrusted-session',
    URD_HOST_STATE: 'untrusted-host',
    URD_PORTABLE_START: 'host',
    URD_BUILD_OUTPUT_ROOT: '/other/builds',
    URD_SKIP_CLI_SETUP: '0',
    NODE_OPTIONS: '--require=untrusted-module',
  };
  const launcher = unixLauncher({ environment, spawnProcess: (executable, args, options) => {
    assert.equal(executable, `${unixRoot}/Start.sh`);
    assert.deepEqual(args, ['--no-open']);
    assert.equal(options.detached, true);
    assert.deepEqual(options.env, {
      HOME: '/test',
      XDG_DATA_HOME: '/test/data',
      PATH: `${unixRoot}/app/agent-bin:/usr/bin`,
      URD_SKIP_CLI_SETUP: '1',
    });
    queueMicrotask(() => child.stdout.end(`${origin}\n`));
    return child;
  } });
  assert.equal(await launcher.launch(unixRoot, { managed: true }), origin);
  assert.ok(child.unreferenced);
  assert.equal(environment.URD_SKIP_CLI_SETUP, '0');

  const missingCli = unixLauncher({ fileSystem: {
    ...fileSystem, lstat: async name => ({ isFile: () => !name.endsWith('app/agent-bin/urd') }),
  } });
  await assert.rejects(missingCli.launch(unixRoot, { managed: true }), /does not contain app\/agent-bin\/urd/);
});

for (const platform of ['linux', 'darwin']) {
  test(`${platform} reuses the default profile via the selected copy's CLI without starting a server`, async () => {
    const launcher = unixLauncher({ platform, runCommand: async (executable, args, options) => {
      assert.equal(executable, `${unixRoot}/app/Urd.Server`);
      assert.deepEqual(args, ['--cli', 'status']);
      assert.equal(options.cwd, unixRoot);
      assert.equal(options.shell, false);
      assert.deepEqual(options.env, { HOME: '/test' });
      return { stdout: `${origin}\n` };
    } });
    assert.equal(await launcher.launch(`${unixRoot}/`), origin);
  });

  test(`${platform} reads split readiness without waiting for Start.sh to exit`, async () => {
    const child = foregroundServer();
    const launcher = unixLauncher({ platform, spawnProcess: (executable, args, options) => {
      assert.equal(executable, `${unixRoot}/Start.sh`);
      assert.deepEqual(args, ['--no-open']);
      assert.deepEqual(options, {
        cwd: unixRoot, env: { HOME: '/test' }, shell: false, detached: true, stdio: ['ignore', 'pipe', 'ignore'],
      });
      queueMicrotask(() => {
        child.stdout.write('http://127.0.0.1:43');
        child.stdout.write('123\n');
      });
      return child;
    } });
    assert.equal(await launcher.launch(unixRoot), origin);
    assert.ok(child.unreferenced && child.stdout.destroyed);
  });
}

test('a competing launch can win the profile lease before discovery is ready', async () => {
  let checks = 0;
  let starts = 0;
  const launcher = unixLauncher({
    runCommand: async () => ++checks === 1 ? unverified() : { stdout: origin },
    spawnProcess: () => {
      starts++;
      const child = foregroundServer();
      queueMicrotask(() => child.stdout.end());
      return child;
    },
  });
  assert.equal(await launcher.launch(unixRoot), origin);
  assert.equal(starts, 1);
  assert.equal(checks, 2);
});

test('invalid CLI replies and execution errors never authorize a fallback launch', async () => {
  const invalid = unixLauncher({ runCommand: async () => ({ stdout: 'https://example.com' }) });
  await assert.rejects(invalid.launch(unixRoot), /invalid address/);
  const failed = unixLauncher({ runCommand: async () => { throw new Error('CLI unavailable'); } });
  await assert.rejects(failed.launch(unixRoot), /CLI unavailable/);
});

test('an error spawning Start.sh surfaces immediately', async () => {
  const child = foregroundServer();
  const launcher = unixLauncher({ spawnProcess: () => {
    queueMicrotask(() => child.emit('error', new Error('denied')));
    return child;
  } });
  await assert.rejects(launcher.launch(unixRoot), /Could not run Start\.sh\. denied/);
});

test('invalid or missing Unix readiness never embeds an address or kills the server', async () => {
  for (const [output, error] of [['https://example.com\n', /invalid address/], ['x'.repeat(17000), /too much/], ['', /may still be starting/]]) {
    const child = foregroundServer();
    const launcher = unixLauncher({ startupTimeoutMs: 30, spawnProcess: () => {
      queueMicrotask(() => child.stdout.write(output));
      return child;
    } });
    await assert.rejects(launcher.launch(unixRoot), error);
    assert.ok(child.unreferenced && child.stdout.destroyed);
  }
});

test('accepts only a canonical loopback launcher address', () => {
  assert.equal(parseLoopbackOrigin('http://127.0.0.1:1\n'), 'http://127.0.0.1:1');
  assert.equal(parseLoopbackOrigin('http://127.0.0.1:80'), 'http://127.0.0.1:80');
  assert.equal(parseLoopbackOrigin('http://127.0.0.1:65535'), 'http://127.0.0.1:65535');
  const invalid = [
    '',
    'https://127.0.0.1:1234',
    'http://localhost:1234',
    'http://127.0.0.2:1234',
    'http://127.0.0.1:0',
    'http://127.0.0.1:65536',
    'http://127.0.0.1:1234/path',
    'http://user@127.0.0.1:1234',
    'http://127.0.0.1:1234?next=/',
    'http://127.0.0.1:01234',
    'http://127.0.0.1:1234\nhttp://127.0.0.1:5678',
  ];
  for (const value of invalid)
    assert.throws(() => parseLoopbackOrigin(value), /invalid address/);
});

test('rejects launcher failure, invalid output and unbounded output', async () => {
  const failed = fakeSpawn({ stdout: 'http://127.0.0.1:1234\n', stderr: 'Could not start Urd: locked\n', code: 1 });
  await assert.rejects(new StartLauncher({
    spawnProcess: failed.spawnProcess,
    fileSystem,
    platform: 'win32',
  }).launch('C:\\Urd'), /locked/);

  const invalid = fakeSpawn({ stdout: 'https://example.com\n' });
  await assert.rejects(new StartLauncher({
    spawnProcess: invalid.spawnProcess,
    fileSystem,
    platform: 'win32',
  }).launch('C:\\Urd'), /invalid address/);

  const noisy = fakeSpawn({ stdout: `http://127.0.0.1:1234\n${'x'.repeat(17000)}` });
  await assert.rejects(new StartLauncher({
    spawnProcess: noisy.spawnProcess,
    fileSystem,
    platform: 'win32',
  }).launch('C:\\Urd'), /too much launch output/);
});

test('reports startup failure after portable Git progress instead of showing progress as the error', async () => {
  const failed = fakeSpawn({
    stderr: 'Installing portable Git...\r\nPortable Git is ready.\r\nCould not start Urd: locked\r\n',
    code: 1,
  });
  const launcher = new StartLauncher({
    spawnProcess: failed.spawnProcess,
    fileSystem,
    platform: 'win32',
  });

  await assert.rejects(launcher.launch('C:\\Urd'), error => {
    assert.equal(error.message, 'Could not start Urd: locked');
    return true;
  });
});

test('environment filtering is case-insensitive and does not mutate the input', () => {
  const environment = { Path: 'value', VsCode_Test: 'remove', Electron_Test: 'remove', NODE_PATH: 'remove' };
  assert.deepEqual(launcherEnvironment(environment), { Path: 'value' });
  assert.equal(environment.VsCode_Test, 'remove');
  assert.equal(normalizeCopyRoot('C:\\Urd\\', 'win32'), 'C:\\Urd');
  assert.throws(() => normalizeCopyRoot('\\\\server\\share', 'win32'), /local folder/);
});
