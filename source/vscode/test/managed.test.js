'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs/promises');
const os = require('node:os');
const path = require('node:path');
const test = require('node:test');
const { activate } = require('../extension.js');
const { ReleaseUnavailable } = require('../runtime/release.js');

const origin = 'http://127.0.0.1:44321';
const nextTurn = () => new Promise(resolve => setImmediate(resolve));

async function fixture(t) {
  const storage = await fs.mkdtemp(path.join(os.tmpdir(), 'urd-marketplace-'));
  t.after(() => fs.rm(storage, { recursive: true, force: true }));
  const values = new Map([['urd.copyRoot', '/not/managed']]);
  const focused = [];
  const installs = [];
  const launches = [];
  function start(options = {}) {
    const subscriptions = [];
    const commands = new Map();
    const errors = [];
    const messages = [];
    let sidebar, handler, focusChanged;
    const api = {
      workspace: { isTrusted: options.trusted ?? true },
      commands: {
        registerCommand: (name, fn) => { commands.set(name, fn); },
        executeCommand: async name => { focused.push(name); },
      },
      window: {
        registerWebviewViewProvider: (_, provider) => { sidebar = provider; },
        onDidChangeWindowState: callback => { focusChanged = callback; },
        registerUriHandler: value => { handler = value; },
        showErrorMessage: async message => errors.push(message),
        showOpenDialog: options.showOpenDialog,
      },
    };
    const context = {
      extension: { packageJSON: { urdManaged: true } },
      globalStorageUri: { fsPath: storage },
      subscriptions,
      globalState: { get: key => values.get(key), update: async (key, value) => { values.set(key, value); } },
    };
    activate(context, {
      vscode: api, platform: 'linux', arch: 'x64', environment: { XDG_DATA_HOME: storage },
      install: async (directory, target) => { installs.push([directory, target]); return '/managed'; },
      launcher: { launch: async (...args) => { launches.push(args); return origin; } },
      ...options,
    });
    const webview = { html: '', postMessage: value => messages.push(value) };
    const view = { webview, visible: true, onDidDispose: () => {}, onDidChangeVisibility: fn => { view.changed = fn; } };
    const resolve = () => sidebar.resolveWebviewView(view);
    return { sidebar, commands, handler, resolve, webview, errors, messages, view, focus: () => focusChanged({ focused: true }) };
  }
  return { storage, values, focused, installs, launches, start };
}

test('auto-starts without opening a view, reveals once across windows, ignores remembered manual copies', async t => {
  const { storage, focused, installs, launches, start } = await fixture(t);
  const first = start();
  const second = start();
  await Promise.all([first.sidebar.operation, second.sidebar.operation]);
  assert.deepEqual(installs, Array(2).fill([storage, 'linux-x64']));
  assert.deepEqual(launches, Array(2).fill(['/managed', { managed: true }]));
  await t.waitFor(() => assert.equal(focused.length, 1));
  const later = start();
  await later.sidebar.operation;
  await nextTurn();
  assert.deepEqual(focused, ['urd.workspace.focus']);
  assert.equal(launches.length, 3);
  assert.ok(!later.commands.has('urd.chooseCopy'));
  later.resolve();
  await later.sidebar.operation;
  assert.match(later.webview.html, new RegExp(origin));
  assert.doesNotMatch(later.webview.html, /chooseCopy|<script/);
});

test('a first view after background startup and an explicit Open both recover a stopped server', async t => {
  const { start } = await fixture(t);
  let running = origin;
  const app = start({ launcher: { launch: async () => running } });
  await app.sidebar.operation;
  running = 'http://127.0.0.1:32222';
  app.resolve();
  assert.doesNotMatch(app.webview.html, new RegExp(origin));
  await app.sidebar.operation;
  assert.match(app.webview.html, new RegExp(running));
  running = 'http://127.0.0.1:33333';
  await app.commands.get('urd.open')();
  assert.match(app.webview.html, new RegExp(running));
});

test('matching desktop assets only; no startup in Restricted Mode', async t => {
  const { start, installs } = await fixture(t);
  assert.equal(start({ trusted: false }).sidebar, undefined);
  const unsupported = start({ arch: 'arm64' });
  await unsupported.sidebar.operation;
  unsupported.resolve();
  assert.match(unsupported.webview.html, /requires Windows/);
  const intelMac = start({ platform: 'darwin', arch: 'x64' });
  await intelMac.sidebar.operation;
  intelMac.resolve();
  assert.match(intelMac.webview.html, /Apple silicon build of VS Code/);
  for (const [platform, arch, rid] of [['darwin', 'arm64', 'osx-arm64'], ['win32', 'x64', 'win-x64']]) {
    const app = start({ platform, arch });
    await app.sidebar.operation;
    assert.equal(installs.at(-1)[1], rid);
  }
  assert.equal(installs.length, 2);
});

test('progress updates in place, cancellation survives restart and explicit retry works', async t => {
  const { start, launches } = await fixture(t);
  let update;
  const app = start({ install: (_, target, { report, signal }) => {
    update = report;
    return new Promise((resolve, reject) => signal.addEventListener('abort', () => reject(signal.reason)));
  } });
  await t.waitFor(() => assert.ok(update));
  app.resolve();
  update({ phase: 'downloading', received: 1, total: 10 });
  const html = app.webview.html;
  assert.match(html, /10%/);
  assert.match(html, /<progress[^>]*value="10"/);
  assert.doesNotMatch(html, /<iframe|command:/);
  assert.deepEqual(app.webview.options.enableCommandUris, ['urd.open', 'urd.connectRunning']);
  update({ phase: 'downloading', received: 6, total: 10 });
  assert.equal(app.webview.html, html);
  assert.deepEqual(app.messages, [60]);
  await app.commands.get('urd.cancelInstall')();
  await app.sidebar.operation;
  const later = start();
  await later.sidebar.operation;
  later.resolve();
  assert.match(later.webview.html, /cancelled/);
  assert.equal(launches.length, 0);
  await later.commands.get('urd.open')();
  assert.equal(launches.length, 1);
  assert.match(later.webview.html, /<iframe/);
});

test('Cancel stops an active download and an already waiting window sharing the cache', async t => {
  const { start, launches } = await fixture(t);
  const signals = [];
  const install = (_, target, { signal, report }) => {
    signals.push(signal);
    report({ phase: signals.length === 1 ? 'downloading' : 'waiting' });
    return new Promise((resolve, reject) => signal.addEventListener('abort', () => reject(signal.reason)));
  };
  const first = start({ install });
  await t.waitFor(() => assert.equal(signals.length, 1));
  const second = start({ install });
  t.after(() => { first.sidebar.dispose(); second.sidebar.dispose(); });
  await t.waitFor(() => assert.equal(signals.length, 2));
  first.resolve();
  second.resolve();
  assert.match(second.webview.html, /Waiting for installation in another window/);
  assert.doesNotMatch(second.webview.html, /command:/);
  await second.commands.get('urd.cancelInstall')();
  await t.waitFor(() => assert.ok(signals.every(signal => signal.aborted)));
  await Promise.all([first.sidebar.operation, second.sidebar.operation]);
  for (const app of [first, second]) assert.match(app.webview.html, /Installation cancelled/);
  assert.deepEqual(launches, []);
});

test('a cancelled window picks up a retry in another window when first shown or refocused', async t => {
  const { start, storage, launches } = await fixture(t);
  await fs.writeFile(path.join(storage, 'install-cancelled'), '');
  const first = start();
  const background = start();
  const visible = start();
  const hidden = start();
  await Promise.all([first, background, visible, hidden].map(app => app.sidebar.operation));
  visible.resolve();
  hidden.resolve();
  hidden.view.visible = false;
  assert.match(visible.webview.html, /Installation cancelled/);
  assert.equal(launches.length, 0);
  await first.commands.get('urd.open')();
  background.resolve();
  await t.waitFor(() => assert.match(background.webview.html, /<iframe/));
  visible.focus();
  hidden.focus();
  await t.waitFor(() => assert.match(visible.webview.html, /<iframe/));
  assert.match(hidden.webview.html, /Installation cancelled/);
  assert.equal(launches.length, 3);
  hidden.view.visible = true;
  hidden.view.changed();
  await t.waitFor(() => assert.match(hidden.webview.html, /<iframe/));
});

test('showing a cancelled window during cleanup waits for its aborted install before rejoining', async t => {
  const { start, launches } = await fixture(t);
  let finish;
  const app = start({ install: (_, target, { signal }) => {
    if (finish) return '/managed';
    return new Promise((resolve, reject) => { finish = () => reject(signal.reason); });
  } });
  await t.waitFor(() => assert.ok(finish));
  await app.commands.get('urd.cancelInstall')();
  const other = start();
  await other.sidebar.operation;
  await other.commands.get('urd.open')();
  app.resolve();
  assert.match(app.webview.html, /Installation cancelled/);
  finish();
  await t.waitFor(() => assert.match(app.webview.html, /<iframe/));
  assert.equal(launches.length, 2);
});

test('a failed download is escaped, with one retry shared by duplicate commands', async t => {
  const { start, launches } = await fixture(t);
  let attempts = 0;
  const app = start({ install: async () => {
    if (!attempts++) throw new Error('network <down>');
    await nextTurn();
    return '/managed';
  } });
  await app.sidebar.operation;
  app.resolve();
  assert.match(app.webview.html, /network &lt;down&gt;/);
  assert.match(app.webview.html, /command:urd.open/);
  await Promise.all([app.commands.get('urd.open')(), app.commands.get('urd.open')()]);
  assert.equal(attempts, 2);
  assert.equal(launches.length, 1);
});

test('offline setup can verify a trusted copy once without starting or remembering it', async t => {
  const { start, values } = await fixture(t);
  let selected, checks = 0, dialogs = 0;
  const app = start({
    install: async () => { throw new ReleaseUnavailable('Cannot reach GitHub.'); },
    showOpenDialog: async options => {
      assert.match(options.title, /trusted.*Start.sh/);
      assert.equal(options.openLabel, 'Run Urd Status');
      dialogs++;
      return selected;
    },
    launcher: { running: async folder => {
      assert.equal(folder, '/my/urd');
      return ++checks === 1 ? null : origin;
    } },
  });
  await app.sidebar.operation;
  app.resolve();
  const connect = app.commands.get('urd.connectRunning');
  const first = app.webview.html;
  assert.match(first, /command:urd.connectRunning/);
  assert.equal(dialogs, 0);
  await connect();
  assert.equal(app.webview.html, first);
  selected = [{ scheme: 'vscode-remote', fsPath: '/my/urd' }];
  await connect();
  assert.match(app.webview.html, /Choose a local folder/);
  assert.equal(checks, 0);
  selected = [{ scheme: 'file', fsPath: '/my/urd' }];
  await Promise.all([connect(), connect()]);
  assert.match(app.webview.html, /Could not verify a running Urd/);
  assert.doesNotMatch(app.webview.html, /<iframe/);
  await connect();
  assert.match(app.webview.html, new RegExp(origin));
  assert.equal(app.sidebar.managedRoot, null);
  assert.equal(values.get('urd.copyRoot'), '/not/managed');
  await connect();
  assert.equal(dialogs, 4);
  assert.equal(checks, 2);
});

test('verification failures never trigger a local copy fallback', async t => {
  const { start } = await fixture(t);
  const app = start({ install: async () => { throw new Error('Invalid checksum'); } });
  await app.sidebar.operation;
  app.resolve();
  await app.commands.get('urd.connectRunning')();
  assert.match(app.webview.html, /Invalid checksum/);
  assert.doesNotMatch(app.webview.html, /connectRunning/);
});

test('cold activation waits for a fresh desktop request, but never opens the file without its matching URI', {
  skip: process.platform !== 'linux',
}, async t => {
  const { start, storage, installs } = await fixture(t);
  const directory = path.join(storage, 'urd', 'vscode');
  const token = 'ab'.repeat(16);
  await fs.mkdir(directory, { recursive: true });
  await fs.writeFile(path.join(directory, 'open.json'), JSON.stringify({ root: '/manual', token, origin }), { mode: 0o600 });
  const app = start();
  await app.sidebar.operation;
  app.resolve();
  assert.equal(installs.length, 0);
  assert.doesNotMatch(app.webview.html, /<iframe/);
  await app.handler.handleUri({ scheme: 'vscode', authority: 'urd.urd', path: '/open', query: token });
  assert.match(app.webview.html, new RegExp(origin));
  await app.commands.get('urd.open')();
  assert.equal(installs.length, 0);
  const later = start();
  await later.sidebar.operation;
  assert.equal(installs.length, 1);
});

test('desktop handoff immediately wins over a pending install and never changes the managed root', async t => {
  const { start, launches, values } = await fixture(t);
  for (const platform of ['linux', 'win32']) {
    let finish, signal;
    const app = start({ platform,
      install: (_, __, options) => new Promise(resolve => { signal = options.signal; finish = resolve; }),
      readHandoff: async () => platform === 'linux' ? { root: '/manual', origin } : 'C:\\manual',
    });
    await t.waitFor(() => assert.ok(finish));
    app.resolve();
    await app.handler.handleUri({});
    assert.ok(signal.aborted);
    assert.match(app.webview.html, new RegExp(origin));
    finish('/managed');
    await app.sidebar.operation;
    assert.equal(values.get('urd.copyRoot'), '/not/managed');
  }
  assert.deepEqual(launches, [['C:\\manual']]);
});

test('closing the extension cancels staging, never starts a late download or cancels a later launch', async t => {
  const { start, launches } = await fixture(t);
  let finish, signal;
  const app = start({ install: (_, target, options) => {
    signal = options.signal;
    return new Promise(resolve => { finish = resolve; });
  } });
  await t.waitFor(() => assert.ok(signal));
  app.sidebar.dispose();
  assert.ok(signal.aborted);
  finish('/managed');
  await app.sidebar.operation;
  assert.equal(launches.length, 0);
  const later = start();
  await later.sidebar.operation;
  assert.equal(launches.length, 1);
});
